using System.Text.Json;
using CShells.Features;
using Microsoft.AspNetCore.DataProtection;
using ValenceWorks.Rivetline.Studio.Cloud;

namespace ValenceWorks.Rivetline.Studio.Hosting;

[ShellFeature("Studio.Worker", DependsOn = [typeof(CoreFeature)])]
public sealed class WorkerFeature(WebApplicationBuilder builder) : IStudioHost
{
    internal static string SecretRoot(IConfiguration config) =>
        Path.GetFullPath(config["RIVETLINE_FEED_SECRETS"] ?? "/credentials");

    internal IEnumerable<Type> SelectedFeatures()
    {
        if (builder.Configuration.GetValue("RIVETLINE_APPLICATION_BUNDLES", true))
            yield return typeof(ApplicationBundlesFeature);
        if (builder.Configuration.GetValue("RIVETLINE_GIT_SYNC", false))
            yield return typeof(GitSyncFeature);
        if (builder.Configuration.GetValue("RIVETLINE_REGISTRY_PUBLISHING", true))
            yield return typeof(RegistryPublishingFeature);
        if (builder.Configuration.GetValue("RIVETLINE_RUNTIME_VALIDATION", true))
            yield return typeof(RuntimeValidationFeature);
    }

    public void ConfigureServices(IServiceCollection services)
    {
        services.AddHttpClient<CatalogClient>(client =>
        {
            client.MaxResponseContentBufferSize = CatalogClient.Limit;
            client.Timeout = TimeSpan.FromSeconds(20);
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
        var secretRoot = SecretRoot(builder.Configuration);
        services.AddDataProtection().SetApplicationName("Rivetline.Studio")
            .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(secretRoot, "keys")));
        services.AddSingleton<IFeedSecrets>(provider => new FeedSecrets(secretRoot, provider.GetRequiredService<IDataProtectionProvider>()));
        services.AddSingleton<IDistributionBuilder, DistributionBuilder>();
        services.AddSingleton<WorkerFeatures>();
        services.AddSingleton<Workspace>();
        services.AddSingleton<BuildQueue>();
        services.AddHostedService(provider => provider.GetRequiredService<BuildQueue>());
    }

    public void Configure(WebApplication app)
    {
        var api = CoreFeature.MapWorkspaceApi(app, "/api");
        CoreFeature.MapWorkspaceBuilds(api);
        foreach (var feature in app.Services.GetServices<IWorkerFeature>())
            feature.MapEndpoints(api);

        api.MapGet("/mounted-folders", (string? path, int? offset, Workspace workspace, CancellationToken token) =>
            workspace.BrowseFolders(path ?? ".", offset ?? 0, token));
        api.MapGet("/catalogs", (CatalogClient client) => client.Sources());
        api.MapGet("/catalogs/{source}", (string source, CatalogClient client, CancellationToken token) => client.ListAsync(source, token));
        api.MapPost("/catalogs/{source}/{action}", (string source, string action, CatalogSelection selection,
            CatalogClient client, Workspace workspace, CancellationToken token) =>
            workspace.ShareAsync(client, source, action, selection, token));
        MapLibrary(api, api);
        api.MapGet("/host-pairs", (Workspace workspace) => workspace.HostPairs());
        api.MapPost("/host-pairs", (RegisterHostPair request, Workspace workspace, CancellationToken token) =>
            workspace.RegisterPairAsync(request, token));
        api.MapGet("/composition-inspection", (string? hostPair, Workspace workspace, CancellationToken token) =>
            workspace.InspectCompositionAsync(hostPair, token));
        api.MapPost("/composition-reviews", (Composition intent, Workspace workspace, CancellationToken token) =>
            workspace.ReviewCompositionAsync(intent, token));
        api.MapPost("/editions/{id:guid}/builds", async (Guid id, string? approval, BuildQueue queue, CancellationToken token) =>
            Results.Accepted(value: await queue.EnqueueAsync(id, approval, token)));
        api.MapPost("/trash/delete-preview", (PlanTrashDeletion input, Workspace workspace) => workspace.PreviewTrashDeletion(input));
        api.MapPost("/trash/delete", (ConfirmTrashDeletion input, Workspace workspace) =>
        {
            try
            {
                return Results.Ok(workspace.DeleteTrash(input));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return Results.Json(new { error = "Studio could not access the workspace storage. Review Trash before trying again." },
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        });
    }

    internal static void MapLibrary(RouteGroupBuilder api, RouteGroupBuilder write)
    {
        api.MapGet("/contributions", (Workspace workspace) => workspace.Contributions()).WithMetadata(new CatalogRead(Scope: CatalogScope.Metadata));
        write.MapPost("/contributions/preview", (LocalContribution input, Workspace workspace, CancellationToken token) =>
            workspace.ContributionAsync(input, false, token));
        write.MapPost("/contributions", (LocalContribution input, Workspace workspace, CancellationToken token) =>
            workspace.ContributionAsync(input, true, token));
        api.MapGet("/discovery", (Guid? reviewId, string? target, Workspace workspace) => workspace.Discovery(reviewId, target)).WithMetadata(new CatalogRead(Scope: CatalogScope.Packages));
        write.MapPost("/discovery/inspect", (DiscoveryRequest input, Workspace workspace, CancellationToken token) =>
            workspace.DiscoverPackageAsync(input, token));
        api.MapGet("/host-mappings", (Workspace workspace) => workspace.LocalMappings()).WithMetadata(new CatalogRead(Scope: CatalogScope.Metadata));
        write.MapPost("/host-mappings/preview", (LocalHostMapping input, Workspace workspace, CancellationToken token) =>
            workspace.PreviewMappingAsync(input, token));
        write.MapPost("/host-mappings", (LocalHostMapping input, Workspace workspace, CancellationToken token) =>
            workspace.PreviewMappingAsync(input, token, save: true));
        api.MapGet("/capabilities", (Workspace workspace) => workspace.LocalCapabilities()).WithMetadata(new CatalogRead(Scope: CatalogScope.Metadata));
        write.MapPost("/capabilities/preview", (LocalCapability input, Workspace workspace, CancellationToken token) =>
            workspace.PreviewCapabilityAsync(input, token));
        write.MapPost("/capabilities", (LocalCapability input, Workspace workspace, CancellationToken token) =>
            workspace.PreviewCapabilityAsync(input, token, save: true));
        write.MapPost("/capabilities/from-features/preview", (FeatureSelection input, Workspace workspace, CancellationToken token) =>
            workspace.FeatureCapabilityAsync(input, false, token));
        write.MapPost("/capabilities/from-features", (FeatureSelection input, Workspace workspace, CancellationToken token) =>
            workspace.FeatureCapabilityAsync(input, true, token));
        api.MapGet("/capabilities/{key}/export", (string key, Workspace workspace, CancellationToken token) =>
            workspace.ExportCapabilityAsync(key, token));
        api.MapGet("/presets", (Workspace workspace) => workspace.LocalPresets()).WithMetadata(new CatalogRead(Scope: CatalogScope.Metadata));
        write.MapPost("/presets", (SavePreset request, Workspace workspace, CancellationToken token) =>
            workspace.SavePresetAsync(request, token));
        api.MapGet("/presets/{key}/export", (string key, Workspace workspace) =>
            Results.File(JsonSerializer.SerializeToUtf8Bytes(workspace.ExportPreset(key), new JsonSerializerOptions(JsonSerializerDefaults.Web)
                { PropertyNamingPolicy = V1Names.Instance, WriteIndented = true }), "application/json", key + ".preset.json"));
        write.MapPost("/presets/import", (JsonElement bundle, Workspace workspace, CancellationToken token) =>
            workspace.ImportPresetAsync(bundle, token));
    }
}
