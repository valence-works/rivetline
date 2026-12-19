using System.Text.Json;
using CShells.Features;
using Microsoft.AspNetCore.DataProtection;

namespace ValenceWorks.Rivetline.Studio.Hosting;

[ShellFeature("Studio.Worker", DependsOn = [typeof(CoreFeature)])]
public sealed class WorkerFeature(WebApplicationBuilder builder) : IStudioHost
{
    public void ConfigureServices(IServiceCollection services)
    {
        services.AddHttpClient<CatalogClient>(client =>
        {
            client.MaxResponseContentBufferSize = CatalogClient.Limit;
            client.Timeout = TimeSpan.FromSeconds(20);
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
        var secretRoot = Path.GetFullPath(builder.Configuration["RIVETLINE_FEED_SECRETS"] ?? "/credentials");
        services.AddDataProtection().SetApplicationName("Rivetline.Studio")
            .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(secretRoot, "keys")));
        services.AddSingleton<IFeedSecrets>(provider => new FeedSecrets(secretRoot, provider.GetRequiredService<IDataProtectionProvider>()));
        services.AddSingleton(provider => new RegistrySecrets(secretRoot, provider.GetRequiredService<IDataProtectionProvider>()));
        services.AddSingleton<ImagePublisher>();
        services.AddHttpClient("docker-hub", client =>
        {
            client.BaseAddress = new Uri("https://hub.docker.com/v2/namespaces/");
            client.MaxResponseContentBufferSize = 2 * 1024 * 1024;
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
        services.AddSingleton<IDistributionBuilder, DistributionBuilder>();
        services.AddSingleton<Workspace>();
        services.AddSingleton<BuildQueue>();
        services.AddHostedService(provider => provider.GetRequiredService<BuildQueue>());
        services.AddHostedService(provider => provider.GetRequiredService<ImagePublisher>());
        services.AddSingleton<RuntimeValidator>();
        services.AddHostedService(provider => provider.GetRequiredService<RuntimeValidator>());
    }

    public void Configure(WebApplication app)
    {
        var api = CoreFeature.MapWorkspaceApi(app, "/api");
        CoreFeature.MapWorkspaceBuilds(api);
        api.MapGet("/catalogs", (CatalogClient client) => client.Sources());
        api.MapGet("/catalogs/{source}", (string source, CatalogClient client, CancellationToken token) => client.ListAsync(source, token));
        api.MapPost("/catalogs/{source}/{action}", (string source, string action, CatalogSelection selection,
            CatalogClient client, Workspace workspace, CancellationToken token) =>
            workspace.ShareAsync(client, source, action, selection, token));
        api.MapGet("/contributions", (Workspace workspace) => workspace.Contributions());
        api.MapPost("/contributions/preview", (LocalContribution input, Workspace workspace, CancellationToken token) =>
            workspace.ContributionAsync(input, false, token));
        api.MapPost("/contributions", (LocalContribution input, Workspace workspace, CancellationToken token) =>
            workspace.ContributionAsync(input, true, token));
        api.MapGet("/discovery", (Guid? reviewId, Workspace workspace) => workspace.Discovery(reviewId));
        api.MapPost("/discovery/inspect", (DiscoveryRequest input, Workspace workspace, CancellationToken token) =>
            workspace.DiscoverPackageAsync(input, token));
        api.MapGet("/host-mappings", (Workspace workspace) => workspace.LocalMappings());
        api.MapPost("/host-mappings/preview", (LocalHostMapping input, Workspace workspace, CancellationToken token) =>
            workspace.PreviewMappingAsync(input, token));
        api.MapPost("/host-mappings", (LocalHostMapping input, Workspace workspace, CancellationToken token) =>
            workspace.PreviewMappingAsync(input, token, save: true));
        api.MapGet("/capabilities", (Workspace workspace) => workspace.LocalCapabilities());
        api.MapPost("/capabilities/preview", (LocalCapability input, Workspace workspace, CancellationToken token) =>
            workspace.PreviewCapabilityAsync(input, token));
        api.MapPost("/capabilities", (LocalCapability input, Workspace workspace, CancellationToken token) =>
            workspace.PreviewCapabilityAsync(input, token, save: true));
        api.MapGet("/capabilities/{key}/export", (string key, Workspace workspace, CancellationToken token) =>
            workspace.ExportCapabilityAsync(key, token));
        api.MapGet("/presets", (Workspace workspace) => workspace.LocalPresets());
        api.MapPost("/presets", (SavePreset request, Workspace workspace, CancellationToken token) =>
            workspace.SavePresetAsync(request, token));
        api.MapGet("/presets/{key}/export", (string key, Workspace workspace) =>
            Results.File(JsonSerializer.SerializeToUtf8Bytes(workspace.ExportPreset(key), new JsonSerializerOptions(JsonSerializerDefaults.Web)
                { PropertyNamingPolicy = V1Names.Instance, WriteIndented = true }), "application/json", key + ".preset.json"));
        api.MapPost("/presets/import", (JsonElement bundle, Workspace workspace, CancellationToken token) =>
            workspace.ImportPresetAsync(bundle, token));
        api.MapGet("/host-pairs", (Workspace workspace) => workspace.HostPairs());
        api.MapPost("/host-pairs", (RegisterHostPair request, Workspace workspace, CancellationToken token) =>
            workspace.RegisterPairAsync(request, token));
        api.MapGet("/composition-inspection", (string? hostPair, Workspace workspace, CancellationToken token) =>
            workspace.InspectCompositionAsync(hostPair, token));
        api.MapPost("/composition-reviews", (Composition intent, Workspace workspace, CancellationToken token) =>
            workspace.ReviewCompositionAsync(intent, token));
        api.MapGet("/git-repositories", (Workspace workspace) => workspace.GitLinks());
        api.MapPost("/git-repositories", (GitLinkInput input, Workspace workspace, CancellationToken token) =>
            workspace.LinkGitAsync(input, token));
        api.MapPost("/git-repositories/{id:guid}/unlink", (Guid id, Workspace workspace) =>
        {
            workspace.UnlinkGit(id);
            return Results.Ok(new { unlinked = true });
        });
        api.MapGet("/git-repositories/{id:guid}/recipes", (Guid id, Workspace workspace, CancellationToken token) =>
            workspace.ReadGitFolderAsync(id, token));
        api.MapGet("/git-repositories/{id:guid}/recipe", (Guid id, string path, Workspace workspace, CancellationToken token) =>
            workspace.ReadGitRecipeAsync(id, path, token));
        api.MapPost("/git-repositories/{id:guid}/recipe", (Guid id, GitRecipeChange change, Workspace workspace, CancellationToken token) =>
            workspace.PushGitRecipeAsync(id, change, token));
        api.MapPost("/editions/{id:guid}/builds", async (Guid id, string? approval, BuildQueue queue, CancellationToken token) =>
            Results.Accepted(value: await queue.EnqueueAsync(id, approval, token)));
        api.MapPost("/registries/{id:guid}/browse", (Guid id, RegistryQuery query, Workspace workspace,
            IHttpClientFactory clients, CancellationToken token) => workspace.BrowseRegistryAsync(id, query, clients, token));
        api.MapGet("/registries", (Workspace workspace) => workspace.Registries());
        api.MapPost("/registries", (RegisterRegistry input, Workspace workspace) => workspace.Register(input));
        api.MapPost("/registries/{id:guid}/credentials", (Guid id, FeedCredentials input, Workspace workspace) =>
            workspace.ChangeRegistry(id, input));
        api.MapPost("/registries/{id:guid}/remove", (Guid id, Workspace workspace) => workspace.ChangeRegistry(id, null));
        api.MapPost("/editions/{id:guid}/build-and-push", async (Guid id, string? approval, PushRequest input, BuildQueue queue, CancellationToken token) =>
            Results.Accepted(value: await queue.EnqueueAsync(id, approval, token, input)));
        api.MapPost("/builds/{id:guid}/push", (Guid id, PushRequest input, Workspace workspace, ImagePublisher publisher) =>
        {
            var job = workspace.QueuePush(id, input);
            publisher.Enqueue(job);
            return Results.Accepted(value: job);
        });
        api.MapPost("/builds/{id:guid}/validate-runtime", (Guid id, RuntimeValidator validator) =>
            Results.Accepted($"/api/builds/{id}", validator.Enqueue(id)));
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
}
