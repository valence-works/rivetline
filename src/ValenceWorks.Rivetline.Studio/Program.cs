using System.Text.Json;
using System.Text.Json.Serialization;
using ValenceWorks.Rivetline;
using ValenceWorks.Rivetline.Studio;

var builder = WebApplication.CreateBuilder(args);
var workerMode = builder.Configuration.GetValue("RIVETLINE_STUDIO_WORKER", false);
builder.WebHost.ConfigureKestrel(server => server.Limits.MaxRequestBodySize = 64 * 1024);
builder.Services.ConfigureHttpJsonOptions(options => options.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));

if (workerMode)
{
    builder.Services.AddSingleton<IDistributionBuilder, DistributionBuilder>();
    builder.Services.AddSingleton<Workspace>();
    builder.Services.AddSingleton<BuildQueue>();
    builder.Services.AddHostedService(services => services.GetRequiredService<BuildQueue>());
}
else
{
    var workerUrl = builder.Configuration["RIVETLINE_WORKER_URL"] ?? "http://worker:8080";
    builder.Services.AddHttpClient("worker", client =>
    {
        client.BaseAddress = new Uri(workerUrl, UriKind.Absolute);
        client.Timeout = TimeSpan.FromSeconds(30);
    }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
}

var app = builder.Build();
app.MapGet("/health", () => Results.Ok());

if (workerMode)
{
    app.Use(async (context, next) =>
    {
        try
        {
            await next(context);
        }
        catch (Exception error) when (error is ArgumentException or BadHttpRequestException or JsonException)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsJsonAsync(new { error = error.Message });
        }
        catch (FileNotFoundException)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            await context.Response.WriteAsJsonAsync(new { error = "This edition or build could not be found." });
        }
    });

    var api = app.MapGroup("/api");
    api.MapGet("/settings", (Workspace workspace) => workspace.Settings);
    api.MapGet("/editions", (Workspace workspace) => workspace.Editions());
    api.MapPost("/editions", (EditionInput input, Workspace workspace) => workspace.Create(input));
    api.MapPost("/editions/{id:guid}", (Guid id, EditionInput input, Workspace workspace) => workspace.Save(id, input));
    api.MapPost("/editions/{id:guid}/duplicate", (Guid id, EditionName input, Workspace workspace) => workspace.Duplicate(id, input.Name));
    api.MapGet("/editions/{id:guid}/builds", (Guid id, Workspace workspace) => workspace.Builds(id));
    api.MapPost("/editions/{id:guid}/builds", (Guid id, BuildQueue queue) => Results.Accepted(value: queue.Enqueue(id)));
    api.MapGet("/builds/{id:guid}", (Guid id, Workspace workspace) => workspace.Build(id));
    api.MapGet("/builds/{id:guid}/downloads/{kind}", (Guid id, string kind, Workspace workspace) =>
        workspace.Download(id, kind) is { } download
            ? Results.File(download.Path, download.ContentType, download.Name, enableRangeProcessing: true)
            : Results.NotFound());
}
else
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

        using var target = new HttpRequestMessage(new HttpMethod(request.Method), request.Path.ToUriComponent());
        if (HttpMethods.IsPost(request.Method) && request.ContentType is { } contentType)
        {
            target.Content = new StreamContent(request.Body);
            target.Content.Headers.TryAddWithoutValidation("Content-Type", contentType);
        }
        if (request.Headers.Range is { Count: > 0 } range)
            target.Headers.TryAddWithoutValidation("Range", range.ToArray());

        try
        {
            using var response = await clients.CreateClient("worker").SendAsync(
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
    });
}

app.Run();
