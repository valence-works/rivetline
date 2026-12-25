using System.IO.Compression;
using System.Net;
using System.Text.Json;
using Azure.Core.Pipeline;
using Azure.Storage.Blobs;
using Microsoft.Extensions.Configuration;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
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
    FeatureDependencyCheck.Run();
    await CloudCatalogCheck.RunAsync(root.FullName);
    await PinnedDependencyCheck.RunAsync((profile, name) =>
    {
        var builder = Builder(worker: true);
        builder.Configuration["RIVETLINE_KEELCHART"] = profile;
        builder.Configuration["RIVETLINE_WORKSPACE"] = Path.Combine(root.FullName, name);
        return StudioHosting.Build(builder);
    }, root.FullName);
    await using (var local = StudioHosting.Build(Builder()))
    {
        Check(local.Services.GetService<IStudioEntitlements>() is null, "Local applied a plan");
        CheckWorkerFeatures(local, false, false, false);
        Check(HasRoute(local, "/api/{**path}") && !HasRoute(local, "/cloud"), "Local proxy routes");
    }

    await using (var worker = StudioHosting.Build(Builder(worker: true)))
    {
        Check(worker.Services.GetService<IStudioEntitlements>() is null, "Worker applied a plan");
        CheckWorkerFeatures(worker, false, true, true);
        await CheckMountedFoldersAsync(worker);
        Check(HasRoute(worker, "/api/settings") && HasRoute(worker, "/api/capabilities/preview")
            && HasRoute(worker, "/api/application-bundles/review")
            && !HasRoute(worker, "/cloud"), "Worker routes");
    }

    var replayRoot = root.CreateSubdirectory("replay-input").FullName;
    Directory.CreateDirectory(Path.Combine(replayRoot, "archives", "api", "packages"));
    Directory.CreateDirectory(Path.Combine(replayRoot, "api", "empty"));
    File.WriteAllText(Path.Combine(replayRoot, "recipe.json"), """
        {"schemaVersion":1,"targets":[{"name":"api","platform":"linux/arm64","baseImage":"test",
            "context":"api","packageFeed":"archives/api/packages"}]}
        """);
    var replayLock = Path.Combine(root.FullName, "distribution.lock.json");
    File.WriteAllText(replayLock, "{}");
    foreach (var level in new[] { CompressionLevel.NoCompression, CompressionLevel.Fastest })
    {
        var path = Path.Combine(root.FullName, level + ".zip");
        ReplayBundle.Create(path, replayRoot, replayLock, level);
        var extracted = Path.Combine(root.FullName, "extracted-" + level);
        ZipFile.ExtractToDirectory(path, extracted);
        Check(File.Exists(Path.Combine(extracted, "archives", "api", "packages", ".gitkeep")) &&
            !Directory.EnumerateFileSystemEntries(Path.Combine(extracted, "api", "empty")).Any() &&
            File.Exists(Path.Combine(extracted, "distribution.lock.json")), "Replay preserves an empty offline feed");
    }
    await CheckApplicationTargetsAsync();
    Console.WriteLine("Passed opt-in host mappings and legacy application profile serialization.");

    await CheckManualImagesAsync();
    Console.WriteLine("Passed manual image editing, draft build guards, backup, Trash and hosted platform policy.");
    await CheckHostDefinitionsAsync();
    Console.WriteLine("Passed host library, backup, dependency boundaries, stale edits and Trash.");
    await CheckApplicationBundlesAsync();
    Console.WriteLine("Passed application bundle validation, isolation and interrupted review cleanup.");

    var publisher = await CloudApplicationCheck.RunAsync(Builder(cloud: true));
    await HostedFoundationCheck.RunAsync(Builder(cloud: true));
    await CloudPublicationCheck.RunAsync();
    await BatchLauncherCheck.RunAsync();
    Console.WriteLine("Passed Azure Batch host task and job cleanup checks.");

    await CheckTemplatesAsync();
    Console.WriteLine("Passed recipe template defaults, policy, persistence, backup and stale edits.");

    foreach (var git in new[] { false, true })
    foreach (var registry in new[] { false, true })
    foreach (var validation in new[] { false, true })
    foreach (var bundles in new[] { false, true })
    {
        var builder = Builder(worker: true);
        builder.Configuration["RIVETLINE_APPLICATION_BUNDLES"] = bundles.ToString();
        builder.Configuration["RIVETLINE_GIT_SYNC"] = git.ToString();
        builder.Configuration["RIVETLINE_REGISTRY_PUBLISHING"] = registry.ToString();
        builder.Configuration["RIVETLINE_RUNTIME_VALIDATION"] = validation.ToString();
        await using var app = StudioHosting.Build(builder);
        CheckWorkerFeatures(app, git, registry, validation);
        var workspace = app.Services.GetRequiredService<Workspace>();
        var settings = JsonSerializer.SerializeToElement(workspace.Settings);
        Check(settings.GetProperty("applicationBundles").GetBoolean() == bundles &&
              HasRoute(app, "/api/host-definitions") == bundles &&
              HasRoute(app, "/api/host-definitions/{id:guid}") == bundles &&
              HasRoute(app, "/api/application-bundles") == bundles &&
              HasRoute(app, "/api/application-bundles/authoring") == bundles &&
              HasRoute(app, "/api/application-bundles/hosts") == bundles &&
              HasRoute(app, "/api/application-bundles/discover") == bundles &&
              HasRoute(app, "/api/application-bundles/catalog") == bundles &&
              HasRoute(app, "/api/application-bundles/updates") == bundles &&
              HasRoute(app, "/api/application-bundles/compare") == bundles &&
              HasRoute(app, "/api/application-bundles/create") == bundles &&
              HasRoute(app, "/api/application-bundles/review-export/{id:guid}") == bundles &&
              HasRoute(app, "/api/application-bundles/prepare") == bundles &&
              HasRoute(app, "/api/application-bundles/download/{id:guid}") == bundles &&
              HasRoute(app, "/api/application-bundles/review") == bundles &&
              HasRoute(app, "/api/application-bundles/install") == bundles &&
              HasRoute(app, "/api/application-bundles/discard") == bundles, "Application bundle composition");
        Check(settings.GetProperty("gitRecipes").GetBoolean() == git &&
              settings.GetProperty("registryPublishing").GetBoolean() == registry &&
              settings.GetProperty("runtimeValidation").GetBoolean() == validation, "Worker settings disagree with routes");
        Check(HasRoute(app, "/api/editions/{id:guid}/builds"), "Assembly requires no optional features");
        _ = app.Services.GetRequiredService<BuildQueue>();
        if (git && !registry && !validation && !bundles)
            GitRecipeCheck.Run(workspace, root.FullName);
        if (!git && !registry && !validation && !bundles)
            await CheckDisabledRestartAsync(app, workspace);
    }
    Console.WriteLine("Passed all sixteen worker feature combinations and recovery with features disabled.");

    Reject<InvalidOperationException>(() => StudioHosting.Build(Builder(worker: true, cloud: true)));
    Reject<InvalidOperationException>(() => StudioHosting.Build(Builder(catalog: true, cloud: true)));
    Reject<InvalidOperationException>(() => StudioHosting.Build(Builder(catalog: true, worker: true)));

    // Compose the actual Azure registrations without starting dispatchers or accessing external services.
    await using (var production = StudioHosting.Build(Builder(cloud: true, production: true)))
    {
        CheckWorkerFeatures(production, false, false, false);
        CheckNoFolderBrowser(production);
        Check(production.Services.GetRequiredService<IStudioEntitlements>() is PreviewEntitlements, "Production policy");
        _ = production.Services.GetRequiredService<CloudBuildJobs>();
        _ = production.Services.GetRequiredService<CloudWorkspaceFiles>();
        var transient = ((IEndpointRouteBuilder)production).DataSources.SelectMany(s => s.Endpoints)
            .OfType<RouteEndpoint>().Where(e => e.Metadata.GetMetadata<TransientCatalog>() is not null)
            .Select(e => e.RoutePattern.RawText).ToArray();
        foreach (var route in new[] { "builds/{id:guid}/archive", "builds/trash", "editions/{id:guid}/builds" })
            Check(transient.Contains("/api/w/{workspaceId:guid}/" + route), "Build must not rewrite the catalog");
        Check(HasRoute(production, "/api/w/{workspaceId:guid}/builds/{id:guid}/downloads/{kind}")
            && !HasRoute(production, "/api/builds"), "Production build routes");
    }

    var incomplete = Builder(cloud: true, production: true);
    var cloudOnly = new CloudFeature(incomplete);
    cloudOnly.ConfigureServices(incomplete.Services);
    await using (var missingPolicy = incomplete.Build())
        Reject<InvalidOperationException>(() => cloudOnly.Configure(missingPolicy));

    for (var mask = 0; mask < 8; mask++)
    {
        var featureBuilder = Builder(cloud: true, production: true);
        featureBuilder.Configuration["Cloud:RegistryBases"] = ((mask & 4) != 0).ToString();
        featureBuilder.Configuration["Cloud:GitSync"] = ((mask & 1) != 0).ToString();
        featureBuilder.Configuration["Cloud:RegistryPublishing"] = ((mask & 2) != 0).ToString();
        await using var cloud = StudioHosting.Build(featureBuilder);
        Check(HasRoute(cloud, "/api/w/{workspaceId:guid}/git-repositories") == ((mask & 1) != 0) &&
            HasRoute(cloud, "/api/w/{workspaceId:guid}/builds/{id:guid}/push") == ((mask & 2) != 0) &&
            HasRoute(cloud, "/api/w/{workspaceId:guid}/bases/registry") == ((mask & 4) != 0) &&
            HasRoute(cloud, "/api/w/{workspaceId:guid}/registries") == ((mask & 6) != 0) &&
            !HasRoute(cloud, "/api/registries"), "Hosted connection flags");
    }
    await CloudFeedCheck.RunAsync();
    var connected = Builder(cloud: true);
    connected.Configuration["Cloud:GitSync"] = connected.Configuration["Cloud:RegistryPublishing"] = "true";
    connected.Configuration["Cloud:RegistryBases"] = "true";
    var connections = new CloudConnectionCheck();
    connected.Services.AddSingleton<IStartupFilter>(connections);
    await using var hosted = StudioHosting.Build(connected);
    Check(HasRoute(hosted, "/cloud") && HasRoute(hosted, "/api/w/{workspaceId:guid}/settings")
        && !HasRoute(hosted, "/api/application-bundles/prepare") && !HasRoute(hosted, "/api/w/{workspaceId:guid}/application-bundles/authoring")
        && !HasRoute(hosted, "/api/application-bundles/review") && !HasRoute(hosted, "/api/w/{workspaceId:guid}/application-bundles/install")
        && !HasRoute(hosted, "/api/settings") && !HasRoute(hosted, "/api/w/{workspaceId:guid}/capabilities/preview"),
        "Cloud must expose only workspace-scoped shared operations");
    var access = hosted.Services.GetRequiredService<CloudWorkspaceAccess>();
    var workspaceId = Guid.NewGuid();
    Check(!access.Open(workspaceId, null).CanManageTemplates && access.Open(workspaceId, null, owner: true).CanManageTemplates,
        "Only cloud workspace owners can manage templates");
    Check(HasRoute(hosted, "/api/w/{workspaceId:guid}/recipe-templates/manage") && !HasRoute(hosted, "/api/recipe-templates/manage"),
        "Cloud templates must be scoped to a workspace");
    CheckNoFolderBrowser(hosted);
    var tenant = access.Open(workspaceId, null);
    Reject<FeedConnectionException>(() => tenant.BrowseFolders(".", 0, default));
    try
    {
        await tenant.CreateSourceAsync(new SourceInput("Folder", FeedKind.Folder, "."), default);
        throw new InvalidOperationException("Hosted workspaces must reject direct folder connections");
    }
    catch (FeedConnectionException failure) when (failure.Message.Contains("self-hosted", StringComparison.Ordinal)) { }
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
    await CloudCatalogCheck.VerifyHostAsync(Builder(cloud: true), publisher);
    await hosted.StartAsync();
    try
    {
        using var http = new HttpClient { BaseAddress = new Uri(hosted.Urls.Single()) };
        Check((await http.GetAsync("/cloud")).StatusCode == HttpStatusCode.OK, "Cloud landing page");
        Check((await http.GetAsync("/cloud/workspaces")).StatusCode == HttpStatusCode.Unauthorized, "Workspace list access");
        Check((await http.GetAsync($"/api/w/{Guid.NewGuid()}/settings")).StatusCode == HttpStatusCode.Unauthorized, "Workspace access");
        await CheckCapacityAsync(hosted.Services, policy);
        await connections.RunAsync(http, hosted.Services);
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
    config["RIVETLINE_KEELCHART"] = Path.Combine(root.FullName, "no-profile");
    // Confirm worker-only settings cannot activate features on another host.
    config["RIVETLINE_APPLICATION_BUNDLES"] = worker ? null : "true";
    config["RIVETLINE_GIT_SYNC"] = worker ? null : "true";
    config["RIVETLINE_REGISTRY_PUBLISHING"] = worker ? null : "true";
    config["RIVETLINE_RUNTIME_VALIDATION"] = worker ? null : "true";
    config["RIVETLINE_CATALOG_HOST"] = catalog.ToString();
    config["RIVETLINE_FEED_SECRETS"] = root.FullName;
    config["RIVETLINE_SAMPLE"] = root.FullName;
    config["RIVETLINE_KEELCHART"] = Path.Combine(root.FullName, "no-profile");
    config["RIVETLINE_RECIPE_TEMPLATES"] = null;
    config["RIVETLINE_WORKSPACE"] = root.FullName;
    config["RIVETLINE_LOCAL_FEED_ROOT"] = Path.Combine(root.FullName, "mount");
    config["RIVETLINE_FEED_MOUNT_LABEL"] = "/host/packages";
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
    config["Cloud:BatchEndpoint"] = "https://batch.example.test";
    config["Cloud:BatchVmSize"] = "test";
    return builder;
}

async Task CheckApplicationTargetsAsync()
{
    var dir = root.CreateSubdirectory("targets").FullName;
    var file = Path.Combine(dir, "application.json");
    var profile = new ApplicationProfile("sample", "Sample", "Sample app", "api",
        new() { ["api"] = "Backend", ["portal"] = "Portal" }, "core", "extra", "Extra", "Extra", "",
        new(), "module.json", "app.api", "assets", "local", null);
    ApplicationProfile Load(Dictionary<string, AdditionalTarget>? targets)
    {
        File.WriteAllText(file, JsonSerializer.Serialize(profile with { AdditionalTargets = targets }, JsonSerializerOptions.Web));
        return ApplicationProfile.Load(dir)!;
    }
    Check(Load(null).AdditionalTargets is null && !File.ReadAllText(file).Contains("additionalTargets"),
        "Legacy profiles must retain their serialized shape");
    var options = new AdditionalTarget("app.ui", "Default", "portal-packages", "desired.json");
    Check(Load(new() { ["portal"] = options }).AdditionalTargets!["portal"] == options, "Portal conventions");
    Reject<InvalidDataException>(() => Load(new() { ["api"] = options }));
    Reject<InvalidDataException>(() => Load(new() { ["other"] = options }));
    Reject<InvalidDataException>(() => Load(new() { ["portal"] = options with { DesiredFile = "../desired.json" } }));
    Reject<InvalidDataException>(() => Load(new() { ["portal"] = options with { Shell = "" } }));
    Reject<InvalidDataException>(() => Load(new() { ["portal"] = options with { RuntimeKind = "" } }));

    // A pre-graph Designer installation cannot safely map an optional package, even by feature name alone.
    profile = profile with { PrimaryTarget = options with { RuntimeKind = profile.RuntimeKind } };
    Load(new() { ["portal"] = options });
    File.WriteAllText(Path.Combine(dir, "inventory.json"), """
        {"hosts":[{"id":"sample/portal","available":[{"id":"Orders.web"}],
            "features":[{"id":"OrdersWeb","packageId":"Orders.web"}]}]}
        """);
    var builder = Builder(worker: true);
    builder.Configuration["RIVETLINE_KEELCHART"] = dir;
    builder.Configuration["RIVETLINE_WORKSPACE"] = Path.Combine(root.FullName, "legacy-designer");
    await using var worker = StudioHosting.Build(builder);
    var workspace = worker.Services.GetRequiredService<Workspace>();
    foreach (var save in new[] { false, true })
    {
        var binding = new HostBinding("sample/portal", ["OrdersWeb"], save ? ["Orders.web"] : [], [], []);
        var item = new LocalContribution("orders", "1.0.0", "Orders", null, [], binding);
        try
        {
            await workspace.ContributionAsync(item, save, default);
            throw new Exception("Accepted a new mapping without reviewed dependencies.");
        }
        catch (ArgumentException e) when (e.Message.Contains("predates saved package dependencies")) { }
    }
}

async Task CheckManualImagesAsync()
{
    WebApplication Local(string name)
    {
        var builder = Builder(worker: true);
        builder.Configuration["RIVETLINE_WORKSPACE"] = Path.Combine(root.FullName, name);
        return StudioHosting.Build(builder);
    }

    await using var worker = Local("manual-images");
    var workspace = worker.Services.GetRequiredService<Workspace>();
    var input = new EditionInput("My service", "linux/amd64", true);
    var single = workspace.Create(input);
    Check(workspace.GetBase(Guid.Empty).Reference == Workspace.BaseImage, "New workspace uses the current host");
    await using var oldWorker = Local("previous-stock");
    var previous = oldWorker.Services.GetRequiredService<Workspace>();
    var oldRecipe = previous.Create(input);
    File.Delete(Path.Combine(root.FullName, "previous-stock", "stock-image.json"));
    Check(previous.GetBase(Guid.Empty).Reference == Workspace.PreviousBaseImage, "Keep historical stock digest");
    await using var previousBackup = previous.ExportWorkspace(default);
    await using var importedWorker = Local("previous-restored");
    var imported = importedWorker.Services.GetRequiredService<Workspace>();
    await imported.ImportWorkspaceAsync(previousBackup, default);
    Check(imported.GetBase(Guid.Empty).Reference == Workspace.PreviousBaseImage, "Backup preserves stock digest");
    previousBackup.Position = 0;
    try
    {
        await workspace.ImportWorkspaceAsync(previousBackup, default);
        throw new InvalidOperationException("Import changed an existing stock pin");
    }
    catch (ArgumentException) { }
    await using var legacy = workspace.ExportWorkspace(default);
    var otherBase = workspace.RegisterBase(new("Second host", Workspace.BaseImage, ["linux/arm64"]));
    var feedId = Guid.NewGuid();
    var startup = new StartupInput(true, [new(feedId, null, "Deploy", "https://example.test/nuget/index.json")],
        [new(feedId, "Deploy.Package", "1.0.0")]);
    try
    {
        imported.Create(input with { Name = "New startup", Startup = startup });
        throw new InvalidOperationException("Accepted startup additions on the previous host");
    }
    catch (ArgumentException error) when (error.Message.Contains("0.0.36", StringComparison.Ordinal)) { }
    var queued = await previous.QueueBuildAsync(oldRecipe.Id, null, default);
    var upgraded = previous.RegisterBase(new("Current host", Workspace.BaseImage, [input.Platform]));
    previous.Save(oldRecipe.Id, input with { BaseId = upgraded.Id });
    Check(previous.GetBase(queued.Edition.BaseId).Reference == Workspace.PreviousBaseImage,
        "Editing the last stock recipe must not retarget a queued build");
    await using var emptyStock = previous.ExportWorkspace(default);
    await using var emptyWorker = Local("stock-after-edit");
    var afterEdit = emptyWorker.Services.GetRequiredService<Workspace>();
    await afterEdit.ImportWorkspaceAsync(emptyStock, default);
    Check(afterEdit.GetBase(Guid.Empty).Reference == Workspace.PreviousBaseImage, "Retain the pin without stock recipes");

    await using var oldStartupWorker = Local("old-startup");
    var oldStartup = oldStartupWorker.Services.GetRequiredService<Workspace>();
    var oldStartupRecipe = oldStartup.Create(input with { Startup = startup });
    File.Delete(Path.Combine(root.FullName, "old-startup", "stock-image.json"));
    try
    {
        await oldStartup.QueueBuildAsync(oldStartupRecipe.Id, null, default);
        throw new InvalidOperationException("Queued an incompatible startup host");
    }
    catch (ArgumentException error) when (error.Message.Contains("0.0.36", StringComparison.Ordinal)) { }
    Check(oldStartup.Builds().Count == 0, "Incompatible startup rejected before queueing");
    var replacement = oldStartup.RegisterBase(new("Current host", Workspace.BaseImage, [input.Platform]));
    var edited = oldStartup.Save(oldStartupRecipe.Id, input with { BaseId = replacement.Id });
    Check(edited.Startup?.Packages.Single().Id == "Deploy.Package" &&
        oldStartup.GetBase(Guid.Empty).Reference == Workspace.PreviousBaseImage, "Keep startup settings and old pin on upgrade");
    await oldStartup.QueueBuildAsync(edited.Id, null, default);

    var second = new ManualImageInput("portal", "linux/arm64", false, otherBase.Id, Guid.Empty, null, "{}", null, startup);
    var pair = input with { ImageName = "api", AdditionalImages = [second] };
    var saved = workspace.Save(single.Id, pair);
    Check(saved.Id == single.Id && saved.HelloEnabled && saved.Startup is null &&
        saved.AdditionalImages?.Single().Startup?.Feeds.Single().Id == feedId, "Keep independent startup settings");
    Reject<ArgumentException>(() => workspace.Save(single.Id, input));
    foreach (var invalid in new[] { "api", "../bad", "A", "", new string('a', 64) })
        Reject<ArgumentException>(() => workspace.Save(single.Id, pair with { AdditionalImages = [second with { Name = invalid }] }));
    Reject<ArgumentException>(() => workspace.Save(single.Id, pair with { AdditionalImages = [second with { Platform = "linux/amd64" }] }));
    Reject<ArgumentException>(() => workspace.Save(single.Id, pair with { AdditionalImages = [second with { ShellsJson = "[]" }] }));
    Check(workspace.GetEdition(single.Id).AdditionalImages?.Single().Name == "portal", "Rejected edits are atomic");

    var copy = workspace.Duplicate(saved.Id, "Another service");
    Check(copy.ImageName == "api" && copy.AdditionalImages?.Single().Startup?.Feeds.Single().Id == feedId,
        "A variant preserves the complete set of named images");
    await using var backup = workspace.ExportWorkspace(default);
    await using var target = Local("manual-restore");
    var restored = target.Services.GetRequiredService<Workspace>();
    Check((await restored.ImportWorkspaceAsync(backup, default)).Recipes == 2, "Restore multi-image recipes");
    backup.Position = 0;
    Check((await restored.ImportWorkspaceAsync(backup, default)).Recipes == 0, "Multi-image restore is idempotent");
    var image = restored.GetEdition(saved.Id).AdditionalImages!.Single();
    Check(image.BaseId == otherBase.Id && image.Startup?.Packages.Single().Id == "Deploy.Package", "Restore second image settings");
    restored.ArchiveBase(otherBase.Id, true);
    var plan = restored.PreviewTrashDeletion(new(false, [new(TrashItemKind.BaseImage, otherBase.Id)]));
    Check(plan.Entries.Single().BlockedBy?.Contains(saved.Name) == true, "Protect bases used only by secondary images");

    var remaining = workspace.Save(saved.Id, new(saved.Name, second.Platform, false, second.BaseId, second.SourceId,
        ShellsJson: second.ShellsJson, ImageName: "web", AdditionalImages: [], PreviousImageName: second.Name));
    Check(remaining.ImageName == "web" && remaining.Startup?.Feeds.Single().Id == feedId && remaining.AdditionalImages is null,
        "Removing the first image keeps the renamed second image's settings");
    await using var oldTarget = Local("manual-v1");
    var oldWorkspace = oldTarget.Services.GetRequiredService<Workspace>();
    Check((await oldWorkspace.ImportWorkspaceAsync(legacy, default)).Recipes == 1 &&
        oldWorkspace.Editions().Single().ImageName is null, "Restore unnamed single-image backups");

    await using var cloud = StudioHosting.Build(Builder(cloud: true));
    var hosted = cloud.Services.GetRequiredService<CloudWorkspaceAccess>().Open(Guid.NewGuid(), null);
    var mixed = hosted.Create(pair with { AdditionalImages = [second with { BaseId = Guid.Empty, Startup = null }] });
    Reject<ArgumentException>(() => hosted.HostedBuildEdition(mixed.Id));
    hosted.Save(mixed.Id, pair with { AdditionalImages = [second with { BaseId = Guid.Empty, Platform = "linux/amd64", Startup = null }] });
    Check(hosted.HostedBuildEdition(mixed.Id).AdditionalImages?.Count == 1, "Validate cloud policy for all manual images");

    // A draft is a per-image request for resolution, even when only a secondary image is pending.
    var pending = pair with { Name = "Incomplete", AdditionalImages = [second with { PendingTargetFramework = "net9.0" }] };
    var draft = workspace.Create(pending);
    Check(draft.IsDraft && draft.PendingTargetFramework is null, "A pending secondary image blocks the entire recipe");
    try
    {
        await workspace.QueueBuildAsync(draft.Id, null, default);
        throw new InvalidOperationException("Queued an unresolved recipe");
    }
    catch (ArgumentException e) when (e.Message.Contains("portal") && e.Message.Contains("draft")) { }
    Check(workspace.Builds(draft.Id).Count == 0, "Draft rejection happens before build allocation");
    Reject<ArgumentException>(() => workspace.Save(draft.Id, pair with { Name = draft.Name }));
    Reject<ArgumentException>(() => workspace.Create(input with { Name = "Broken", PendingTargetFramework = "invalid" }));
    Reject<ArgumentException>(() => workspace.Create(input with { Name = "Contradictory", PendingTargetFramework = "net10.0",
        DependencyReviewId = Guid.NewGuid() }));
    var duplicate = workspace.Duplicate(draft.Id, "Still incomplete");
    Check(duplicate.IsDraft && duplicate.AdditionalImages?.Single().PendingTargetFramework == "net9.0",
        "Variants preserve outstanding dependency reviews");
    var singleDraft = workspace.Create(input with { Name = "Single draft", PendingTargetFramework = "net8.0" });
    Check(workspace.Duplicate(singleDraft.Id, "Copy draft").PendingTargetFramework == "net8.0", "Primary draft survives duplication");
    await using var draftBackup = workspace.ExportWorkspace(default);
    await using var draftDestination = Local("manual-draft-restore");
    var destination = draftDestination.Services.GetRequiredService<Workspace>();
    await destination.ImportWorkspaceAsync(draftBackup, default);
    Check(destination.GetEdition(draft.Id).IsDraft && destination.GetEdition(singleDraft.Id).PendingTargetFramework == "net8.0" &&
        destination.GetEdition(draft.Id).AdditionalImages!.Single().Startup!.Feeds.Single().Id == feedId,
        "Backups preserve draft state, target frameworks and startup configuration");
    var archives = workspace.Save(singleDraft.Id, input with { Name = singleDraft.Name, SelectedArchivesOnly = true });
    Check(!archives.IsDraft, "Only an explicit choice switches a draft to selected archives");
    var cloudDraft = hosted.Create(pending with { AdditionalImages = [second with { BaseId = Guid.Empty,
        Platform = "linux/amd64", Startup = null, PendingTargetFramework = "net10.0" }] });
    Reject<ArgumentException>(() => hosted.HostedBuildEdition(cloudDraft.Id));
}

async Task CheckHostDefinitionsAsync()
{
    WebApplication Local(string name)
    {
        var builder = Builder(worker: true);
        builder.Configuration["RIVETLINE_WORKSPACE"] = Path.Combine(root.FullName, name);
        builder.Configuration["RIVETLINE_APPLICATION_BUNDLES"] = "true";
        return StudioHosting.Build(builder);
    }
    await using var worker = Local("library");
    var workspace = worker.Services.GetRequiredService<Workspace>();
    var feed = await workspace.CreateSourceAsync(new("Services"), default);
    var host = new DesignedHost("api", "API", Workspace.BaseImage,
        new("demo.api", "default", "baked", "profile-desired.json"), "app/profile", "app/profile",
        ["Audit"], feed.Id, [new("Orders", "1.0.0")], PackageFeatures: [new("Orders", ["Submit"])],
        BaseDependencies: [new("Platform", "2.0.0")]);
    var input = new SaveHost("Orders API", "linux/arm64", host, "package.json", new("api", 8080, "/ready"));
    void Invalid(DesignedHost invalid) => Reject<ArgumentException>(() => workspace.SaveDefinition(null, input with { Host = invalid }));
    Invalid(host with { Image = "registry.example.com/image:latest" });
    Invalid(host with { ShellDirectory = "../other" });
    Invalid(host with { ReviewId = Guid.NewGuid() });
    Invalid(host with { SourceId = Guid.NewGuid() });
    Invalid(host with { PackageFeatures = [new("Other", ["Missing"])] });
    Invalid(host with { PackageFeatures = [new("Orders", ["audit"])] });
    Invalid(host with { BaseDependencies = host.Packages });
    var first = workspace.SaveDefinition(null, input);
    Reject<ArgumentException>(() => workspace.SaveDefinition(null, input with { Name = "orders api" }));
    var edit = input with { Revision = first.Revision, Name = "New API" };
    var saved = workspace.SaveDefinition(first.Id, edit);
    Reject<ArgumentException>(() => workspace.SaveDefinition(first.Id, edit));
    Check(saved.Id == first.Id && saved.Revision != first.Revision, "Host edits must preserve identity and change revision");
    var item = new TrashItem(TrashItemKind.HostDefinition, saved.Id);
    workspace.ArchiveDefinition(saved.Id, true);
    await using var snapshot = workspace.ExportWorkspace(default);
    await using var target = Local("library-restore");
    var copy = target.Services.GetRequiredService<Workspace>();
    Check((await copy.ImportWorkspaceAsync(snapshot, default)).HostDefinitions == 1, "Restore archived definitions");
    snapshot.Position = 0;
    Check((await copy.ImportWorkspaceAsync(snapshot, default)).HostDefinitions == 0, "Restoring twice must be idempotent");
    var restored = copy.SavedHosts().Single();
    Check(restored.Archived && restored.Host.SourceId == copy.PackageSources().Single().Id &&
        restored.Host.PackageFeatures!.Single().Features.Single() == "Submit" && restored.Probe == input.Probe, "Host settings survive backup");
    await copy.RestoreTrashAsync(new([item]), default);
    Check(!copy.SavedHosts().Single().Archived, "Bulk restore");
    var source = new TrashItem(TrashItemKind.PackageSource, feed.Id);
    copy.ArchiveSource(feed.Id, true);
    Check(copy.PreviewTrashDeletion(new(false, [source])).Entries.Single().BlockedBy?.Contains(saved.Name) == true,
        "Deleting a source would orphan a host");
    copy.ArchiveDefinition(saved.Id, true);
    var preview = copy.PreviewTrashDeletion(new(false, [item, source]));
    Check(copy.DeleteTrash(new(false, [item, source], preview.Fingerprint)).Deleted.Length == 2 &&
        copy.SavedHosts().Length == 0, "Purge the host and source together");

    ReviewedPackage Pin(string id, bool direct, params string[] dependencies) =>
        new(id, "2.0.0", "hash", feed.Id, feed.Name, direct, dependencies.ToDictionary(d => d, _ => "2.0.0"));
    var review = new DependencyReview(Guid.NewGuid(), new(Guid.Empty, "linux/arm64", feed.Id, host.Packages),
        [Pin("Orders", true, "Platform", "Shared"), Pin("Platform", false, "Shared", "Hidden"),
         Pin("Shared", false), Pin("Hidden", false)], default);
    Check(Workspace.BakedPackages(host, review).SetEquals(["Orders", "Shared"]), "Preserve a transitively shared package");
    Reject<ArgumentException>(() => Workspace.BakedPackages(host with { BaseDependencies = [new("Platform", "1.0.0")] }, review));
}

async Task CheckApplicationBundlesAsync()
{
    var builder = Builder(worker: true);
    var folder = Path.Combine(root.FullName, "application-test");
    var planner = Path.Combine(root.FullName, "test-planner");
    builder.Configuration["RIVETLINE_WORKSPACE"] = folder;
    builder.Configuration["RIVETLINE_KEELCHART"] = planner;
    var contracts = Path.Combine(root.FullName, "trusted-hosts");
    builder.Configuration["RIVETLINE_HOST_CONTRACTS"] = contracts;
    await using var worker = StudioHosting.Build(builder);
    var workspace = worker.Services.GetRequiredService<Workspace>();
    Check(JsonSerializer.SerializeToElement(workspace.BundleStatus()).GetProperty("plannerRevision").ValueKind == JsonValueKind.Null,
        "An empty worker should explain the missing planner");
    // All rejected inputs must fail before invoking the planner.
    Directory.CreateDirectory(Path.Combine(planner, "cli"));
    File.WriteAllText(Path.Combine(planner, "cli", "keelchart.dll"), "");
    File.WriteAllText(Path.Combine(planner, "revision"), "trusted");
    var definition = Path.Combine(contracts, "reports");
    var host = Directory.CreateDirectory(Path.Combine(definition, "api"));
    var image = "registry.example.com/test/reports@sha256:" + new string('a', 64);
    var contract = new HostContract("Reports", new("https://example.com/reports", new string('a', 40)), ["linux/amd64"],
        new() { ["primary"] = "https://example.com/index.json" }, [new("api", "API", image, "app/packages", [], [])],
        "api", "features.json", "reports", "app/assets", null, new());
    File.WriteAllText(Path.Combine(definition, "contract.json"), JsonSerializer.Serialize(contract, JsonSerializerOptions.Web));
    var dockerfile = Path.Combine(host.FullName, "Dockerfile");
    File.WriteAllText(dockerfile, "FROM rivetline-base");
    Reject<ArgumentException>(() => workspace.MatchHosts("registry.example.com/test/reports:latest"));
    Reject<ArgumentException>(() => workspace.MatchHosts(image.Replace("reports", "other")));
    var match = JsonSerializer.SerializeToElement(workspace.MatchHosts(image), JsonSerializerOptions.Web);
    Check(match.GetProperty("product").GetString() == "Reports" && workspace.PackageSources().Count == 0,
        "An exact digest lookup must be generic and side-effect free");
    var selection = new HostSelection(image, "linux/amd64", new() { ["primary"] = Guid.Empty },
        new() { ["api"] = "API" }, match.GetProperty("revision").GetString()!);
    Reject<ArgumentException>(() => workspace.DiscoverHostsAsync(selection with { Platform = "linux/arm64" }, default).GetAwaiter().GetResult());
    Reject<ArgumentException>(() => workspace.DiscoverHostsAsync(selection with { Sources = new() }, default).GetAwaiter().GetResult());
    File.AppendAllText(dockerfile, "\nENV UPDATE=true");
    Reject<ArgumentException>(() => workspace.DiscoverHostsAsync(selection, default).GetAwaiter().GetResult());
    Reject<ArgumentException>(() => workspace.ReviewExportAsync(Guid.NewGuid(), default).GetAwaiter().GetResult());
    Check(workspace.PackageSources().Count == 0, "Invalid or stale selection registered a source");
    var conventions = new AdditionalTarget("reports.api", "default", "baked", "profile-desired.json");
    var apiHost = new DesignedHost("api", "API", image, conventions, "app/profile", "app/profile",
        ["Reports"], Guid.Empty, []);
    var webHost = apiHost with { Id = "web", Label = "Web", Provided = ["ReportsUi"],
        Options = conventions with { RuntimeKind = "reports.web", Shell = "Default", DesiredFile = "desired.json" } };
    var custom = new CustomApplication(contract.Source, "module.json", "api", [apiHost, webHost]);
    var blank = new HostSelection("", "linux/amd64", [], [], "", custom);
    void RejectDesign(CustomApplication input) => Reject<ArgumentException>(() =>
        workspace.DiscoverHostsAsync(blank with { Custom = input }, default).GetAwaiter().GetResult());
    RejectDesign(custom with { Hosts = [apiHost, apiHost] });
    RejectDesign(custom with { Primary = "missing" });
    RejectDesign(custom with { Hosts = [apiHost with { Image = "registry.example.com/api:latest" }] });
    RejectDesign(custom with { Hosts = [apiHost with { ProfileDirectory = "../other" }] });
    RejectDesign(custom with { Hosts = [apiHost with { ShellDirectory = "app\nRUN echo" }] });
    RejectDesign(custom with { Hosts = [apiHost with { PackageFolder = "../packages" }] });
    RejectDesign(custom with { Probe = new("web", 90000, "/ready") });
    RejectDesign(custom with { Source = contract.Source! with { Repository = "https://example.com/team?private=1" } });
    RejectDesign(custom with { Manifest = "../manifest.json" });
    RejectDesign(custom with { Hosts = [apiHost with { Provided = ["Orders", "orders"] }] });
    var discovered = JsonSerializer.SerializeToElement(await workspace.DiscoverHostsAsync(blank, default), JsonSerializerOptions.Web);
    var chosen = discovered.GetProperty("selection").Deserialize<HostSelection>(JsonSerializerOptions.Web)!;
    Check(chosen.Targets.Count == 2 && chosen.Targets["web"] == "Web" && chosen.Revision.Length == 64,
        "An empty worker can discover custom hosts without an operator definition");
    var draft = new ApplicationDesign(chosen, "reports", "Reports", "1.0.0", "Base", "Full", "Reporting", "",
        [new("List", "api", ["Reports"], [], []), new("Show", "web", ["ReportsUi"], [], [])],
        "Base", "Full", false, new() { ["api"] = [], ["web"] = [] });
    void RejectDraft(ApplicationDesign input) => Reject<ArgumentException>(() =>
        workspace.CreateApplicationAsync(input, default).GetAwaiter().GetResult());
    RejectDraft(draft with { Selection = chosen with { Revision = "stale" } });
    RejectDraft(draft with { Selection = chosen with { Custom = custom with { Manifest = "changed.json" } } });
    RejectDraft(draft with { Contributions = [new("Wrong host", "web", ["Reports"], [], [])] });
    RejectDraft(draft with { Enabled = new() { ["api"] = ["Undeclared"], ["web"] = [] } });
    RejectDraft(draft with { OtherPresets = [new("Missing capability", [3])] });
    Check(workspace.PackageSources().Count == 0 && !Directory.Exists(Path.Combine(folder, "application")),
        "A rejected custom design installed data");
    var review = Path.Combine(folder, ".application-review");
    Directory.CreateDirectory(review);
    var exports = Path.Combine(folder, ".application-exports");
    Directory.CreateDirectory(exports);
    await workspace.RecoverAsync();
    Check(!Directory.Exists(exports), "Prepared exports survived a restart");
    Check(workspace.DownloadApplication(Guid.NewGuid()) is IStatusCodeHttpResult { StatusCode: 404 },
        "Unknown downloads must not expose any workspace files");
    foreach (var name in new[] { "workspace.json", "profile/../test", "profile/cli/code", "pairs/test/.env" })
    {
        var request = new DefaultHttpContext().Request;
        request.ContentType = "multipart/form-data; boundary=example";
        request.Body = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(
            $"--example\r\nContent-Disposition: form-data; name=\"{Uri.EscapeDataString(name)}\"\r\n\r\ntest\r\n--example--\r\n"));
        try
        {
            await workspace.PrepareBundleAsync(request, default);
            throw new Exception("Invalid folder passed export");
        }
        catch (ArgumentException ex) when (ex.Message.Contains(name.Contains("..") ? "relative profile path" : "unique application files", StringComparison.Ordinal)) { }
        Check(!Directory.EnumerateFileSystemEntries(exports).Any(), "Invalid folder retained staged files");
    }
    Check(!Directory.Exists(review), "Abandoned application review survived restart");
    foreach (var (path, revision, message) in new[]
    {
        ("profile/application.json", "other", "matching Keelchart"),
        ("profile/application.json", "trusted", "SHA-256"),
        ("profile/../file", "trusted", "relative profile path"),
        ("profile/cli/keelchart.dll", "trusted", "regular application files"),
        ("workspace.json", "trusted", "regular application files")
    })
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, true))
        {
            using (var entry = zip.CreateEntry("bundle.json").Open())
                JsonSerializer.Serialize(entry, new ApplicationBundle("rivetline/application-1", "reports", "1.0.0",
                    "Reports", revision, [new(Preset: "reports")], [], [new(path, new string('0', 64), 420)]), JsonSerializerOptions.Web);
            zip.CreateEntry(path);
        }
        buffer.Position = 0;
        try
        {
            await workspace.ReviewApplicationAsync(buffer, default);
            throw new Exception("Invalid application passed review");
        }
        catch (ArgumentException ex) when (ex.Message.Contains(message, StringComparison.Ordinal)) { }
        Check(!Directory.Exists(review) && !Directory.Exists(Path.Combine(folder, "application")) &&
            workspace.TemplateEditor().Rows is [{ Choice.Key: "sample:hello" }], "Rejected bundle changed the workspace");
    }
    try
    {
        await workspace.FinishApplicationAsync(new(Guid.NewGuid(), "unreviewed"), true, default);
        throw new Exception("Installed an unreviewed application");
    }
    catch (ArgumentException ex) when (ex.Message.Contains("review", StringComparison.Ordinal)) { }
}

async Task CheckTemplatesAsync()
{
    var builder = Builder(worker: true);
    var folder = Path.Combine(root.FullName, "templates");
    builder.Configuration["RIVETLINE_WORKSPACE"] = folder;
    await using var worker = StudioHosting.Build(builder);
    var workspace = worker.Services.GetRequiredService<Workspace>();
    Check(HasRoute(worker, "/api/recipe-templates") && HasRoute(worker, "/api/recipe-templates/manage"), "Template routes");
    var initial = workspace.TemplateEditor();
    Check(initial.Rows is [{ Choice.Key: "sample:hello" }] && initial.AllowManualComposition, "Generic defaults");
    var image = workspace.RegisterBase(new BaseImageInput("Accounting", "example.test/team/app@sha256:" + new string('a', 64), ["linux/amd64"]));
    var key = "base:" + image.Id;
    var editor = workspace.TemplateEditor();
    TemplateUpdate Changes(params TemplateChoice[] items) => new(editor.Revision, new(items, false));
    var sample = initial.Rows.Single().Choice;
    Reject<ArgumentException>(() => workspace.SaveTemplates(Changes(sample with { Hidden = true })));
    Reject<ArgumentException>(() => workspace.SaveTemplates(Changes(sample, new TemplateChoice("preset:unknown"))));
    Reject<ArgumentException>(() => workspace.SaveTemplates(Changes(sample, sample)));
    Reject<ArgumentException>(() => workspace.SaveTemplates(Changes(sample with { Recommended = true }, new(key, Recommended: true))));
    var save = Changes(new TemplateChoice(key, "Team service", Recommended: true), sample with { Hidden = true });
    var saved = workspace.SaveTemplates(save);
    Reject<ArgumentException>(() => workspace.SaveTemplates(save));
    var visible = JsonSerializer.SerializeToElement(workspace.RecipeTemplates(), JsonSerializerOptions.Web);
    Check(visible.GetProperty("items").GetArrayLength() == 1 && visible.GetProperty("items")[0].GetProperty("recommended").GetBoolean()
        && !visible.GetProperty("manual").GetBoolean(), "Wizard visibility and recommendation");
    workspace.ArchiveBase(image.Id, true);
    Check(!workspace.TemplateEditor().Rows.First().Source.Available, "Archived inputs unavailable");
    workspace.ArchiveBase(image.Id, false);
    await using var backup = workspace.ExportWorkspace(default);
    var destination = Builder(worker: true);
    destination.Configuration["RIVETLINE_WORKSPACE"] = Path.Combine(root.FullName, "restored-templates");
    await using var restored = StudioHosting.Build(destination);
    var second = restored.Services.GetRequiredService<Workspace>();
    await second.ImportWorkspaceAsync(backup, default);
    Check(second.TemplateEditor().Rows.Select(r => r.Choice).SequenceEqual(saved.Rows.Select(r => r.Choice)), "Backup preserves template choices");

    var configured = Builder(worker: true);
    configured.Configuration["RIVETLINE_WORKSPACE"] = folder;
    var section = configured.Configuration.GetSection("RecipeTemplates");
    section["IncludeSamples"] = "false";
    section["AllowManualComposition"] = "false";
    section["AllowWorkspaceTemplates"] = "false";
    section["Items:0:BaseImage"] = Workspace.BaseImage;
    section["Items:0:Name"] = "Company default";
    await using var restricted = StudioHosting.Build(configured);
    var limited = restricted.Services.GetRequiredService<Workspace>();
    var locked = limited.TemplateEditor();
    Check(locked.Rows is [{ Choice.Name: "Company default" }] && !locked.CanAdd && !locked.CanEnableManual, "Host policy wins on restart");
    Reject<ArgumentException>(() => limited.SaveTemplates(new(locked.Revision, new([locked.Rows[0].Choice], true))));
    Reject<ArgumentException>(() => limited.SaveTemplates(new(locked.Revision, new([locked.Rows[0].Choice, sample], false))));
    Reject<ArgumentException>(() => limited.SaveTemplates(new(locked.Revision, new([locked.Rows[0].Choice, new(key)], false))));
    limited.SaveTemplates(new(locked.Revision, new([locked.Rows[0].Choice], false)));
    Check(workspace.TemplateEditor().Rows is [{ Choice.Key: "sample:hello" }], "Removed host defaults stay removed");
}

static void CheckWorkerFeatures(WebApplication app, bool git, bool registry, bool validation)
{
    var services = app.Services;
    var hosted = services.GetServices<IHostedService>().ToArray();
    Check(HasRoute(app, "/api/git-repositories") == git &&
          HasRoute(app, "/api/git-repositories/{id:guid}/recipe") == git &&
          HasRoute(app, "/api/git-repositories/builds/{buildId:guid}") == git &&
          (services.GetService<GitRecipes>() is not null) == git, "Git Sync composition");
    Check(HasRoute(app, "/api/registries") == registry &&
          HasRoute(app, "/api/registries/{id:guid}/browse") == registry &&
          HasRoute(app, "/api/editions/{id:guid}/build-and-push") == registry &&
          HasRoute(app, "/api/builds/{id:guid}/push") == registry &&
          (services.GetService<RegistrySecrets>() is not null) == registry &&
          (services.GetService<ImagePublisher>() is not null) == registry &&
          hosted.OfType<ImagePublisher>().Count() == (registry ? 1 : 0), "Registry Publishing composition");
    Check(HasRoute(app, "/api/builds/{id:guid}/validate-runtime") == validation &&
          (services.GetService<RuntimeValidator>() is not null) == validation &&
          hosted.OfType<RuntimeValidator>().Count() == (validation ? 1 : 0), "Runtime Validation composition");
}

static async Task CheckDisabledRestartAsync(WebApplication app, Workspace workspace)
{
    var edition = new Edition(Guid.NewGuid(), "Example", "linux/amd64", true);
    var destination = new RegistryEntry(Guid.NewGuid(), "Test", "registry.example.test", "", false);
    var push = new StudioBuild(Guid.NewGuid(), edition, DateTimeOffset.UtcNow, BuildStatus.Verified,
        Push: new ImagePush(destination, "test", [], PushStatus.Running));
    var check = new StudioBuild(Guid.NewGuid(), edition, DateTimeOffset.UtcNow, BuildStatus.Verified,
        RuntimeValidation: new RuntimeValidation(Guid.NewGuid(), "example", ValidationStatus.Queued, DateTimeOffset.UtcNow));
    workspace.Save(push);
    workspace.Save(check);
    await app.StartAsync();
    try
    {
        Check(workspace.Build(push.Id).Push?.Status == PushStatus.Interrupted &&
              workspace.Build(check.Id).RuntimeValidation?.Status == ValidationStatus.Interrupted,
            "Disabling features must not leave jobs active");
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        foreach (var path in new[] { "/api/registries", "/api/git-repositories" })
            Check((await http.GetAsync(path)).StatusCode == HttpStatusCode.NotFound, path);
        foreach (var path in new[] { $"/api/builds/{push.Id}/push", $"/api/builds/{check.Id}/validate-runtime",
                                     $"/api/editions/{edition.Id}/build-and-push" })
            Check((await http.PostAsync(path, null)).StatusCode == HttpStatusCode.NotFound, path);
    }
    finally
    {
        await app.StopAsync();
    }
}

static void CheckNoFolderBrowser(WebApplication app)
{
    Check(!HasRoute(app, "/api/mounted-folders") && !HasRoute(app, "/api/w/{workspaceId:guid}/mounted-folders"),
        "Cloud must not expose the worker's directory browser");
}

static async Task CheckMountedFoldersAsync(WebApplication worker)
{
    Check(HasRoute(worker, "/api/mounted-folders"), "Worker directory browser");
    var workspace = worker.Services.GetRequiredService<Workspace>();
    var root = worker.Configuration["RIVETLINE_LOCAL_FEED_ROOT"]!;
    var team = Directory.CreateDirectory(Path.Combine(root, "Team A")).FullName;
    var packages = Directory.CreateDirectory(Path.Combine(team, "packages")).FullName;
    var outside = Directory.CreateDirectory(Path.Combine(root, "..", "outside")).FullName;
    File.WriteAllText(Path.Combine(root, "private.txt"), "not a folder");
    if (!OperatingSystem.IsWindows())
    {
        Directory.CreateSymbolicLink(Path.Combine(root, "link"), outside);
        Reject<FeedConnectionException>(() => workspace.BrowseFolders("link", 0, default));
    }
    foreach (var invalid in new[] { "../outside", root, "Team A/../../outside", "missing", @"..\outside" })
        Reject<FeedConnectionException>(() => workspace.BrowseFolders(invalid, 0, default));
    var listing = workspace.BrowseFolders(".", 0, default);
    Check(listing.Children is ["Team A"] && listing.Folder.Location == ".", "Only usable child directories");
    var child = workspace.BrowseFolders("Team A", 0, default);
    Check(child.Children is ["packages"] && child.Folder.HostPath == "/host/packages/Team A"
        && child.Folder.WorkerPath == team, "Worker and host paths");
    for (var i = 0; i < 50; i++) Directory.CreateDirectory(Path.Combine(root, $"child-{i:00}"));
    var first = workspace.BrowseFolders(".", 0, default);
    Check(first.Children.Length == 50 && first.NextOffset == 50 &&
        workspace.BrowseFolders(".", 50, default).Children is ["Team A"], "Paginated subfolders");

    var source = await workspace.CreateSourceAsync(new SourceInput("Team", FeedKind.Folder, "Team A"), default);
    Check(source.Location == "Team A", "Only the portable location is saved");
    Task<PackagePage> Browse(string query = "", bool prerelease = false) =>
        workspace.BrowseAsync(source.Id, query, prerelease, 0, default);
    Check((await Browse()).Inventory is { Packages: 0, Versions: 0 }, "Empty connected folder");
    void Package(string id, string version)
    {
        using var archive = ZipFile.Open(Path.Combine(packages, $"{id}.{version}.nupkg"), ZipArchiveMode.Create);
        using var writer = new StreamWriter(archive.CreateEntry(id + ".nuspec").Open());
        writer.Write($"<package><metadata><id>{id}</id><version>{version}</version></metadata></package>");
    }
    Package("Team.Scheduling", "1.0.0-preview");
    File.WriteAllText(Path.Combine(packages, "invalid.nupkg"), "not an archive");
    Check(await Browse() is { Packages.Count: 0, Inventory: { Packages: 1, Versions: 1, Prereleases: 1,
        HasMatchingPrereleases: true } }, "Prerelease-only folder and skipped invalid archive");
    Package("Team.Stable", "1.0.0");
    Package("Team.Stable", "1.1.0-preview");
    Check(await Browse() is { Packages: [{ Version: "1.0.0" }], Inventory: { Packages: 2, Versions: 3, Prereleases: 2 } },
        "Whole-source totals and stable default");
    Check((await Browse("team.sch*")).Inventory!.HasMatchingPrereleases &&
        !(await Browse("unrelated")).Inventory!.HasMatchingPrereleases, "Search-specific prerelease hint");
    Check((await Browse("team.sch*", true)).Packages is [{ Id: "Team.Scheduling" }], "Show matching prereleases");
    Directory.Move(team, Path.Combine(root, "moved"));
    Reject<FeedConnectionException>(() => workspace.Packages(source.Id));
    Console.WriteLine("Passed mounted folder navigation, isolation, source totals and prerelease filtering.");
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

    configuration["Cloud:PredictiveWorkers"] = "true";
    configuration["Cloud:WorkerGalleryImage"] = BatchLauncherCheck.Gallery;
    using var handler = new BatchLauncherCheck();
    var runner = handler.Runner(configuration);
    Task<WorkerReview> Prepare(Guid workspace) => jobs.PrepareWorkerAsync(workspace, catalogs[workspace],
        editions[workspace].Id, runner, default);
    var reviews = await Task.WhenAll(Prepare(id), Prepare(id));
    Check(reviews.Any(x => x.State == "Preparing") && handler.Prepared.HasValue, "Prepare exactly one worker");
    Check((await Prepare(id)).State == "Preparing" && (await Prepare(workspaces[1].Id)).State == "OnDemand",
        "Reopening review reuses the reservation without borrowing from another workspace");
    Check((await jobs.ReviewStatusAsync(id, editions[id].Id, runner, default)).State == "Ready"
        && (await jobs.ReviewStatusAsync(workspaces[1].Id, editions[id].Id, runner, default)).State == "OnDemand"
        && (await jobs.ReviewStatusAsync(id, Guid.NewGuid(), runner, default)).State == "OnDemand"
        && uploads.Count == 0, "Review must not stage inputs or expose another recipe's worker");

    var queued = await Task.WhenAll(TryAsync(() => Queue(id)), TryAsync(() => Queue(id)));
    Check(queued.Count(x => x) == 1, "Only one queued build per workspace");
    var active = (await jobs.ListAsync(id, null, default)).Single();
    var message = new CloudBuildMessage(id, active.Id);
    Check(await jobs.ReservationAsync(message, default) == handler.Prepared &&
        await jobs.ReservationAsync(new(workspaces[1].Id, active.Id), default) is null,
        "Bind the job only to the matching build");
    Check(!await TryAsync(() => Prepare(id)), "Review checks capacity like an actual build");
    await jobs.SaveAsync(message, active.Record(BuildStep.WaitingForWorker) with { Status = BuildStatus.Running }, default);
    Check((await jobs.GetAsync(message, default))?.Output?.Last().Step == BuildStep.WaitingForWorker,
        "Persist output in the hosted build detail");
    Check((await jobs.ListAsync(id, null, default)).Single().Output is null &&
        await jobs.GetAsync(new CloudBuildMessage(workspaces[1].Id, active.Id), default) is null,
        "Build output stays out of lists and other workspaces");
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
