using Npgsql;
using ValenceWorks.Rivetline.Studio.Cloud;

namespace ValenceWorks.Rivetline.Studio.Hosting;

// The hosted routes share the worker's Git and registry operations, never its local host or queue.
internal sealed class CloudConnectionRoutes
{
    internal static void Add(WebApplicationBuilder builder)
    {
        var config = builder.Configuration;
        var services = builder.Services;
        services.AddScoped(provider =>
        {
            var context = provider.GetRequiredService<IHttpContextAccessor>().HttpContext;
            if (context?.Items[CloudWorkspaceAccess.OwnerKey] is not true ||
                context.Items[CloudWorkspaceAccess.WorkspaceKey] is not Guid workspace)
                throw new InvalidOperationException("A verified workspace owner is required.");
            return new CloudConnections(workspace, provider.GetRequiredService<NpgsqlDataSource>(), provider);
        });
        if (config.GetValue<bool>("Cloud:GitSync"))
            services.AddScoped(provider =>
            {
                var store = provider.GetRequiredService<CloudConnections>();
                return new GitRecipes(config, store.Secrets("git"), null, store);
            });
        if (config.GetValue<bool>("Cloud:RegistryPublishing") || config.GetValue<bool>("Cloud:RegistryBases"))
            RegistryPublishingFeature.AddDockerHub(services);
        if (config.GetValue<bool>("Cloud:RegistryPublishing") && !builder.Environment.IsDevelopment())
            services.AddHostedService<CloudPublisher>();
    }

    internal static void Map(WebApplication app, RouteGroupBuilder api)
    {
        var owner = api.MapGroup("").WithMetadata(new CloudConnectionRoutes());
        if (app.Configuration.GetValue<bool>("Cloud:GitSync"))
        {
            GitSyncFeature.MapGit(owner);
            if (!app.Environment.IsDevelopment())
                owner.MapGet("/git-repositories/builds/{buildId:guid}", (Guid buildId, CloudConnections store, CancellationToken token) =>
                    store.RecipeAsync(buildId, token));
        }
        var publishing = app.Configuration.GetValue<bool>("Cloud:RegistryPublishing");
        var bases = app.Configuration.GetValue<bool>("Cloud:RegistryBases");
        if (!publishing && !bases) return;
        // This operation writes the workspace catalog, so use the catalog lock and persistence middleware.
        if (bases)
            api.MapPost("/bases/registry", (Workspace workspace, RegisterCloudBase input, CancellationToken token) =>
                workspace.RegisterCloudBaseAsync(input, token));
        owner.MapGet("/registries", (CloudConnections store) => store.List<RegistryEntry>());
        owner.MapPost("/registries", (CloudConnections store, RegisterRegistry input) => store.Register(input));
        owner.MapPost("/registries/{id:guid}/credentials", (CloudConnections store, Guid id, FeedCredentials input) =>
            store.Change(id, input));
        owner.MapPost("/registries/{id:guid}/remove", (CloudConnections store, Guid id) => store.Change(id, null));
        owner.MapPost("/registries/{id:guid}/browse", (CloudConnections store, Guid id, RegistryQuery query,
            IHttpClientFactory clients, CancellationToken token) =>
        {
            var entry = id == Guid.Empty ? new RegistryEntry(id, "Docker Hub", "docker.io", "", false) : store.Registry(id);
            return Workspace.BrowseRegistryAsync(entry, query, clients, () => RegistryClient.Config(entry,
                entry.Authenticated ? store.Secrets("registry").Read(id) : null), token);
        });
        if (publishing && !app.Environment.IsDevelopment())
            owner.MapPost("/builds/{id:guid}/push", async (CloudConnections store, Guid id, PushRequest input,
                CloudBuildJobs jobs, HttpContext context, CancellationToken token) =>
                Results.Accepted(value: await jobs.QueuePublishAsync(store, id, input,
                    CloudAuthentication.AccountId(context.User)!.Value, token)));
    }
}
