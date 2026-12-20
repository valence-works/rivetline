using System.Net;
using System.Text.Json;
using Azure.Core;
using Microsoft.Extensions.Configuration;
using ValenceWorks.Rivetline.Studio;
using ValenceWorks.Rivetline.Studio.Cloud;

// Exercise the actual serialized requests without provisioning a Batch pool.
internal sealed class BatchLauncherCheck : HttpMessageHandler
{
    private readonly Guid build = Guid.NewGuid();
    private bool hostPool;
    private bool submitted;
    private bool terminated;
    private int polls;

    internal static async Task RunAsync()
    {
        var handler = new BatchLauncherCheck();
        using var http = new HttpClient(handler);
        var config = new ConfigurationManager
        {
            ["Cloud:BatchEndpoint"] = "https://batch.invalid",
            ["Cloud:BatchVmSize"] = "Standard_D2s_v3"
        };
        var runner = new AzureBatchBuildRunner(http, new TestIdentity(), config);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var lines = new List<BuildLine>();
        await runner.ExecuteAsync(handler.build, new("https://storage.invalid/worker.tar"),
            new("https://storage.invalid/input.zip"), new("https://storage.invalid/output.zip"), deadline.Token,
            line => { lines.Add(line); return Task.CompletedTask; });
        if (!lines.Select(line => line.Step).SequenceEqual([BuildStep.WaitingForWorker, BuildStep.WorkerStarted,
                BuildStep.Assembly, BuildStep.ArtifactVerification, BuildStep.WorkerExited]) ||
            lines[^1].ExitCode != 0 || lines.Any(line => line.Target != null))
            throw new InvalidOperationException("Report only known phases once, without raw Batch output.");
        var record = new StudioBuild(handler.build, new Edition(Guid.NewGuid(), "Test", "linux/amd64", true),
            DateTimeOffset.UtcNow, BuildStatus.Running);
        foreach (var line in lines) record = record.Append(line);
        if (record.Output?[0].Step != BuildStep.Queued || record.Append(lines[^1]) != record)
            throw new InvalidOperationException("Build output must start at queue time and deduplicate consecutive events.");
        for (var i = 0; i < 80; i++) record = record.Record(BuildStep.Assembly, $"target-{i}");
        record = record.Record(BuildStep.Verified);
        var saved = JsonSerializer.Serialize(record, CloudBuildJobs.Json);
        if (JsonSerializer.Deserialize<StudioBuild>(saved, CloudBuildJobs.Json)?.Output is not { Count: 64 } restored ||
            restored[^1].Step != BuildStep.Verified || restored[0].Target != "target-17")
            throw new InvalidOperationException("Keep the last 64 build events across reloads.");
        if (!handler.submitted || !handler.terminated)
            throw new InvalidOperationException("The Azure worker must submit a task and terminate its job.");
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var job = $"/jobs/rv-{build:N}";
        var path = request.RequestUri!.AbsolutePath;
        if (request.Method == HttpMethod.Get && path == job + "/tasks/build" && submitted)
            return new(HttpStatusCode.OK) { Content = new StringContent(++polls == 1
                ? """{"state":"running"}""" : """{"state":"completed","executionInfo":{"exitCode":0}}""") };
        if (request.Method == HttpMethod.Get && path == job + "/tasks/build/files/stdout.txt" && submitted)
        {
            const string sample = "https://storage.invalid/?sig=private\n" +
                "RIVETLINE_PHASE 2026-01-01T04:05:06.0000000+00:00 Assembly\n" +
                "RIVETLINE_PHASE 2026-01-01T04:05:06.0000000+00:00 Completion\n" +
                "RIVETLINE_PHASE 2026-01-01T04:05:06.0000000+00:00 Verified\n" +
                "RIVETLINE_PHASE 2026-01-01T04:05:06.0000000+00:00 Inputs private\n" +
                "RIVETLINE_PHASE 2026-01-01T04:05:07.0000000+00:00 ArtifactVerification";
            return new(HttpStatusCode.OK) { Content = new StringContent(polls == 1 ? sample : sample + "\n") };
        }
        if (request.Method != HttpMethod.Post)
            throw new InvalidOperationException("Unexpected Batch operation.");
        if (path == job + "/terminate")
        {
            terminated = true;
            return new(HttpStatusCode.Accepted);
        }

        using var body = JsonDocument.Parse(await request.Content!.ReadAsStreamAsync(token));
        var payload = body.RootElement;
        if (path == "/jobs")
        {
            var autoPool = payload.GetProperty("poolInfo").GetProperty("autoPoolSpecification");
            var vm = autoPool.GetProperty("pool").GetProperty("virtualMachineConfiguration");
            hostPool = !vm.TryGetProperty("containerConfiguration", out _)
                && vm.GetProperty("imageReference").GetProperty("offer").GetString() == "ubuntu-hpc"
                && autoPool.GetProperty("poolLifetimeOption").GetString() == "job"
                && !autoPool.GetProperty("keepAlive").GetBoolean();
        }
        else if (path == job + "/tasks")
        {
            var command = payload.GetProperty("commandLine").GetString()!;
            if (!hostPool || payload.TryGetProperty("containerSettings", out _)
                || !command.Contains("run_docker load -i worker.tar", StringComparison.Ordinal)
                || !command.Contains("rivetline-cloud-task:worker run-cloud-build", StringComparison.Ordinal))
                throw new InvalidOperationException("The Docker launcher requires a host task on a job-scoped, Docker-equipped VM.");
            submitted = true;
        }
        else throw new InvalidOperationException("Unexpected Batch path.");
        return new(HttpStatusCode.Created);
    }

    private sealed class TestIdentity : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext context, CancellationToken token) =>
            new("test", DateTimeOffset.UtcNow.AddMinutes(1));

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext context, CancellationToken token) =>
            ValueTask.FromResult(GetToken(context, token));
    }
}
