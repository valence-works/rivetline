using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using ValenceWorks.Rivetline;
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
        ReviewTimingCheck.VerifyScope();
        CheckPlanReuse(root);
        await CheckVerifiedPackagesAsync(root);
        CheckReaderBatches(root);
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

        await CheckContentAsync(root);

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

    private static async Task CheckVerifiedPackagesAsync(string root)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "verified")).FullName;
        var path = Path.Combine(folder, "package");
        var copy = Path.Combine(folder, "copy");
        var bytes = new byte[128 * 1024 + 1];
        bytes[^1] = 17;
        File.WriteAllBytes(path, bytes);
        var pin = Workspace.HashPackage(path);
        var address = await CatalogContent.HashAsync(path, default);
        var budget = new VerificationBudget(bytes.Length);
        var snapshot = new CatalogSnapshot(folder, new ETag("1"), 0) { Verified = new(budget) };
        var first = snapshot.Verified;
        var second = new VerifiedPackages(budget);
        Check(first.Capture(path, address, default) && first.Match(path, null) == pin);
        Check(second.Match(path, null) is null && !second.Capture(path, address, default));
        var fallback = new CatalogPackages(new BlobClient(new Uri("https://storage.example.test/catalog/file")),
            snapshot.Version, folder, new ReviewPlans(), second);
        Check(fallback.PackageHash(path) == pin);
        File.Copy(path, copy);
        first.Copied(path, copy);
        Check(first.Match(copy, null) == pin);
        var timestamp = File.GetLastWriteTimeUtc(copy);
        bytes[^1]++;
        File.WriteAllBytes(copy, bytes);
        File.SetLastWriteTimeUtc(copy, timestamp);
        Check(first.Match(copy, null) is null && first.Match(path, null) == pin);
        File.WriteAllBytes(copy, [.. bytes, 42]);
        Check(first.Match(copy, null) is null);
        File.WriteAllBytes(copy, [17]);
        Check(first.Match(copy, null) is null);
        snapshot.Delete();
        Check(first.Match(path, null) is null);
        Directory.CreateDirectory(folder);
        bytes[^1]--;
        File.WriteAllBytes(path, bytes);
        Check(second.Capture(path, address, default));
        second.Clear();
        Console.WriteLine("Passed exact package comparisons, independent copies, workspace budget fallback and eviction.");
    }

    private static async Task CheckContentAsync(string root)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "content-check")).FullName;
        var config = new ConfigurationManager { ["Cloud:WorkspaceRoot"] = folder };
        var workspace = Guid.NewGuid();
        using var store = new Storage(workspace);
        var blobs = new BlobServiceClient(new Uri("https://storage.example.test"),
            new BlobClientOptions { Transport = new HttpClientTransport(store) });
        using var files = new CloudWorkspaceFiles(blobs, config, new PreviewEntitlements());
        var catalog = Directory.CreateDirectory(Path.Combine(folder, "input")).FullName;
        string Add(byte last)
        {
            var dir = Directory.CreateDirectory(Path.Combine(catalog, "applications", Guid.NewGuid().ToString("N"),
                "application", "profile", "archives", "feed")).FullName;
            var path = Path.Combine(dir, "part.1.0.0.nupkg");
            var bytes = new byte[16384];
            bytes[^1] = last;
            File.WriteAllBytes(path, bytes);
            return Path.GetRelativePath(catalog, path).Replace('\\', '/');
        }
        var a = Add(1);
        var b = Add(1);
        var c = Add(2);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(Path.Combine(catalog, a), UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.SetUnixFileMode(Path.Combine(catalog, b), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        using var original = new MemoryStream();
        ZipFile.CreateFromDirectory(catalog, original, CompressionLevel.NoCompression, false);
        store.Written = original.ToArray();
        // An existing workspace just at its limit still fits after a normal save.
        var boundary = Path.Combine(folder, "boundary.zip");
        Check(await CatalogContent.WriteAsync(catalog, boundary, default, original.Length) == 0);
        Check(new FileInfo(boundary).Length == original.Length);
        File.Delete(boundary);
        try
        {
            await CatalogContent.WriteAsync(catalog, boundary, default, original.Length - 1);
            throw new Exception("A catalog too large for rollback was accepted.");
        }
        catch (IOException) { }
        await files.RewriteAsync(workspace, true, default);
        Check(store.Version == 2 && store.Written.Length < original.Length);
        var compact = store.Written;
        await files.RewriteAsync(workspace, true, default);
        Check(store.Version == 2);
        await files.RewriteAsync(workspace, false, default);
        using (var restored = new ZipArchive(new MemoryStream(store.Written)))
        {
            Check(restored.Entries.Count == 3 && store.Version == 3);
            foreach (var name in new[] { a, b, c })
            {
                var entry = restored.GetEntry(name)!;
                if (!OperatingSystem.IsWindows())
                    Check(((entry.ExternalAttributes >> 16) & 511) == (int)File.GetUnixFileMode(Path.Combine(catalog, name)));
                using var input = entry.Open();
                var bytes = new byte[16384];
                input.ReadExactly(bytes);
                Check(bytes.SequenceEqual(File.ReadAllBytes(Path.Combine(catalog, name))));
            }
        }

        // Rewriting the whole ZIP drops the last reference without affecting another
        // package having the same ID and version but different bytes.
        File.Delete(Path.Combine(catalog, a));
        File.Delete(Path.Combine(catalog, b));
        var next = Path.Combine(folder, "next.zip");
        await CatalogContent.WriteAsync(catalog, next, default);
        using (var zip = ZipFile.OpenRead(next))
            Check((await CatalogContent.ReadAsync(zip, default)).Single(e => e.Hash != null).Paths.SequenceEqual([c]));

        async Task RejectAsync(string? replacement)
        {
            using var broken = new MemoryStream();
            broken.Write(compact);
            using (var edit = new ZipArchive(broken, ZipArchiveMode.Update, true))
            {
                var old = replacement is null ? edit.Entries.First(e => e.FullName.StartsWith(".rivetline/sha512/"))
                    : edit.GetEntry(".rivetline/packages-v1.json")!;
                var name = old.FullName;
                old.Delete();
                using var writer = new StreamWriter(edit.CreateEntry(name).Open());
                writer.Write(replacement ?? "changed");
            }
            store.Written = broken.ToArray();
            try { await files.RewriteAsync(workspace, false, default); throw new Exception("Invalid content accepted"); }
            catch (InvalidDataException) { }
            Check(store.Version == 3 && !Directory.EnumerateDirectories(folder, "catalog-*").Any());
        }
        await RejectAsync(null);
        await RejectAsync("{");
        using var source = new ZipArchive(new MemoryStream(compact));
        using var reader = new StreamReader(source.GetEntry(".rivetline/packages-v1.json")!.Open());
        var index = await reader.ReadToEndAsync();
        await RejectAsync(index.Replace(b, a));
        await RejectAsync(index.Replace(a, a.Replace("/feed/", "/../")));
        await RejectAsync(index.Replace("part.1.0.0.nupkg", "marker"));
        Console.WriteLine("Passed content sharing, different bytes at the same identity, verified compact/expand and malformed catalog rejection.");
    }

    internal static async Task VerifyHostAsync(WebApplicationBuilder builder, CloudApplicationCheck.Publisher? publisher)
    {
        var identity = new CloudConnectionCheck();
        var log = new ReviewTimingCheck();
        builder.Services.AddSingleton<Microsoft.Extensions.Logging.ILogger<ReviewTimings>>(log);
        using var store = new Storage(Guid.Empty);
        var profile = CloudApplicationCheck.ConfigureProfile(builder);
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
        app.MapPost("/api/w/{workspaceId:guid}/test-staging", Inspect).WithMetadata(new TransientCatalog());
        var upgrade = routes.Single(route => route.RoutePattern.RawText!.Contains("/upgrades/"));
        var current = Guid.NewGuid();
        var next = Guid.NewGuid();
        static async Task<IResult> Select(HttpContext context, Guid application)
        {
            if (context.Items[typeof(CatalogPackages)] is CatalogPackages packages)
            {
                var directory = (string)context.Items[CloudWorkspaceAccess.CatalogKey]!;
                var profile = Path.Combine(directory, "applications", application.ToString("N"), "application", "profile");
                string[] ids = context.Request.Query.ContainsKey("dense")
                    ? Enumerable.Range(0, 64).Select(i => $"part{i}").ToArray() : ["test"];
                await packages.EnsureAsync(profile, ids.Select(id => ("archives/backend/packages", new PackageArchive(id, "1.0.0", "pin"))),
                    context.RequestAborted);
                foreach (var id in ids)
                {
                    var path = Path.Combine(profile, "archives/backend/packages", id + ".1.0.0.nupkg");
                    if (!File.Exists(path)) continue;
                    var expected = Workspace.HashPackage(path);
                    Check(packages.PackageHash(path) == expected && packages.PackageHash(path) == expected);
                    Check(packages.AlreadyVerified(path, await CatalogContent.HashAsync(path, context.RequestAborted)));
                    Check(!packages.AlreadyVerified(path, new string('0', 128)));
                }
            }
            return Inspect(context);
        }
        app.MapPost("/api/w/{workspaceId:guid}/test-plan", (HttpContext context, Guid workspaceId) => Select(context, current))
            .WithMetadata(review.Metadata.GetMetadata<CatalogRead>()!);
        app.MapGet("/api/w/{workspaceId:guid}/test-upgrade", (HttpContext context, Guid workspaceId) => Select(context, next))
            .WithMetadata(upgrade.Metadata.GetMetadata<CatalogRead>()!);
        app.MapGet("/api/w/{workspaceId:guid}/test-discovery", Inspect)
            .WithMetadata(routes.Single(route => route.RoutePattern.RawText!.EndsWith("/discovery"))
                .Metadata.GetMetadata<CatalogRead>()!);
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
            await CheckLargeCatalogAsync(http, store, rules, current, next, builder.Configuration["Cloud:WorkspaceRoot"]!);
            if (publisher is not null)
                await VerifyPublisherAsync(http, store, publisher, builder.Configuration["Cloud:WorkspaceRoot"]!);
            Console.WriteLine("Passed hosted catalog reuse, read-only review POST, membership recheck and conditional save followed by a fresh read.");
        }
        finally { await app.StopAsync(); }
        log.VerifyRequests(publisher is null ? null : builder.Configuration["Cloud:PlannerRoot"] ?? profile);
    }

    private static void CheckReaderBatches(string root)
    {
        const int mib = 1024 * 1024;
        var catalog = Directory.CreateDirectory(Path.Combine(root, "batch-check")).FullName;
        // A shared package can outweigh the whole second catalog. Its verified
        // copy must not leave the remaining downloads on a single reader.
        File.WriteAllText(Path.Combine(catalog, "installed"), "cached");
        var shared = new CatalogContent.Entry("object", 128 * mib, ["installed", "copy"], "shared");
        var remote = Enumerable.Range(0, 64).Select(i =>
            new CatalogContent.Entry($"remote-{i}", mib / 4, [$"remote-{i}"])).ToArray();
        var mixed = CatalogArchive.Batches([shared, .. remote], catalog);
        Check(mixed.Length == 4 && mixed.All(batch => batch.Count(item => item != shared) == 16));
        Check(mixed.SelectMany(batch => batch).Count(item => item == shared) == 1);
        Check(mixed.SelectMany(batch => batch).Where(item => item != shared).SequenceEqual(remote));
        Check(CatalogArchive.Batches([shared, .. remote.Skip(1)], catalog).Length == 1);

        // Midpoints keep the 18 MiB object off the first, almost full reader.
        var large = remote.Select(e => e with { Length = 2 * mib }).ToArray();
        large[11] = large[11] with { Length = 18 * mib };
        var split = CatalogArchive.Batches(large, catalog);
        Check(split.Length == 6 && split[1][0] == large[11]);
        Check(split.SelectMany(batch => batch).SequenceEqual(large));
        Check(split.Max(batch => batch.Sum(item => item.Length)) <= 26 * mib);
        Check(CatalogArchive.Batches(large[..63], catalog).Length == 1);

        // A single oversized download can span several bucket boundaries.
        // Copies must use only readers that already have a download.
        var skewed = remote.Prepend(new CatalogContent.Entry("big", 128 * mib, ["big"])).ToArray();
        var readers = CatalogArchive.Batches(skewed, catalog);
        var withCopy = CatalogArchive.Batches([shared, .. skewed], catalog);
        Check(readers.Length < 6 && withCopy.Length == readers.Length);
        Check(withCopy.All(batch => batch.Any(item => item != shared)));

        // Missing aliases and path-only legacy entries must count as downloads.
        File.Delete(Path.Combine(catalog, "installed"));
        Check(CatalogArchive.Batches([shared, .. remote], catalog).SelectMany(batch => batch).First() == shared);
    }

    private static void CheckPlanReuse(string root)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "review-inputs")).FullName;
        Directory.CreateDirectory(Path.Combine(folder, "cli"));
        string[] files = ["intent.json", "catalog.json", "preset.json", "inventory.json", "mappings.json",
            "revision", "cli/ValenceWorks.Keelchart.dll", "cli/keelchart.dll", "cli/keelchart.deps.json",
            "cli/keelchart.runtimeconfig.json"];
        foreach (var file in files) File.WriteAllText(Path.Combine(folder, file), file);
        string? Key() => ReviewPlans.Key(folder, folder, "intent.json", default);
        var key = Key() ?? throw new Exception("Expected a key for the standalone CLI.");
        var snapshot = new CatalogSnapshot(folder, new ETag("1"), 0);
        var plans = snapshot.Plans;
        plans.Remember(key, """{"value":1}""");
        plans.Read(key)!["value"] = 2;
        Check((int)plans.Read(key)!["value"]! == 1);
        Check(new CatalogSnapshot(folder, new ETag("2"), 0).Plans.Read(key) is null);
        foreach (var file in files)
        {
            var path = Path.Combine(folder, file);
            File.WriteAllText(path, file.ToUpperInvariant());
            Check(Key() != key);
            File.WriteAllText(path, file);
            Check(Key() == key);
        }
        File.WriteAllText(Path.Combine(folder, "cli", "other.dll"), "other");
        Check(Key() is null);
        for (var i = 0; i < 10; i++) plans.Remember(i.ToString(), "{}");
        Check(plans.Read(key) is null && plans.Read("1") is null && plans.Read("2") is not null);
        plans.Remember("oversize", new string('x', 4 * 1024 * 1024 + 1));
        Check(plans.Read("oversize") is null && plans.Read("2") is not null);
    }

    // Exercise the real scoped Workspace and both HTTP routes against the same
    // two-version catalog that produced the full-restore approval and review.
    private static async Task VerifyPublisherAsync(HttpClient http, Storage store, CloudApplicationCheck.Publisher publisher, string root)
    {
        store.Archive = publisher.Archive;
        store.Version++;
        var route = $"composition-reviews?application={publisher.Application}";
        using var response = await http.PostAsJsonAsync(route, publisher.Intent);
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<JsonElement>();
        Check(result.GetProperty("digest").GetString() == publisher.Digest);
        var upgrade = await http.GetFromJsonAsync<JsonElement>(
            $"editions/{publisher.Recipe}/upgrades/{publisher.Target}?application={publisher.Application}");
        Check(upgrade.GetProperty("review").GetString() == publisher.Review);
        var transferred = store.RangeBytes;
        var repeated = await http.GetFromJsonAsync<JsonElement>(
            $"editions/{publisher.Recipe}/upgrades/{publisher.Target}?application={publisher.Application}");
        Check(repeated.GetRawText() == upgrade.GetRawText() && store.RangeBytes == transferred);
        var cached = Directory.EnumerateDirectories(root, "catalog-*")
            .Select(d => Path.Combine(d, "catalog", "applications", publisher.Application.ToString("N")))
            .Single(Directory.Exists);
        var file = Directory.EnumerateFiles(cached, "*.nupkg", SearchOption.AllDirectories).First();
        // Change just the last byte, preserving path, size and timestamp.
        var modified = File.GetLastWriteTimeUtc(file);
        using (var stream = File.Open(file, FileMode.Open, FileAccess.ReadWrite))
        {
            stream.Position = stream.Length - 1;
            var last = stream.ReadByte();
            stream.Position--;
            stream.WriteByte((byte)(last ^ 1));
        }
        File.SetLastWriteTimeUtc(file, modified);
        var rejected = await http.PostAsJsonAsync(route, publisher.Intent);
        Check(rejected.StatusCode == HttpStatusCode.BadRequest && store.RangeBytes == transferred && !Directory.Exists(cached));
        (await http.PostAsJsonAsync(route, publisher.Intent)).EnsureSuccessStatusCode();
        Check(store.RangeBytes > transferred);
        Console.WriteLine("Passed selective publisher composition and upgrade, cached tamper rejection and recovery.");
    }

    private static async Task CheckLargeCatalogAsync(HttpClient http, Storage store, SourceRule[] rules, Guid current, Guid next, string root)
    {
        var prefix = $"applications/{current:N}/application/";
        const string relative = "profile/archives/backend/packages/test.1.0.0.nupkg";
        var package = prefix + relative;
        var other = $"applications/{next:N}/application/" + relative;
        var unused = prefix + "profile/archives/backend/packages/unused.1.0.0.nupkg";
        var bundle = prefix + "bundle.zip";
        var data = new byte[8 * 1024 * 1024];
        data[^1] = 42;
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var name in new[] { bundle, package, unused, other })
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
        var requests = store.Ranges;
        var plan = (await http.PostAsync("test-plan", null)).EnsureSuccessStatusCode();
        Check((await plan.Content.ReadFromJsonAsync<string[]>())!.SequenceEqual([package, "marker"]));
        var planBytes = store.RangeBytes - summaryBytes;
        Check(planBytes >= data.Length && planBytes < data.Length * 1.5);
        var planRequests = store.Ranges - requests;
        Check(planRequests is > 0 and <= 12);
        (await http.GetAsync("workspace-summary")).EnsureSuccessStatusCode();
        (await http.PostAsync("test-plan", null)).EnsureSuccessStatusCode();
        Check(store.RangeBytes == summaryBytes + planBytes && store.Downloads == downloads);
        var upgraded = await http.GetFromJsonAsync<string[]>("test-upgrade");
        Check(upgraded!.SequenceEqual(new[] { package, other, "marker" }.Order()));
        var upgradeBytes = store.RangeBytes - summaryBytes - planBytes;
        Check(upgradeBytes >= data.Length && upgradeBytes < data.Length * 1.5);
        Check(store.Downloads == downloads);

        // A changed catalog must not reuse selected files. A conflict during
        // package retrieval must discard the entire leased directory.
        store.Version++;
        Check(await http.GetFromJsonAsync<string[]>("test-summary") is ["marker"]);
        store.RejectRange = true;
        Check(!(await http.PostAsync("test-plan", null)).IsSuccessStatusCode);
        store.RejectRange = false;
        Check((await http.GetFromJsonAsync<string[]>("test-upgrade"))!.SequenceEqual([other, "marker"]));

        // A staged job gets a complete copy but cannot trigger a conversion or upload.
        var version = store.Version;
        var staged = (await http.PostAsync("test-staging", null)).EnsureSuccessStatusCode();
        Check((await staged.Content.ReadFromJsonAsync<string[]>())!.Contains(bundle) && store.Version == version);

        // A write after a partial read must still carry both payloads through the real upload.
        (await http.PostAsJsonAsync("dependency-source-rules", rules)).EnsureSuccessStatusCode();
        using var saved = new ZipArchive(new MemoryStream(store.Written));
        Check(saved.Entries.Count(e => e.FullName.StartsWith(".rivetline/sha512/")) == 1);
        Check(saved.GetEntry(package) is null && saved.GetEntry(bundle)!.Length == data.Length);
        var restored = Directory.CreateDirectory(Path.Combine(root, "verify-restore")).FullName;
        await CatalogArchive.RestoreAsync(saved, restored, default);
        Check(Directory.Exists(Path.Combine(restored, "empty")));
        foreach (var name in new[] { package, bundle, unused, other })
            Check(File.ReadAllBytes(Path.Combine(restored, name)).SequenceEqual(data));
        store.RejectRange = true;
        Check(!(await http.GetAsync("workspace-summary")).IsSuccessStatusCode);
        store.RejectRange = false;
        (await http.GetAsync("workspace-summary")).EnsureSuccessStatusCode();
        var selected = (await http.PostAsync("test-plan", null)).EnsureSuccessStatusCode();
        var listed = (await selected.Content.ReadFromJsonAsync<string[]>())!;
        Check(listed.Contains(package) && !listed.Contains(other) && !listed.Contains(unused));
        var prior = store.RangeBytes;
        var shared = (await http.GetFromJsonAsync<string[]>("test-upgrade"))!;
        Check(shared.Contains(package) && shared.Contains(other) && !shared.Contains(unused));
        Check(store.RangeBytes - prior < data.Length / 4);
        Check((await http.GetFromJsonAsync<string[]>("test-discovery"))!
            .SequenceEqual(Directory.EnumerateFiles(restored, "*", SearchOption.AllDirectories)
                .Select(file => Path.GetRelativePath(restored, file).Replace('\\', '/')).Where(name => name != bundle).Order()));

        // Four independent readers must agree on the version and extract disjoint
        // parts of a large plan. A failure in a later range discards all parts.
        var parts = Enumerable.Range(0, 64).Select(i => prefix + $"profile/archives/backend/packages/part{i}.1.0.0.nupkg").ToArray();
        using var dense = new MemoryStream();
        using (var zip = new ZipArchive(dense, ZipArchiveMode.Create, leaveOpen: true))
        {
            byte value = 0;
            foreach (var name in parts.Append(unused))
            {
                using var output = zip.CreateEntry(name, CompressionLevel.NoCompression).Open();
                data[0] = ++value;
                output.Write(data, 0, 256 * 1024);
            }
        }
        store.Written = dense.ToArray();
        store.Version++;
        (await http.GetAsync("workspace-summary")).EnsureSuccessStatusCode();
        store.RejectInterior = true;
        Check(!(await http.PostAsync("test-plan?dense", null)).IsSuccessStatusCode);
        store.RejectInterior = false;
        Check(await http.GetFromJsonAsync<string[]>("test-summary") is []);
        var result = (await http.PostAsync("test-plan?dense", null)).EnsureSuccessStatusCode();
        Check((await result.Content.ReadFromJsonAsync<string[]>())!.SequenceEqual(parts.Order()));
        var transferred = store.RangeBytes;
        (await http.PostAsync("test-plan?dense", null)).EnsureSuccessStatusCode();
        Check(store.RangeBytes == transferred);

        // Repeat the parallel read against indexed objects after a real save.
        (await http.PostAsJsonAsync("dependency-source-rules", rules)).EnsureSuccessStatusCode();
        using (var indexed = new ZipArchive(new MemoryStream(store.Written)))
            Check(indexed.Entries.Count(e => e.FullName.StartsWith(".rivetline/sha512/")) == 65);
        var indexedPlan = (await http.PostAsync("test-plan?dense", null)).EnsureSuccessStatusCode();
        Check((await indexedPlan.Content.ReadFromJsonAsync<string[]>())!.Where(n => n.EndsWith(".nupkg")).SequenceEqual(parts.Order()));

        var indexedBytes = store.RangeBytes;
        (await http.PostAsync("test-plan?dense", null)).EnsureSuccessStatusCode();
        Check(store.RangeBytes == indexedBytes);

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
        Console.WriteLine($"Passed cold catalog summary ({summaryBytes} bytes), plan ({planBytes} bytes in {planRequests} ranges), complete save and range failure recovery.");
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
        internal int Version = 1, Checks, Downloads, Ranges;
        internal bool Unavailable, Missing;
        internal byte[]? Written;
        internal string? Archive;
        private long Size => Archive is null ? Written?.Length ?? 0 : new FileInfo(Archive).Length;
        internal long RangeBytes;
        internal bool RejectRange, RejectInterior;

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
                    response.Content.Headers.ContentLength = Size;
                }
                else if (request.Headers.TryGetValues("x-ms-range", out var ranges))
                {
                    Check(request.Method == HttpMethod.Get && request.Headers.IfMatch.Single().Tag == response.Headers.ETag.Tag);
                    var range = System.Net.Http.Headers.RangeHeaderValue.Parse(ranges.Single()).Ranges.Single();
                    var start = (int)range.From!.Value;
                    if (RejectRange || RejectInterior && start is > 8 * 1024 * 1024 and < 12 * 1024 * 1024)
                    {
                        response.StatusCode = HttpStatusCode.PreconditionFailed;
                        response.Headers.Add("x-ms-error-code", "ConditionNotMet");
                        return response;
                    }
                    var size = Size;
                    var end = (int)Math.Min(range.To ?? size - 1, size - 1);
                    Interlocked.Increment(ref Ranges);
                    Interlocked.Add(ref RangeBytes, end - start + 1);
                    response.StatusCode = HttpStatusCode.PartialContent;
                    if (Archive is null) response.Content = new ByteArrayContent(Written!, start, end - start + 1);
                    else
                    {
                        using var stream = File.OpenRead(Archive);
                        stream.Position = start;
                        var bytes = new byte[end - start + 1];
                        await stream.ReadExactlyAsync(bytes, token);
                        response.Content = new ByteArrayContent(bytes);
                    }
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
