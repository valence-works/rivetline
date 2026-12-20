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
    internal const string Gallery = "/subscriptions/test/resourceGroups/test/providers/Microsoft.Compute/galleries/workers/images/ubuntu/versions/1.0.1";
    internal Guid? Prepared { get; private set; }
    private bool extended;
    private bool hostPool;

    internal AzureBatchBuildRunner Runner(IConfiguration config) => new(new HttpClient(this), new TestIdentity(), config);
    private bool submitted;
    private bool terminated;
    private int polls;

    internal static async Task RunAsync()
    {
        await CheckAsync(false);
        await CheckAsync(true);
    }

    private static async Task CheckAsync(bool warm)
    {
        var handler = new BatchLauncherCheck();
        using var http = new HttpClient(handler);
        var config = new ConfigurationManager
        {
            ["Cloud:BatchEndpoint"] = "https://batch.invalid",
            ["Cloud:BatchVmSize"] = "Standard_D2s_v3"
        };
        if (warm)
        {
            config["Cloud:WorkerGalleryImage"] = Gallery;
            config["Cloud:WorkerImageBlob"] = "workers/1234.tar";
        }
        var runner = new AzureBatchBuildRunner(http, new TestIdentity(), config);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var lines = new List<BuildLine>();
        if (warm)
        {
            await runner.PrepareAsync(Guid.NewGuid(), deadline.Token);
            if (handler.submitted || handler.Prepared is null || !await runner.IsReadyAsync(handler.Prepared.Value, deadline.Token))
                throw new InvalidOperationException("Review only reserves a VM.");
        }
        await runner.ExecuteAsync(handler.build, new("https://storage.invalid/worker.tar"),
            new("https://storage.invalid/input.zip"), new("https://storage.invalid/output.zip"), deadline.Token,
            line => { lines.Add(line); return Task.CompletedTask; }, handler.Prepared);
        if (warm && (!handler.extended || lines.First().Step != BuildStep.WorkerReserved))
            throw new InvalidOperationException("The prepared job must be claimed before task submission.");
        if (warm) lines.RemoveAt(0);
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
        var attempt = Guid.NewGuid();
        record = record with { RecoveryJobId = attempt };
        var saved = JsonSerializer.Serialize(record, CloudBuildJobs.Json);
        var recovered = JsonSerializer.Deserialize<StudioBuild>(saved, CloudBuildJobs.Json);
        if (recovered?.RecoveryJobId != attempt || recovered.Id != handler.build)
            throw new InvalidOperationException("Keep the recovery job separate from the immutable build across redelivery.");
        if (recovered.Output is not { Count: 64 } restored ||
            restored[^1].Step != BuildStep.Verified || restored[0].Target != "target-17")
            throw new InvalidOperationException("Keep the last 64 build events across reloads.");
        if (!handler.submitted || !handler.terminated)
            throw new InvalidOperationException("The Azure worker must submit a task and terminate its job.");
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var job = $"/jobs/rv-{Prepared ?? build:N}";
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
        if (request.Method == HttpMethod.Get && path == "/pools")
            return new(HttpStatusCode.OK) { Content = new StringContent("""{"value":[]}""") };
        if (request.Method == HttpMethod.Get && path == job)
            return new(HttpStatusCode.OK) { Content = new StringContent("""{"executionInfo":{"poolId":"test"}}""") };
        if (request.Method == HttpMethod.Get && path == "/pools/test/nodes")
            return new(HttpStatusCode.OK) { Content = new StringContent("""{"value":[{"state":"idle"}]}""") };
        if (request.Method == HttpMethod.Patch && path == job && Prepared.HasValue)
        {
            extended = (await request.Content!.ReadAsStringAsync(token)).Contains("PT35M");
            return new(HttpStatusCode.OK);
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
            if (payload.GetProperty("constraints").GetProperty("maxWallClockTime").GetString() == "PT5M")
            {
                if (Prepared.HasValue || payload.ToString().Contains("storage.invalid"))
                    throw new InvalidOperationException("A single empty job is expected.");
                Prepared = Guid.ParseExact(payload.GetProperty("id").GetString()![3..], "N");
            }
            hostPool = !vm.TryGetProperty("containerConfiguration", out _)
                && (Prepared.HasValue
                    ? vm.GetProperty("imageReference").GetProperty("virtualMachineImageId").GetString() == Gallery
                    : vm.GetProperty("imageReference").GetProperty("offer").GetString() == "ubuntu-hpc")
                && autoPool.GetProperty("poolLifetimeOption").GetString() == "job"
                && !autoPool.GetProperty("keepAlive").GetBoolean();
        }
        else if (path == job + "/tasks")
        {
            var command = payload.GetProperty("commandLine").GetString()!;
            if (!hostPool || payload.TryGetProperty("containerSettings", out _)
                || (Prepared.HasValue
                    ? !extended || command.Contains("curl") || payload.ToString().Contains("worker.tar") || !command.Contains("RIVETLINE_REVISION")
                    : !command.Contains("run_docker load -i worker.tar", StringComparison.Ordinal))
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
