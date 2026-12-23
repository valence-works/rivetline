using Microsoft.AspNetCore.Http.Features;
using ValenceWorks.Rivetline.Studio.Cloud;

namespace ValenceWorks.Rivetline.Studio.Hosting;

internal static class CloudApplicationRoutes
{
    internal static void Map(RouteGroupBuilder api)
    {
        static RouteGroupBuilder Owners(RouteGroupBuilder group) => group.MapGroup("").AddEndpointFilter(
            (context, next) => context.HttpContext.Items[CloudWorkspaceAccess.OwnerKey] is true
                ? next(context) : ValueTask.FromResult<object?>(Results.StatusCode(403)));

        var library = api.MapGroup("").AddEndpointFilter((context, next) =>
            context.HttpContext.RequestServices.GetRequiredService<Workspace>().IsCloudApplication
                ? next(context) : ValueTask.FromResult<object?>(Results.NotFound()));
        WorkerFeature.MapLibrary(library, Owners(library));
        api.MapGet("/applications", (Workspace workspace) => workspace.ApplicationLibrary()).WithMetadata(new CatalogRead(Scope: CatalogScope.Metadata));
        var owners = Owners(api);
        ApplicationBundlesFeature.MapHosts(owners);
        var upgrades = owners.MapGroup("/editions/{id:guid}/upgrades/{target:guid}");
        upgrades.MapGet("", (Guid id, Guid target, Workspace workspace, CancellationToken token) =>
            workspace.ReviewUpgradeAsync(id, target, token)).WithMetadata(new CatalogRead(Scope: CatalogScope.Packages));
        upgrades.MapPost("", (Guid id, Guid target, SaveRecipeUpgrade request, Workspace workspace, CancellationToken token) =>
            workspace.SaveUpgradeAsync(id, target, request, token));
        owners.MapGet("/applications/{id:guid}/design", (Guid id, Workspace workspace) => workspace.EditApplication(id));
        owners.MapGet("/applications/{id:guid}/download", (Guid id, Workspace workspace) => workspace.DownloadVersion(id));
        owners.MapPost("/applications/{id:guid}/archive", (Guid id, ArchiveInput input, Workspace workspace) =>
        {
            workspace.ArchiveApplication(id, input.Archived);
            return Results.Ok(new { input.Archived });
        });

        var bundles = owners.MapGroup("/application-bundles");
        ApplicationBundlesFeature.MapCatalog(bundles);
        bundles.MapGet("/comparison", (Guid review, Workspace workspace) => workspace.Designer().CompareCatalog(review));
        bundles.MapGet("", (Workspace workspace) => workspace.Designer().BundleStatus()).WithMetadata(new CatalogRead(Scope: CatalogScope.Metadata));
        bundles.MapPost("/discover", (HostSelection request, Workspace workspace, CancellationToken token) =>
            request.Custom is null ? throw new ArgumentException("Choose your own host definitions.") :
                workspace.Designer().DiscoverHostsAsync(request, token));
        bundles.MapPost("/create", (ApplicationDesign request, Workspace workspace, CancellationToken token) =>
            workspace.Designer().DesignCloudApplicationAsync(request, token));
        bundles.MapPost("/review-export/{id:guid}", (Guid id, Guid? from, Workspace workspace, CancellationToken token) =>
            workspace.Designer().ReviewCloudExportAsync(id, token, from));
        bundles.MapGet("/download/{id:guid}", (Guid id, Workspace workspace) => workspace.Designer().DownloadApplication(id));
        bundles.MapPost("/review", (HttpContext context, Guid? from, Workspace workspace, CancellationToken token) =>
        {
            if (context.Request.ContentLength > Workspace.MaxCloudBundleBytes)
                throw new ArgumentException("Choose a bundle up to 256 MiB.");
            if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
                limit.MaxRequestBodySize = Workspace.MaxCloudBundleBytes;
            return workspace.Designer().ReviewApplicationAsync(context.Request.Body, token, from);
        });
        bundles.MapPost("/install", (BundleConfirmation request, Workspace workspace, CancellationToken token) =>
            workspace.Designer().FinishApplicationAsync(request, true, token));
        bundles.MapPost("/discard", (BundleConfirmation request, Workspace workspace, CancellationToken token) =>
            workspace.Designer().FinishApplicationAsync(request, false, token));
    }
}
