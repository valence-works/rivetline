using ValenceWorks.Rivetline;

var scenario = args[0];
var output = Path.GetFullPath("artifacts");
using var cancellation = new CancellationTokenSource();
var started = Environment.GetEnvironmentVariable("RIVETLINE_TEST_STARTED") ?? "external-started";
IDistributionBuilder builder = scenario switch
{
    "marker-cleanup" => new DistributionBuilder(path => Directory.Delete(path, true),
        _ => throw new InvalidOperationException("sensitive fail detail")),
    "workspace-cleanup" or "preserve-original" => new DistributionBuilder(
        _ => throw new IOException("sensitive fail detail"), File.Delete),
    _ => new DistributionBuilder()
};
var phases = new List<DistributionBuildProgress>();
var progress = new InlineProgress(item => phases.Add(item));
var request = new DistributionBuildRequest("recipe.json", output, Progress: progress);
var receiptPath = Path.Combine(output, "build-receipt.json");

switch (scenario)
{
    case "verify":
        var kind = Environment.GetEnvironmentVariable("TEST_RUNTIME");
        var digest = "sha256:" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("quartz"u8));
        var target = new TargetBuildReceipt("test", kind == "healthy" ? "linux/arm/v7" : "linux/arm64", "", "", "", digest, "", "", []);
        var verifyTimeout = TimeSpan.FromSeconds(kind == "timeout" ? 2 : 15);
        var verifiedArchive = Path.GetFullPath(kind + ".tar");
        var verification = new DistributionBuilder().VerifyAsync(target, "test:tag", verifyTimeout, verifiedArchive, cancellation.Token);
        if (kind == "cancel")
        {
            while (!File.Exists(started) && !verification.IsCompleted) await Task.Delay(20);
            cancellation.Cancel();
        }
        try
        {
            var id = await verification;
            Check(kind == "healthy" && id == "sha256:" + new string('2', 64), "Expected healthy image");
        }
        catch (InvalidDataException) when (kind is "platform" or "digest" or "identity") { }
        catch (InvalidOperationException) when (kind is "missing" or "stopped" && verification.IsFaulted) { }
        catch (OperationCanceledException) when (kind == "cancel") { }
        catch (TimeoutException) when (kind == "timeout") { }
        Check(File.Exists(verifiedArchive) == (kind == "healthy"), "Save the checked archive only on success");
        break;

    case "prepare":
        IDistributionPreparer preparer = new DistributionBuilder();
        var prepared = await preparer.PrepareAsync(request);
        Check(prepared.ReceiptPath == Path.Combine(output, "prepare-receipt.json") &&
            File.Exists(prepared.ReceiptPath) && !File.Exists(receiptPath), "Separate prepare receipt");
        Check(File.Exists(Path.Combine(output, prepared.Receipt.Targets.Single().Directory, "app/example")), "Mapped file");
        Check(!phases.Any(p => p.Phase == DistributionBuildPhase.Assembly), "No image assembly");
        break;

    case "fresh":
    case "marker-cleanup":
        var result = await builder.BuildAsync(request);
        Check(result.LockPath == Path.Combine(output, "distribution.lock.json"), "Default lock location");
        Check(File.Exists(result.LockPath), "Generated lock exists");
        Check(result.ReceiptPath == receiptPath && File.Exists(receiptPath), "Committed receipt exists");
        Check(phases.Any(item => item.Phase == DistributionBuildPhase.ArtifactVerification && item.Target == "server"),
            "Verification progress includes the target");
        if (scenario == "fresh")
        {
            var bytes = await File.ReadAllBytesAsync(result.LockPath);
            var replay = await builder.BuildAsync(request with
            {
                OutputDirectory = "replay",
                LockPath = result.LockPath,
                RequireLock = true
            });
            var replayedBytes = await File.ReadAllBytesAsync(result.LockPath);
            Check(replay.Receipt.LockSha256 == result.Receipt.LockSha256 && bytes.SequenceEqual(replayedBytes), "Exact lock replay");
        }
        break;

    case "git-optional":
        await ExpectFailure(request with { Source = new("https://example.invalid/team app", new string('a', 40)) },
            DistributionFailureCategory.InvalidInput, DistributionBuildPhase.Inputs);
        var local = await builder.BuildAsync(request);
        Check(local.Receipt is { Source: null, Application: { Id: "orders", Version: "1.2.3", ContentSha256.Length: 71 } },
            "Local build has a content identity and no Git source");
        var source = new SourceProvenance("https://example.invalid/team/orders", new string('a', 40));
        var connected = await builder.BuildAsync(request with
        {
            OutputDirectory = "connected", LockPath = local.LockPath, RequireLock = true, Source = source
        });
        Check(connected.Receipt.Source == source && connected.Receipt.Application == local.Receipt.Application &&
            connected.Receipt.LockSha256 == local.Receipt.LockSha256, "The checkout leaves the replay inputs unchanged");
        break;

    case "conflicting-source":
        await ExpectFailure(request with { Source = new("https://example.invalid/other", new string('b', 40)) },
            DistributionFailureCategory.InvalidInput, DistributionBuildPhase.Inputs);
        await ExpectFailure(request with { Source = new("https://sensitive@example.invalid/team", "main") },
            DistributionFailureCategory.InvalidInput, DistributionBuildPhase.Inputs);
        Check(!Directory.Exists(output), "Bad source metadata must fail before assembly");
        break;

    case "omitted-strict":
        await ExpectFailure(request with { RequireLock = true }, DistributionFailureCategory.InvalidInput,
            DistributionBuildPhase.Inputs);
        Check(!Directory.Exists(output), "Omitted strict lock must fail before assembly");
        break;

    case "malformed":
        await ExpectFailure(request, DistributionFailureCategory.InvalidInput, DistributionBuildPhase.Inputs);
        break;

    case "workspace-cleanup":
        await ExpectFailure(request, DistributionFailureCategory.Output, DistributionBuildPhase.Completion);
        break;

    case "preserve-original":
        await ExpectFailure(request, DistributionFailureCategory.Assembly, DistributionBuildPhase.Assembly, 12);
        break;

    case "cancel-resolution":
    case "cancel-assembly":
        var build = builder.BuildAsync(request, cancellation.Token);
        using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
        {
            while (!File.Exists(started) && !build.IsCompleted)
                await Task.Delay(20, deadline.Token);
        }
        if (build.IsCompleted)
            await build;
        Check(File.Exists(started), "The selected external process did not start");
        cancellation.Cancel();
        try
        {
            await build.WaitAsync(TimeSpan.FromSeconds(10));
            throw new Exception("Expected cancellation");
        }
        catch (DistributionBuildCancelledException error)
        {
            var phase = scenario == "cancel-resolution" ? DistributionBuildPhase.PackageResolution : DistributionBuildPhase.Assembly;
            Check(error.Failure is { Target: not null, Category: DistributionFailureCategory.Cancelled } &&
                error.Failure.Phase == phase, "Cancellation phase and target");
            Check(error.CancellationToken == cancellation.Token, "Preserved cancellation token");
            Check(!File.Exists(receiptPath), "Cancellation cannot leave a receipt");
        }
        break;

    default:
        throw new ArgumentException("Unknown test scenario.");
}

async Task ExpectFailure(DistributionBuildRequest input, DistributionFailureCategory category,
    DistributionBuildPhase phase, int? exitCode = null)
{
    try
    {
        await builder.BuildAsync(input);
        throw new Exception("Expected a structured failure");
    }
    catch (DistributionBuildException error)
    {
        Check(error.Failure.Category == category && error.Failure.Phase == phase &&
            error.Failure.ProcessExitCode == exitCode, "Structured failure");
        Check(!error.ToString().Contains("sensitive", StringComparison.Ordinal), "Sanitized failure");
        Check(!File.Exists(receiptPath), "Failed build cannot leave a receipt");
    }
}

static void Check(bool success, string message)
{
    if (!success)
        throw new Exception(message);
}

sealed class InlineProgress(Action<DistributionBuildProgress> write) : IProgress<DistributionBuildProgress>
{
    public void Report(DistributionBuildProgress value) => write(value);
}
