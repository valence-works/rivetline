using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading.Channels;

namespace ValenceWorks.Rivetline.Studio;

internal enum ValidationStatus { Queued, Running, Passed, Failed, Interrupted }
internal sealed record RuntimeValidation(Guid Id, string ImageManifestDigest, ValidationStatus Status,
    DateTimeOffset UpdatedAt, string? Message = null)
{
    internal bool Active => Status is ValidationStatus.Queued or ValidationStatus.Running;
}

internal sealed partial class Workspace
{
    internal StudioBuild QueueValidation(Guid id)
    {
        lock (edits)
        {
            var build = Build(id);
            if (build.Archived || build.Status != BuildStatus.Verified || build.Edition.Composition?.Preset != "elsa-core" ||
                build.Receipt?.Targets.SingleOrDefault(t => t.Name == "server") is not { } target)
                throw new ArgumentException("Choose a verified Elsa Core build outside Trash.");
            if (build.Push?.Active == true) throw new ArgumentException("Wait for the registry push to finish.");
            if (build.RuntimeValidation?.Active == true)
                throw new ArgumentException("This build already has a runtime check in progress.");
            var queued = build with { RuntimeValidation = new(Guid.NewGuid(), target.ImageManifestDigest,
                ValidationStatus.Queued, DateTimeOffset.UtcNow) };
            Save(queued);
            return queued;
        }
    }
}

// Studio runs this opt-in check separately from image assembly and receipt verification.
internal sealed class RuntimeValidator(Workspace workspace, ILogger<RuntimeValidator> logger) : BackgroundService
{
    private readonly Channel<StudioBuild> jobs = Channel.CreateUnbounded<StudioBuild>(new() { SingleReader = true });

    internal RuntimeValidation Enqueue(Guid id)
    {
        var job = workspace.QueueValidation(id);
        jobs.Writer.TryWrite(job);
        return job.RuntimeValidation!;
    }

    public override async Task StartAsync(CancellationToken token)
    {
        foreach (var build in workspace.Builds().Where(b => b.RuntimeValidation?.Active == true))
        {
            var cleaned = await CleanupAsync(build.RuntimeValidation!.Id);
            Record(build, ValidationStatus.Interrupted, cleaned ? "The worker restarted. Run the check again." : CleanupWarning(build));
        }
        await base.StartAsync(token);
    }

    private void Record(StudioBuild build, ValidationStatus status, string? message = null) =>
        workspace.Save(build with { RuntimeValidation = build.RuntimeValidation! with
            { Status = status, UpdatedAt = DateTimeOffset.UtcNow, Message = message } });

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var build in jobs.Reader.ReadAllAsync(stoppingToken))
        {
            Record(build, ValidationStatus.Running);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(90));
            var status = ValidationStatus.Failed;
            string message;
            try
            {
                (status, message) = await CheckAsync(build, timeout.Token);
            }
            catch (OperationCanceledException)
            {
                if (stoppingToken.IsCancellationRequested) status = ValidationStatus.Interrupted;
                message = stoppingToken.IsCancellationRequested ? "The worker stopped." : "Runtime validation timed out after 90 seconds.";
            }
            catch (Exception error)
            {
                logger.LogWarning("Runtime check for {BuildId} failed ({Type})", build.Id, error.GetType().Name);
                message = "Could not check the Server image. Check the archive and Docker worker, then retry.";
            }
            if (!await CleanupAsync(build.RuntimeValidation!.Id))
            {
                status = ValidationStatus.Failed;
                message = CleanupWarning(build);
            }
            Record(build, status, message);
        }
    }

    private static string Name(Guid id) => $"rivetline-check-{id:N}";
    private static string CleanupWarning(StudioBuild build) =>
        $"Could not confirm cleanup. Check Docker for {Name(build.RuntimeValidation!.Id)}.";

    private static Task<string> Docker(CancellationToken token, params string[] args) =>
        Command.RunAsync("docker", args, Path.GetTempPath(), token, captureOutput: true);

    private static async Task<bool> CleanupAsync(Guid id)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            var container = await Docker(timeout.Token, "ps", "-aq", "--no-trunc", "--filter", $"label=rivetline.check={id:N}");
            if (container.Length > 0) await Docker(timeout.Token, "rm", "-fv", container);
            return true;
        }
        catch (Exception) { return false; }
    }

    private async Task<(ValidationStatus, string)> CheckAsync(StudioBuild build, CancellationToken token)
    {
        var target = build.Receipt!.Targets.Single(t => t.Name == "server");
        var archive = Path.Combine(workspace.Output(build.Id), Path.GetFileName(target.Archive));
        if (await DistributionFiles.HashAsync(archive, token) != target.ArchiveSha256)
            return (ValidationStatus.Failed, "The Server archive no longer matches the build receipt. Rebuild before validating.");

        var image = target.ImageManifestDigest;
        await Docker(token, "load", "--quiet", "--input", archive);
        var identity = await Docker(token, "image", "inspect", "--format", "{{.Id}} {{.Os}}/{{.Architecture}}", image);
        if (identity != $"{image} {target.Platform}")
            return (ValidationStatus.Failed, "Docker could not confirm the verified Server image and platform.");

        var id = build.RuntimeValidation!.Id;
        var name = Name(id);
        var temp = Directory.CreateTempSubdirectory("rivetline-check-");
        try
        {
            var env = Path.Combine(temp.FullName, "runtime.env");
            await File.WriteAllLinesAsync(env, DevelopmentSettings(), token);
            await Docker(token, "create", "--name", name, "--label", $"rivetline.check={id:N}", "--pull", "never",
                "--network", "none", "--cap-drop", "ALL", "--security-opt", "no-new-privileges",
                "--memory", "1g", "--pids-limit", "256", "--env-file", env, image);
        }
        finally { temp.Delete(true); }

        await Docker(token, "start", name);
        using var readiness = CancellationTokenSource.CreateLinkedTokenSource(token);
        readiness.CancelAfter(TimeSpan.FromSeconds(60));
        var last = "No response.";
        try
        {
            while (true)
            {
                await Task.Delay(1000, readiness.Token);
                if (await Docker(readiness.Token, "inspect", "--format", "{{.State.Running}}", name) != "true")
                    return (ValidationStatus.Failed, "The Server stopped before it became ready.");
                string response;
                try
                {
                    response = await Docker(readiness.Token, "exec", name, "curl", "-s", "--max-time", "2",
                        "-w", "\n%{http_code}", "http://127.0.0.1:8080/health/ready");
                }
                catch (CommandFailure failure) when (failure.ExitCode is 7 or 28 or 52 or 56) { continue; }
                if (response.EndsWith("\n200", StringComparison.Ordinal))
                    return (ValidationStatus.Passed, "Server ready. /health/ready returned HTTP 200.");
                if (!response.EndsWith("\n503", StringComparison.Ordinal))
                    return (ValidationStatus.Failed, "The Server returned an unexpected readiness response.");
                last = "The Server returned HTTP 503.";
                if (response.Contains("activation-failed", StringComparison.Ordinal))
                {
                    var logs = await Docker(readiness.Token, "logs", "--tail", "250", name);
                    // Never persist raw container logs, response bodies or development credentials.
                    var missing = Regex.Match(logs, @"No service for type '([A-Za-z_][A-Za-z0-9_.]{0,200})' has been registered\.");
                    return (ValidationStatus.Failed, "Server activation failed (HTTP 503)." +
                        (missing.Success ? $" Missing service: {missing.Groups[1].Value}." : ""));
                }
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return (ValidationStatus.Failed, "Server did not become ready within 60 seconds. " + last);
        }
    }

    private static string[] DevelopmentSettings()
    {
        const string prefix = "CShells__Shells__default__Features__";
        static string Secret() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        using var rsa = RSA.Create(2048);
        return [
            "ASPNETCORE_ENVIRONMENT=Development",
            prefix + "FoundationIdentityAspNetCoreIdentityEntityFrameworkCore__IsDevelopmentOrDemo=true",
            prefix + "FoundationIdentityAspNetCoreIdentityEntityFrameworkCore__SeedAdminPassword=Check1!" + Secret(),
            prefix + "WorkflowsRuntimeArtifactsEntityFrameworkCorePersistence__RecoveryContinuationSigningKey=" + Secret(),
            prefix + "FoundationIdentityOpenIddict__SigningKey=" + Convert.ToBase64String(rsa.ExportPkcs8PrivateKey()),
            prefix + "FoundationIdentityOpenIddict__EncryptionKey=" + Secret()
        ];
    }
}
