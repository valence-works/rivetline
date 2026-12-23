using CShells.Features;

namespace ValenceWorks.Rivetline.Studio.Hosting;

[ShellFeature("Studio.Local")]
public sealed class LocalFeature(WebApplicationBuilder builder) : IStudioHost
{
    public void ConfigureServices(IServiceCollection services)
    {
        var workerUrl = builder.Configuration["RIVETLINE_WORKER_URL"] ?? "http://worker:8080";
        foreach (var (name, timeout) in new[] { ("worker", TimeSpan.FromSeconds(30)),
                     ("dependency-review", TimeSpan.FromSeconds(120)), ("workspace-backup", Timeout.InfiniteTimeSpan) })
        {
            services.AddHttpClient(name, client =>
            {
                client.BaseAddress = new Uri(workerUrl, UriKind.Absolute);
                client.Timeout = timeout;
            }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        }
    }

    public void Configure(WebApplication app)
    {
        app.Use(async (context, next) =>
        {
            var host = context.Request.Host.Host;
            if (host is not ("127.0.0.1" or "localhost"))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            context.Response.Headers["Cross-Origin-Resource-Policy"] = "same-origin";
            await next(context);
        });
        app.UseDefaultFiles();
        app.UseStaticFiles();
        app.MapMethods("/api/{**path}", ["GET", "POST"], async (HttpContext context, IHttpClientFactory clients) =>
        {
            var request = context.Request;
            if (HttpMethods.IsPost(request.Method) && request.Headers["X-Rivetline-Studio"] != "1")
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            var largeTransfer = request.Path == "/api/workspace-backup" || request.Path == "/api/application-bundles/review" ||
                request.Path == "/api/application-bundles/compare" || request.Path == "/api/application-bundles/prepare" || request.Path.StartsWithSegments("/api/application-bundles/download");
            if (largeTransfer)
                CoreFeature.ConfigureBackupTransfer(context);
            using var target = new HttpRequestMessage(new HttpMethod(request.Method),
                new Uri(request.Path.ToUriComponent() + request.QueryString.ToUriComponent(), UriKind.Relative));
            if (HttpMethods.IsPost(request.Method) && request.ContentType is { } contentType)
            {
                target.Content = new StreamContent(request.Body);
                target.Content.Headers.TryAddWithoutValidation("Content-Type", contentType);
            }
            if (request.Headers.Range is { Count: > 0 } range)
                target.Headers.TryAddWithoutValidation("Range", range.ToArray());

            try
            {
                var clientName = largeTransfer || request.Path.StartsWithSegments("/api/application-bundles") ||
                    request.Path == "/api/trash/delete" ? "workspace-backup" :
                    request.Path.StartsWithSegments("/api/dependency-reviews") || request.Path == "/api/composition-reviews" ||
                    request.Path.StartsWithSegments("/api/catalogs") || request.Path.StartsWithSegments("/api/presets") ||
                    request.Path == "/api/host-pairs" ||
                    request.Path.StartsWithSegments("/api/git-repositories") || request.Query.ContainsKey("approval") ? "dependency-review" : "worker";
                using var response = await clients.CreateClient(clientName).SendAsync(
                    target, HttpCompletionOption.ResponseHeadersRead, context.RequestAborted);
                context.Response.StatusCode = (int)response.StatusCode;
                foreach (var header in response.Content.Headers)
                    context.Response.Headers[header.Key] = header.Value.ToArray();
                await response.Content.CopyToAsync(context.Response.Body, context.RequestAborted);
            }
            catch (HttpRequestException) when (!context.Response.HasStarted)
            {
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                await context.Response.WriteAsJsonAsync(new { error = "The build worker is unavailable. Check the Compose worker service." });
            }
            catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested && !context.Response.HasStarted)
            {
                context.Response.StatusCode = StatusCodes.Status504GatewayTimeout;
                await context.Response.WriteAsJsonAsync(new { error = "The worker did not respond in time. Try again." });
            }
        });
    }
}
