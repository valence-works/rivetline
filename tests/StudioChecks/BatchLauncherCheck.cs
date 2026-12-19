using System.Net;
using System.Text.Json;
using Azure.Core;
using Microsoft.Extensions.Configuration;
using ValenceWorks.Rivetline.Studio.Cloud;

// Exercise the actual serialized requests without provisioning a Batch pool.
internal sealed class BatchLauncherCheck : HttpMessageHandler
{
    private readonly Guid build = Guid.NewGuid();
    private bool hostPool;
    private bool submitted;
    private bool terminated;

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
        await runner.ExecuteAsync(handler.build, new("https://storage.invalid/worker.tar"),
            new("https://storage.invalid/input.zip"), new("https://storage.invalid/output.zip"), deadline.Token);
        if (!handler.submitted || !handler.terminated)
            throw new InvalidOperationException("The Azure worker must submit a task and terminate its job.");
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var job = $"/jobs/rv-{build:N}";
        var path = request.RequestUri!.AbsolutePath;
        if (request.Method == HttpMethod.Get && path == job + "/tasks/build" && submitted)
            return new(HttpStatusCode.OK) { Content = new StringContent("""{"state":"completed","executionInfo":{"exitCode":0}}""") };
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
