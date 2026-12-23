using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using ValenceWorks.Rivetline.Studio;
using ValenceWorks.Rivetline.Studio.Hosting;
using Azure;
using Azure.Core.Pipeline;
using Azure.Storage.Blobs;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using ValenceWorks.Rivetline.Studio.Cloud;
using ValenceWorks.Rivetline.Studio.Entitlements;

internal static class CloudCatalogCheck
{
    internal static async Task RunAsync(string root)
    {
        var folder = Path.Combine(root, "catalog-test");
        var config = new ConfigurationManager { ["Cloud:WorkspaceRoot"] = folder };
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        using var store = new Storage(first);
        var blobs = new BlobServiceClient(new Uri("https://storage.example.test"),
            new BlobClientOptions { Transport = new HttpClientTransport(store) });
        using var files = new CloudWorkspaceFiles(blobs, config, new PreviewEntitlements());

        async Task<string> Read(Guid workspace, bool reusable = true, string method = "GET", bool fail = false)
        {
            var context = new DefaultHttpContext();
            context.Request.Method = method;
            context.Request.Path = "/workspace-summary";
            if (reusable) context.SetEndpoint(new Endpoint(null, new EndpointMetadataCollection(new CatalogRead()), null));
            string? path = null;
            await files.RunAsync(workspace, context, () =>
            {
                path = (string)context.Items[CloudWorkspaceAccess.CatalogKey]!;
                var data = Path.Combine(path, "value");
                if (store.Missing) Check(!File.Exists(data));
                else Check(File.ReadAllText(data) == (workspace == first ? "A" : "B") + store.Version);
                if (fail)
                {
                    File.WriteAllText(data, "uncommitted");
                    context.Response.StatusCode = 400;
                }
                return Task.CompletedTask;
            });
            return path!;
        }

        // Reproduce the six reads for a two-host feature review with the real ZIP and Azure SDK.
        var original = await Read(first);
        for (var i = 1; i < 6; i++) Check(await Read(first) == original);
        Check(store.Downloads == 1 && store.Checks == 5);
        var other = await Read(second);
        Check(other != original && store.Downloads == 2);
        Check(!Directory.Exists(await Read(first, reusable: false)));
        Check(!Directory.Exists(await Read(first, method: "POST", fail: true)));
        Check(await Read(first) == original);
        store.Version++;
        var updated = await Read(first);
        Check(updated != original && !Directory.Exists(original));
        store.Unavailable = true;
        try { await Read(first); throw new Exception("Stale catalog returned during a storage failure"); }
        catch (RequestFailedException error) when (error.Status == 403) { }
        Check(!Directory.Exists(updated));
        store.Unavailable = false;
        Check(!Directory.Exists(await Read(first, fail: true)));
        var fresh = await Read(first);
        store.Missing = true;
        Check(!Directory.Exists(await Read(first)) && !Directory.Exists(fresh));
        files.Dispose();
        Check(!Directory.Exists(other));
        Check(!Directory.EnumerateDirectories(folder).Any());

        var clock = new Clock();
        using var cache = new CatalogReadCache(clock, capacity: 10);
        CatalogSnapshot Make(long size) => new(Directory.CreateDirectory(Path.Combine(folder, Guid.NewGuid().ToString())).FullName,
            new ETag("test"), size);
        var small = Make(6);
        cache.Return(first, small);
        clock.Now += TimeSpan.FromSeconds(1);
        cache.Return(second, Make(6));
        Check(!Directory.Exists(small.Directory));
        var leased = cache.Take(second)!;
        cache.Return(first, Make(11));
        Check(cache.Take(first) is null && Directory.Exists(leased.Directory));
        var idle = Make(2);
        cache.Return(first, idle);
        clock.Now += TimeSpan.FromMinutes(4);
        clock.Tick();
        Check(!Directory.Exists(idle.Directory) && Directory.Exists(leased.Directory));
        cache.Return(second, leased);
        clock.Now += TimeSpan.FromMinutes(4);
        Check(cache.Take(second) is null && !Directory.Exists(leased.Directory));
        Console.WriteLine("Passed catalog isolation, six reads with one download, version changes, write isolation, eviction and storage failures.");
    }

    internal static async Task VerifyHostAsync(WebApplicationBuilder builder)
    {
        var identity = new CloudConnectionCheck();
        using var store = new Storage(Guid.Empty);
        builder.Configuration["Cloud:ApplicationLibrary"] = "true";
        builder.Services.AddSingleton<IStartupFilter>(identity);
        builder.Services.AddSingleton(new BlobServiceClient(new Uri("https://storage.example.test"),
            new BlobClientOptions { Transport = new HttpClientTransport(store) }));
        builder.Services.AddSingleton<CloudWorkspaceFiles>();
        await using var app = StudioHosting.Build(builder);
        var routes = ((IEndpointRouteBuilder)app).DataSources.SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>().Where(route => route.Metadata.GetMetadata<CatalogRead>() is not null).ToArray();
        foreach (var name in new[] { "workspace-summary", "composition-inspection", "contributions", "capabilities", "presets",
            "host-mappings", "recipe-templates", "host-definitions" })
            Check(routes.Single(route => route.RoutePattern.RawText == "/api/w/{workspaceId:guid}/" + name)
                .Metadata.GetMetadata<CatalogRead>()!.Scope == CatalogScope.Metadata);
        Check(routes.Single(route => route.RoutePattern.RawText == "/api/w/{workspaceId:guid}/discovery")
            .Metadata.GetMetadata<CatalogRead>()!.Scope == CatalogScope.Packages);
        const string reviewPath = "/api/w/{workspaceId:guid}/composition-reviews";
        var review = routes.Single(route => route.RoutePattern.RawText == reviewPath);
        foreach (var route in routes)
        {
            var verb = route == review ? "POST" : "GET";
            Check(route.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods is [var method] && method == verb);
            Check(route.Metadata.GetMetadata<CatalogRead>()!.Method == verb);
        }
        // Exercise the real OnStarting upload path even when CI has no installed planner.
        static IResult Inspect(HttpContext context)
        {
            var directory = (string)context.Items[CloudWorkspaceAccess.CatalogKey]!;
            return Results.Ok(Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
                .Select(file => Path.GetRelativePath(directory, file).Replace('\\', '/')).Order().ToArray());
        }
        app.MapGet("/api/w/{workspaceId:guid}/test-summary", Inspect)
            .WithMetadata(routes.Single(route => route.RoutePattern.RawText!.EndsWith("/workspace-summary"))
                .Metadata.GetMetadata<CatalogRead>()!);
        app.MapPost("/api/w/{workspaceId:guid}/test-plan", Inspect)
            .WithMetadata(review.Metadata.GetMetadata<CatalogRead>()!);
        await app.StartAsync();
        try
        {
            var accounts = app.Services.GetRequiredService<CloudAccounts>();
            var owner = await accounts.AccountAsync(new("https://example.test", Guid.NewGuid().ToString()), default);
            var workspace = await accounts.CreateAsync(owner, new("Catalog"), default);
            using var http = new HttpClient { BaseAddress = new Uri($"{app.Urls.Single()}/api/w/{workspace.Id}/") };
            http.DefaultRequestHeaders.Add("X-Rivetline-Studio", "1");
            identity.Account = owner;
            foreach (var route in new[] { "workspace-summary", "applications", "dependency-source-rules" })
                (await http.GetAsync(route)).EnsureSuccessStatusCode();
            Check(store.Downloads == 1 && store.Checks == 3);
            identity.Account = null;
            Check((await http.GetAsync("workspace-summary")).StatusCode == HttpStatusCode.Unauthorized);
            Check(store.Downloads == 1 && store.Checks == 3);
            identity.Account = await accounts.AccountAsync(new("https://example.test", Guid.NewGuid().ToString()), default);
            Check((await http.GetAsync("workspace-summary")).StatusCode == HttpStatusCode.NotFound);
            Check(store.Downloads == 1 && store.Checks == 3);
            identity.Account = owner;
            (await http.PostAsync("test-plan", null)).EnsureSuccessStatusCode();
            (await http.GetAsync("workspace-summary")).EnsureSuccessStatusCode();
            Check(store.Version == 1 && store.Downloads == 1 && store.Checks == 5);
            var rules = new[] { new SourceRule(Guid.Empty, "Orders.*") };
            (await http.PostAsJsonAsync("dependency-source-rules", rules)).EnsureSuccessStatusCode();
            Check(store.Version == 2);
            var saved = await http.GetFromJsonAsync<SourceRule[]>("dependency-source-rules");
            Check(saved!.SequenceEqual(rules) && store.Downloads == 3 && store.Checks == 5);
            await CheckLargeCatalogAsync(http, store, rules);
            Console.WriteLine("Passed hosted catalog reuse, read-only review POST, membership recheck and conditional save followed by a fresh read.");
        }
        finally { await app.StopAsync(); }
    }

    private static async Task CheckLargeCatalogAsync(HttpClient http, Storage store, SourceRule[] rules)
    {
        var prefix = $"applications/{Guid.NewGuid():N}/application/";
        var package = prefix + "profile/archives/backend/packages/test.nupkg";
        var bundle = prefix + "bundle.zip";
        var data = new byte[8 * 1024 * 1024];
        data[^1] = 42;
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var name in new[] { bundle, package })
            {
                using var output = zip.CreateEntry(name, CompressionLevel.NoCompression).Open();
                output.Write(data);
            }
            zip.CreateEntry("empty/");
            using var writer = new StreamWriter(zip.CreateEntry("marker").Open());
            writer.Write("complete");
        }
        store.Written = buffer.ToArray();
        store.Version++;
        (await http.GetAsync("workspace-summary")).EnsureSuccessStatusCode();
        Check(await http.GetFromJsonAsync<string[]>("test-summary") is ["marker"]);
        var summaryBytes = store.RangeBytes;
        Check(summaryBytes > 0 && summaryBytes < data.Length / 4);
        var downloads = store.Downloads;
        foreach (var path in new[] { "application-bundles", "applications", "recipe-templates", "host-definitions" })
            (await http.GetAsync(path)).EnsureSuccessStatusCode();
        Check(store.RangeBytes == summaryBytes && store.Downloads == downloads);
        var plan = (await http.PostAsync("test-plan", null)).EnsureSuccessStatusCode();
        Check((await plan.Content.ReadFromJsonAsync<string[]>())!.SequenceEqual([package, "marker"]));
        var planBytes = store.RangeBytes - summaryBytes;
        Check(planBytes >= data.Length && planBytes < store.Written.Length);
        (await http.GetAsync("workspace-summary")).EnsureSuccessStatusCode();
        Check(store.RangeBytes == summaryBytes + planBytes);

        // A write after a partial read must still carry both payloads through the real upload.
        (await http.PostAsJsonAsync("dependency-source-rules", rules)).EnsureSuccessStatusCode();
        using var saved = new ZipArchive(new MemoryStream(store.Written));
        foreach (var name in new[] { package, bundle })
        {
            using var contents = saved.GetEntry(name)!.Open();
            using var copy = new MemoryStream();
            await contents.CopyToAsync(copy);
            Check(copy.ToArray().SequenceEqual(data));
        }
        store.RejectRange = true;
        Check(!(await http.GetAsync("workspace-summary")).IsSuccessStatusCode);
        store.RejectRange = false;
        (await http.GetAsync("workspace-summary")).EnsureSuccessStatusCode();
        Check(store.RangeBytes > summaryBytes + planBytes);

        using var malformed = new MemoryStream();
        using (var zip = new ZipArchive(malformed, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var output = zip.CreateEntry(bundle, CompressionLevel.NoCompression).Open())
                output.Write(data);
            zip.CreateEntry("../outside");
        }
        store.Written = malformed.ToArray();
        store.Version++;
        Check(!(await http.GetAsync("workspace-summary")).IsSuccessStatusCode);
        Console.WriteLine($"Passed cold catalog summary ({summaryBytes} bytes), plan ({planBytes} bytes), complete save and range failure recovery.");
    }

    private static void Check(bool condition, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!condition) throw new Exception($"Catalog read check failed at line {line}");
    }

    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
        internal Action Tick { get; private set; } = null!;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Tick = () => callback(state);
            return new Timer(callback, state, Timeout.Infinite, Timeout.Infinite);
        }
    }

    private sealed class Storage(Guid first) : HttpMessageHandler
    {
        internal int Version = 1, Checks, Downloads;
        internal bool Unavailable, Missing;
        internal byte[]? Written;
        internal long RangeBytes;
        internal bool RejectRange;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            if (Unavailable || Missing)
            {
                response.StatusCode = Missing ? HttpStatusCode.NotFound : HttpStatusCode.Forbidden;
                response.Headers.Add("x-ms-error-code", Missing ? "BlobNotFound" : "AuthorizationFailure");
            }
            else
            {
                response.Headers.ETag = new($"\"v{Version}\"");
                if (request.Method == HttpMethod.Put)
                {
                    Check(request.Headers.IfMatch.Single().Tag == response.Headers.ETag.Tag);
                    Written = await request.Content!.ReadAsByteArrayAsync(token);
                    response.StatusCode = HttpStatusCode.Created;
                    response.Headers.ETag = new($"\"v{++Version}\"");
                }
                else if (request.Method == HttpMethod.Head)
                {
                    Checks++;
                    response.Content.Headers.ContentLength = Written?.Length ?? 0;
                }
                else if (request.Headers.TryGetValues("x-ms-range", out var ranges))
                {
                    Check(request.Method == HttpMethod.Get && request.Headers.IfMatch.Single().Tag == response.Headers.ETag.Tag);
                    if (RejectRange)
                    {
                        response.StatusCode = HttpStatusCode.PreconditionFailed;
                        response.Headers.Add("x-ms-error-code", "ConditionNotMet");
                        return response;
                    }
                    var range = System.Net.Http.Headers.RangeHeaderValue.Parse(ranges.Single()).Ranges.Single();
                    var start = (int)range.From!.Value;
                    var size = Written!.Length;
                    var end = (int)Math.Min(range.To ?? size - 1, size - 1);
                    RangeBytes += end - start + 1;
                    response.StatusCode = HttpStatusCode.PartialContent;
                    response.Content = new ByteArrayContent(Written, start, end - start + 1);
                    response.Content.Headers.ContentRange = new(start, end, size);
                }
                else
                {
                    Check(request.Method == HttpMethod.Get);
                    Downloads++;
                    using var data = new MemoryStream();
                    using (var zip = new ZipArchive(data, ZipArchiveMode.Create, leaveOpen: true))
                    using (var writer = new StreamWriter(zip.CreateEntry("value").Open()))
                        writer.Write((request.RequestUri!.AbsolutePath.EndsWith($"{first:N}.zip") ? "A" : "B") + Version);
                    response.Content = new ByteArrayContent(Written ?? data.ToArray());
                }
            }
            return response;
        }
    }
}
