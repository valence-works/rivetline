using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Azure.Core;

namespace ValenceWorks.Rivetline.Studio.Cloud;

internal sealed class AzureBatchBuildRunner(HttpClient http, TokenCredential identity, IConfiguration configuration)
{
    private const string ApiVersion = "2025-06-01";
    private static readonly TokenRequestContext BatchScope = new(["https://batch.core.windows.net/.default"]);
    private readonly Uri endpoint = new(CloudAuthentication.Required(configuration, "Cloud:BatchEndpoint").TrimEnd('/') + "/");
    private readonly string vmSize = CloudAuthentication.Required(configuration, "Cloud:BatchVmSize");

    internal async Task ExecuteAsync(Guid build, Uri image, Uri input, Uri output, CancellationToken token)
    {
        var job = "rv-" + build.ToString("N");
        try
        {
            await SubmitAsync("jobs", new
            {
                id = job,
                constraints = new { maxWallClockTime = "PT30M" },
                poolInfo = new
                {
                    autoPoolSpecification = new
                    {
                        poolLifetimeOption = "job",
                        keepAlive = false,
                        pool = new
                        {
                            vmSize,
                            targetDedicatedNodes = 1,
                            taskSlotsPerNode = 1,
                            resizeTimeout = "PT10M",
                            // The host task loads the private worker archive into the VM's Docker daemon.
                            // Batch containerConfiguration would require containerSettings on every task.
                            virtualMachineConfiguration = new
                            {
                                imageReference = new { publisher = "microsoft-dsvm", offer = "ubuntu-hpc", sku = "2204", version = "latest" },
                                nodeAgentSKUId = "batch.node.ubuntu 22.04"
                            }
                        }
                    }
                }
            }, token);

            await SubmitAsync($"jobs/{job}/tasks", new
            {
                id = "build",
                commandLine = """
                    /bin/bash -c 'set -euo pipefail;
                    curl --silent --show-error --fail --retry 3 "$RIVETLINE_IMAGE" -o worker.tar;
                    run_docker() { if [[ -w /var/run/docker.sock ]]; then docker "$@"; else sudo -n docker "$@"; fi; };
                    run_docker load -i worker.tar;
                    run_docker run --pull=never --rm -v /var/run/docker.sock:/var/run/docker.sock -e BUILDX_BUILDER=rivetline-job
                    rivetline-cloud-task:worker run-cloud-build "$RIVETLINE_INPUT" "$RIVETLINE_OUTPUT"'
                    """.ReplaceLineEndings(" "),
                userIdentity = new { autoUser = new { scope = "task", elevationLevel = "admin" } },
                environmentSettings = new[]
                {
                    new { name = "RIVETLINE_IMAGE", value = image.AbsoluteUri },
                    new { name = "RIVETLINE_INPUT", value = input.AbsoluteUri },
                    new { name = "RIVETLINE_OUTPUT", value = output.AbsoluteUri }
                },
                constraints = new { maxWallClockTime = "PT20M", maxTaskRetryCount = 0 }
            }, token);

            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(8));
            while (await timer.WaitForNextTickAsync(token))
            {
                using var response = await SendAsync(HttpMethod.Get, $"jobs/{job}/tasks/build", null, token);
                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    using var jobResponse = await SendAsync(HttpMethod.Get, $"jobs/{job}", null, token);
                    jobResponse.EnsureSuccessStatusCode();
                    using var jobPayload = JsonDocument.Parse(await jobResponse.Content.ReadAsStreamAsync(token));
                    if (jobPayload.RootElement.TryGetProperty("executionInfo", out var details) &&
                        details.TryGetProperty("schedulingError", out var schedulingError) &&
                        schedulingError.TryGetProperty("code", out var failureCode))
                        throw new IOException($"Azure Batch could not schedule the isolated build ({failureCode.GetString()}).");
                    continue;
                }
                response.EnsureSuccessStatusCode();
                using var payload = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(token));
                if (payload.RootElement.GetProperty("state").GetString() != "completed")
                    continue;
                if (payload.RootElement.TryGetProperty("executionInfo", out var execution) &&
                    execution.TryGetProperty("exitCode", out var exitCode) && exitCode.TryGetInt32(out var code) && code == 0)
                    return;
                throw new IOException("The isolated Azure build worker failed.");
            }
        }
        finally
        {
            if (!token.IsCancellationRequested)
                await TerminateAsync(job);
        }
    }

    private async Task TerminateAsync(string job)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            using var response = await SendAsync(HttpMethod.Post, $"jobs/{job}/terminate", null, deadline.Token);
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException)
        {
            // The Batch job deadline still expires the pool if this cleanup request fails.
        }
    }

    private async Task SubmitAsync(string path, object payload, CancellationToken token)
    {
        using var response = await SendAsync(HttpMethod.Post, path, payload, token);
        if (!response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.Conflict)
        {
            using var error = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(token));
            var code = error.RootElement.TryGetProperty("code", out var value) ? value.GetString() : "unknown";
            throw new HttpRequestException($"Azure Batch rejected the build request ({code}).", null, response.StatusCode);
        }
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? payload, CancellationToken token)
    {
        using var request = new HttpRequestMessage(method, new Uri(endpoint, $"{path}?api-version={ApiVersion}"));
        var access = await identity.GetTokenAsync(BatchScope, token);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access.Token);
        request.Headers.TryAddWithoutValidation("ocp-date", DateTimeOffset.UtcNow.ToString("R", System.Globalization.CultureInfo.InvariantCulture));
        if (payload is not null)
        {
            request.Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(payload));
            request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse("application/json; odata=minimalmetadata");
        }
        return await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
    }
}
