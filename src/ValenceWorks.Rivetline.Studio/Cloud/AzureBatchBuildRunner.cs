using System.Globalization;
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

    private readonly string? gallery = configuration["Cloud:WorkerGalleryImage"] is { Length: > 0 } id ? id : null;

    internal Task ReleaseAsync(Guid id) => TerminateAsync($"rv-{id:N}");

    internal async Task<bool> HasPoolAsync(CancellationToken token)
    {
        using var response = await SendAsync(HttpMethod.Get, "pools", null, token);
        response.EnsureSuccessStatusCode();
        using var body = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(token));
        return body.RootElement.GetProperty("value").GetArrayLength() > 0;
    }

    internal Task PrepareAsync(Guid reservation, CancellationToken token) =>
        CreateJobAsync($"rv-{reservation:N}", "PT5M", token);

    private Task CreateJobAsync(string job, string lifetime, CancellationToken token) =>
        SubmitAsync("jobs", new
        {
            id = job,
            constraints = new { maxWallClockTime = lifetime },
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
                        // The host task uses the VM's Docker daemon.
                        // Batch containerConfiguration would require containerSettings on every task.
                        virtualMachineConfiguration = new
                        {
                            imageReference = gallery is not null
                                ? (object)new { virtualMachineImageId = gallery }
                                : new { publisher = "microsoft-dsvm", offer = "ubuntu-hpc", sku = "2204", version = "latest" },
                            nodeAgentSKUId = "batch.node.ubuntu 22.04"
                        }
                    }
                }
            }
        }, token);

    internal async Task<bool> IsReadyAsync(Guid reservation, CancellationToken token)
    {
        using var response = await SendAsync(HttpMethod.Get, $"jobs/rv-{reservation:N}", null, token);
        response.EnsureSuccessStatusCode();
        using var body = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(token));
        if (!body.RootElement.TryGetProperty("executionInfo", out var info) ||
            !info.TryGetProperty("poolId", out var pool)) return false;
        using var nodes = await SendAsync(HttpMethod.Get, $"pools/{pool.GetString()}/nodes", null, token);
        if (!nodes.IsSuccessStatusCode) return false;
        using var list = JsonDocument.Parse(await nodes.Content.ReadAsStreamAsync(token));
        return list.RootElement.GetProperty("value").EnumerateArray().Any(node => node.GetProperty("state").GetString() == "idle");
    }

    internal async Task ExecuteAsync(Guid build, Uri image, Uri input, Uri output, CancellationToken token,
        Func<BuildLine, Task>? report = null, Guid? reservation = null)
    {
        var job = $"rv-{build:N}";
        try
        {
            if (reservation is Guid prepared)
            {
                // Batch measures the deadline from job creation, including time spent reviewing.
                using var extended = await SendAsync(HttpMethod.Patch, $"jobs/rv-{prepared:N}",
                    new { constraints = new { maxWallClockTime = "PT35M" } }, token);
                if (extended.IsSuccessStatusCode)
                {
                    job = $"rv-{prepared:N}";
                    if (report is not null) await report(new(DateTimeOffset.UtcNow, BuildStep.WorkerReserved));
                }
                else if (extended.StatusCode is not (HttpStatusCode.NotFound or HttpStatusCode.Conflict))
                    extended.EnsureSuccessStatusCode();
            }
            if (job == $"rv-{build:N}")
            {
                if (configuration.GetValue<bool>("Cloud:PredictiveWorkers"))
                {
                    // Pool deletion can outlast the previous build by several minutes.
                    // A redelivery can also be reconnecting to its own existing pool.
                    using var existing = await SendAsync(HttpMethod.Get, $"jobs/{job}", null, token);
                    if (existing.StatusCode == HttpStatusCode.NotFound)
                    {
                        if (report is not null) await report(new(DateTimeOffset.UtcNow, BuildStep.WaitingForWorker));
                        for (var attempt = 0; await HasPoolAsync(token); attempt++)
                        {
                            if (attempt >= 120) throw new IOException("Azure worker capacity unavailable.");
                            await Task.Delay(TimeSpan.FromSeconds(5), token);
                        }
                    }
                    else existing.EnsureSuccessStatusCode();
                }
                await CreateJobAsync(job, "PT30M", token);
            }

            var settings = new List<object>
            {
                new { name = "RIVETLINE_INPUT", value = input.AbsoluteUri },
                new { name = "RIVETLINE_OUTPUT", value = output.AbsoluteUri }
            };
            string install;
            if (gallery is null)
            {
                settings.Add(new { name = "RIVETLINE_IMAGE", value = image.AbsoluteUri });
                install = """curl --silent --show-error --fail --retry 3 "$RIVETLINE_IMAGE" -o worker.tar; run_docker load -i worker.tar;""";
            }
            else
            {
                var revision = Path.GetFileNameWithoutExtension(CloudAuthentication.Required(configuration, "Cloud:WorkerImageBlob"));
                settings.Add(new { name = "RIVETLINE_REVISION", value = revision });
                install = """test "$(run_docker inspect -f "{{index .Config.Labels \"org.opencontainers.image.revision\"}}" rivetline-cloud-task:worker)" = "$RIVETLINE_REVISION";""";
            }
            await SubmitAsync($"jobs/{job}/tasks", new
            {
                id = "build",
                commandLine = $$"""
                    /bin/bash -c 'set -euo pipefail;
                    run_docker() { if [[ -w /var/run/docker.sock ]]; then docker "$@"; else sudo -n docker "$@"; fi; };
                    {{install}}
                    run_docker run --pull=never --rm -v /var/run/docker.sock:/var/run/docker.sock -e BUILDX_BUILDER=rivetline-job
                    rivetline-cloud-task:worker run-cloud-build "$RIVETLINE_INPUT" "$RIVETLINE_OUTPUT"'
                    """.ReplaceLineEndings(" "),
                userIdentity = new { autoUser = new { scope = "task", elevationLevel = "admin" } },
                environmentSettings = settings,
                constraints = new { maxWallClockTime = "PT20M", maxTaskRetryCount = 0 }
            }, token);

            if (report is not null) await report(new(DateTimeOffset.UtcNow, BuildStep.WaitingForWorker));
            var started = false;
            var reported = 0;
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(3));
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
                    {
                        if (report is not null) await report(new(DateTimeOffset.UtcNow, BuildStep.WorkerRejected));
                        throw new IOException($"Azure Batch could not schedule the isolated build ({failureCode.GetString()}).");
                    }
                    continue;
                }
                response.EnsureSuccessStatusCode();
                using var payload = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(token));
                var state = payload.RootElement.GetProperty("state").GetString();
                if (state is not ("running" or "completed")) continue;
                var hasExecution = payload.RootElement.TryGetProperty("executionInfo", out var execution);
                int? code = hasExecution && execution.TryGetProperty("exitCode", out var exit) && exit.TryGetInt32(out var value)
                    ? value : null;
                if (report is not null)
                {
                    if (!started && (state == "running" || code.HasValue))
                    {
                        var start = hasExecution && execution.TryGetProperty("startTime", out var time) && time.TryGetDateTimeOffset(out var at)
                            ? at : DateTimeOffset.UtcNow;
                        await report(new(start, BuildStep.WorkerStarted));
                        started = true;
                    }
                    var lines = await ReadPhasesAsync(job, token);
                    foreach (var line in lines.Skip(reported))
                        await report(line);
                    reported = Math.Max(reported, lines.Count);
                    if (state == "completed")
                        await report(new(DateTimeOffset.UtcNow, code.HasValue ? BuildStep.WorkerExited : BuildStep.WorkerRejected, ExitCode: code));
                }
                if (state != "completed") continue;
                if (code == 0) return;
                throw new IOException("The isolated Azure build worker failed.");
            }
        }
        finally
        {
            if (!token.IsCancellationRequested)
                await TerminateAsync(job);
        }
    }

    // Batch returns the entire stdout snapshot. Only accept complete, typed SDK phase markers.
    // Older workers, a missing task file or an unavailable log must not affect the build result.
    private async Task<IReadOnlyList<BuildLine>> ReadPhasesAsync(string job, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            using var response = await SendAsync(HttpMethod.Get, $"jobs/{job}/tasks/build/files/stdout.txt", null, deadline.Token);
            if (!response.IsSuccessStatusCode) return [];
            await response.Content.LoadIntoBufferAsync(16384, deadline.Token);
            var text = System.Text.Encoding.UTF8.GetString(await response.Content.ReadAsByteArrayAsync(deadline.Token));
            var result = new List<BuildLine>();
            foreach (var line in text.Split('\n').SkipLast(1))
            {
                if (line.Split(' ') is ["RIVETLINE_PHASE", var timestamp, var phase]
                    && DateTimeOffset.TryParseExact(timestamp, "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var at)
                    && Enum.TryParse<DistributionBuildPhase>(phase, out var parsed) && parsed.ToString() == phase
                    && BuildLine.StepFor(parsed) is { } step)
                    result.Add(new(at, step));
            }
            return result;
        }
        catch (Exception e) when (!token.IsCancellationRequested && e is HttpRequestException or IOException or OperationCanceledException)
        {
            return [];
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
