using System.IO.Compression;
using System.Net;
using Azure.Core.Pipeline;
using Azure.Storage.Blobs;
using Microsoft.Extensions.Configuration;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using ValenceWorks.Rivetline.Studio;
using ValenceWorks.Rivetline.Studio.Cloud;
using ValenceWorks.Rivetline.Studio.Entitlements;
using ValenceWorks.Rivetline.Studio.Hosting;

var root = Directory.CreateTempSubdirectory("rivetline-studio-checks-");
var database = Environment.GetEnvironmentVariable("RIVETLINE_CHECK_DATABASE");
try
{
    await using (var local = StudioHosting.Build(Builder()))
    {
        Check(local.Services.GetService<IStudioEntitlements>() is null, "Local applied a plan");
        Check(HasRoute(local, "/api/{**path}") && !HasRoute(local, "/cloud"), "Local proxy routes");
    }

    await using (var worker = StudioHosting.Build(Builder(worker: true)))
    {
        Check(worker.Services.GetService<IStudioEntitlements>() is null, "Worker applied a plan");
        Check(HasRoute(worker, "/api/settings") && HasRoute(worker, "/api/capabilities/preview")
            && !HasRoute(worker, "/cloud"), "Worker routes");
    }

    Reject<InvalidOperationException>(() => StudioHosting.Build(Builder(worker: true, cloud: true)));
    Reject<InvalidOperationException>(() => StudioHosting.Build(Builder(catalog: true, cloud: true)));
    Reject<InvalidOperationException>(() => StudioHosting.Build(Builder(catalog: true, worker: true)));

    // Compose the actual Azure registrations without starting dispatchers or accessing external services.
    await using (var production = StudioHosting.Build(Builder(cloud: true, production: true)))
    {
        Check(production.Services.GetRequiredService<IStudioEntitlements>() is PreviewEntitlements, "Production policy");
        _ = production.Services.GetRequiredService<CloudBuildJobs>();
        _ = production.Services.GetRequiredService<CloudWorkspaceFiles>();
        Check(HasRoute(production, "/api/w/{workspaceId:guid}/builds/{id:guid}/downloads/{kind}")
            && !HasRoute(production, "/api/builds"), "Production build routes");
    }

    var incomplete = Builder(cloud: true, production: true);
    var cloudOnly = new CloudFeature(incomplete);
    cloudOnly.ConfigureServices(incomplete.Services);
    await using (var missingPolicy = incomplete.Build())
        Reject<InvalidOperationException>(() => cloudOnly.Configure(missingPolicy));

    await using var hosted = StudioHosting.Build(Builder(cloud: true));
    Check(HasRoute(hosted, "/cloud") && HasRoute(hosted, "/api/w/{workspaceId:guid}/settings")
        && !HasRoute(hosted, "/api/settings") && !HasRoute(hosted, "/api/w/{workspaceId:guid}/capabilities/preview"),
        "Cloud must expose only workspace-scoped shared operations");
    var policy = hosted.Services.GetRequiredService<IStudioEntitlements>();
    Check(policy is PreviewEntitlements && policy.BuildWindow == TimeSpan.FromHours(24), "Cloud Preview policy");
    policy.RequireWorkspaceCapacity(4);
    Reject<ArgumentException>(() => policy.RequireWorkspaceCapacity(5));
    policy.RequireBuildCapacity(0, 2);
    Reject<ArgumentException>(() => policy.RequireBuildCapacity(1, 1));
    Reject<ArgumentException>(() => policy.RequireBuildCapacity(0, 3));
    const long limit = 2L * 1024 * 1024 * 1024;
    policy.RequireCatalogCapacity(limit);
    Reject<IOException>(() => policy.RequireCatalogCapacity(limit + 1));
    Console.WriteLine("Passed Studio host composition, route isolation and Preview boundaries.");

    if (string.IsNullOrEmpty(database))
    {
        Console.WriteLine("Skipped PostgreSQL checks. Set RIVETLINE_CHECK_DATABASE to a disposable local rivetline_checks database.");
        return;
    }
    var target = new NpgsqlConnectionStringBuilder(database);
    Check(target.Host == "127.0.0.1" && target.Database == "rivetline_checks", "Expected local rivetline_checks database");
    await hosted.StartAsync();
    try
    {
        using var http = new HttpClient { BaseAddress = new Uri(hosted.Urls.Single()) };
        Check((await http.GetAsync("/cloud")).StatusCode == HttpStatusCode.OK, "Cloud landing page");
        Check((await http.GetAsync("/cloud/workspaces")).StatusCode == HttpStatusCode.Unauthorized, "Workspace list access");
        Check((await http.GetAsync($"/api/w/{Guid.NewGuid()}/settings")).StatusCode == HttpStatusCode.Unauthorized, "Workspace access");
        await CheckCapacityAsync(hosted.Services, policy);
        Console.WriteLine("Passed cloud startup, anonymous access checks and PostgreSQL quota races.");
    }
    finally
    {
        await hosted.StopAsync();
    }
}
finally
{
    root.Delete(recursive: true);
}

WebApplicationBuilder Builder(bool cloud = false, bool worker = false, bool catalog = false, bool production = false)
{
    var builder = WebApplication.CreateBuilder(new WebApplicationOptions
    {
        EnvironmentName = production ? Environments.Production : Environments.Development,
        ApplicationName = typeof(StudioHosting).Assembly.GetName().Name,
        ContentRootPath = root.FullName
    });
    builder.Logging.ClearProviders();
    builder.WebHost.UseUrls("http://127.0.0.1:0");
    var config = builder.Configuration;
    config["Cloud:Enabled"] = cloud.ToString();
    config["RIVETLINE_STUDIO_WORKER"] = worker.ToString();
    config["RIVETLINE_CATALOG_HOST"] = catalog.ToString();
    config["RIVETLINE_FEED_SECRETS"] = root.FullName;
    config["RIVETLINE_SAMPLE"] = root.FullName;
    config["RIVETLINE_WORKSPACE"] = root.FullName;
    config["Cloud:Issuer"] = "https://login.example.test";
    config["Cloud:PublicOrigin"] = "https://studio.example.test";
    config["Cloud:ClientId"] = "test";
    config["Cloud:ClientSecret"] = "test";
    config["Cloud:KeyRing"] = root.FullName;
    config["Cloud:WorkspaceRoot"] = root.FullName;
    config["Cloud:Database"] = production ? "Host=database.example.test;Database=test" : database;
    config["Cloud:StorageEndpoint"] = "https://storage.example.test";
    config["Cloud:KeyVault"] = "https://vault.example.test";
    config["Cloud:KeyVaultKey"] = "https://vault.example.test/keys/session";
    config["Cloud:ServiceBus"] = "bus.example.test";
    return builder;
}

static bool HasRoute(WebApplication app, string path) =>
    ((IEndpointRouteBuilder)app).DataSources.SelectMany(s => s.Endpoints)
        .OfType<RouteEndpoint>().Any(e => e.RoutePattern.RawText == path);

static void Check(bool success, string message)
{
    if (!success) throw new InvalidOperationException(message);
}

static void Reject<T>(Action action) where T : Exception
{
    try { action(); }
    catch (T) { return; }
    throw new InvalidOperationException($"Expected {typeof(T).Name}.");
}

static async Task CheckCapacityAsync(IServiceProvider services, IStudioEntitlements policy)
{
    var accounts = services.GetRequiredService<CloudAccounts>();
    var account = await accounts.AccountAsync(new CloudIdentity("https://login.example.test", Guid.NewGuid().ToString()), default);
    for (var i = 0; i < 4; i++)
        await accounts.CreateAsync(account, new CloudWorkspaceInput($"Workspace {i}"), default);
    Task Create() => accounts.CreateAsync(account, new CloudWorkspaceInput("Last slot"), default);
    var created = await Task.WhenAll(TryAsync(Create), TryAsync(Create));
    var workspaces = await accounts.ListAsync(account, default);
    Check(created.Count(x => x) == 1 && workspaces.Count == 5, "Last workspace slot must be atomic");

    var data = services.GetRequiredService<NpgsqlDataSource>();
    var gate = services.GetRequiredService<CloudWorkspaceLock>();
    var id = workspaces[0].Id;
    var configuration = services.GetRequiredService<IConfiguration>();
    var sample = configuration["RIVETLINE_SAMPLE"]!;
    File.WriteAllText(Path.Combine(sample, "Dockerfile"), "FROM scratch");
    var package = new PackageSelection(Workspace.PackageId, Workspace.PackageVersion);
    using (var archive = ZipFile.Open(Path.Combine(sample, package.FileName), ZipArchiveMode.Create))
    {
        using var writer = new StreamWriter(archive.CreateEntry($"{package.Id}.nuspec").Open());
        writer.Write($"<package><metadata><id>{package.Id}</id><version>{package.Version}</version></metadata></package>");
    }

    var access = services.GetRequiredService<CloudWorkspaceAccess>();
    var catalogs = workspaces.Take(2).ToDictionary(w => w.Id, w => access.Open(w.Id, null));
    var editions = catalogs.ToDictionary(kv => kv.Key, kv => kv.Value.Create(new EditionInput("Test", "linux/amd64", true)));
    using var uploads = new InputUploads();
    var blobs = new BlobServiceClient(new Uri("https://storage.example.test"),
        new BlobClientOptions { Transport = new HttpClientTransport(uploads) });
    var jobs = new CloudBuildJobs(data, blobs, configuration, policy);
    Task Queue(Guid workspace) => gate.RunAsync(workspace,
        () => jobs.StageAsync(workspace, catalogs[workspace], editions[workspace].Id, default), default);

    async Task Update(string sql)
    {
        await using var command = data.CreateCommand(sql);
        command.Parameters.AddWithValue(id);
        await command.ExecuteNonQueryAsync();
    }

    var queued = await Task.WhenAll(TryAsync(() => Queue(id)), TryAsync(() => Queue(id)));
    Check(queued.Count(x => x) == 1, "Only one queued build per workspace");
    await Update("UPDATE rivetline.builds SET state = 'Running' WHERE workspace_id = $1");
    Check(!await TryAsync(() => Queue(id)), "Running build must occupy the slot");
    const string finish = """UPDATE rivetline.builds SET state = 'Failed', document = '{"archived":true}' WHERE workspace_id = $1""";
    for (var i = 0; i < 2; i++)
    {
        await Update(finish);
        await Queue(id);
    }
    await Update(finish);
    Check(!await TryAsync(() => Queue(id)), "Archived failures must still count in the rolling window");
    await Queue(workspaces[1].Id);
    await Update("UPDATE rivetline.builds SET created_at = now() - interval '25 hours' WHERE workspace_id = $1");
    await Queue(id);

    Check(uploads.Count == 5, "Rejected builds must never upload a build input");

    static async Task<bool> TryAsync(Func<Task> action)
    {
        try { await action(); return true; }
        catch (ArgumentException error) when (error.Message.Contains("Preview", StringComparison.Ordinal)) { return false; }
    }
}

// Keep staging and the durable queue real. Only the Blob Storage transport is replaced.
sealed class InputUploads : HttpMessageHandler
{
    private int count;
    internal int Count => count;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        if (request.Method != HttpMethod.Put || !request.RequestUri!.AbsolutePath.EndsWith("/input.zip", StringComparison.Ordinal))
            throw new InvalidOperationException("Unexpected storage operation");
        using var archive = new ZipArchive(await request.Content!.ReadAsStreamAsync(token));
        if (archive.GetEntry("recipe.json") is null)
            throw new InvalidOperationException("Missing recipe in build input");
        Interlocked.Increment(ref count);
        return new HttpResponseMessage(HttpStatusCode.Created);
    }
}
