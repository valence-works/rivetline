using CShells.Features;
using Microsoft.AspNetCore.Mvc;
using ValenceWorks.Rivetline.Studio.Cloud;

namespace ValenceWorks.Rivetline.Studio.Hosting;

[ShellFeature("Studio.ApplicationBundles", DependsOn = [typeof(WorkerFeature)])]
public sealed class ApplicationBundlesFeature : IWorkerFeature
{
    public void ConfigureServices(IServiceCollection services) { }

    public void MapEndpoints(RouteGroupBuilder api)
    {
        MapHosts(api);
        MapCatalog(api.MapGroup("/application-bundles"));
        api.MapPost("/application-bundles/compare", (HttpContext context, Workspace workspace, CancellationToken token) =>
        {
            CoreFeature.ConfigureBackupTransfer(context);
            return workspace.CompareLocalCatalogAsync(context.Request.Body, token);
        });
        api.MapGet("/application-bundles", (Workspace workspace) => workspace.BundleStatus());
        api.MapPost("/application-bundles/hosts", (HostLookup request, Workspace workspace) =>
            workspace.MatchHosts(request.Reference));
        api.MapPost("/application-bundles/discover", (HostSelection request, Workspace workspace, CancellationToken token) =>
            workspace.DiscoverHostsAsync(request, token));
        api.MapPost("/application-bundles/create", (ApplicationDesign request, Workspace workspace,
            [FromServices] GitRecipes? git, CancellationToken token) => workspace.CreateApplicationAsync(request, token, git));
        api.MapPost("/application-bundles/review-export/{id:guid}", (Guid id, Workspace workspace, CancellationToken token) =>
            workspace.ReviewExportAsync(id, token));
        api.MapGet("/application-bundles/authoring", (Workspace workspace) => workspace.BundleAuthoring());
        api.MapPost("/application-bundles/prepare", (HttpContext context, Workspace workspace, CancellationToken token) =>
        {
            CoreFeature.ConfigureBackupTransfer(context);
            return workspace.PrepareBundleAsync(context.Request, token);
        });
        api.MapGet("/application-bundles/download/{id:guid}", (Guid id, Workspace workspace) => workspace.DownloadApplication(id));
        api.MapPost("/application-bundles/review", (HttpContext context, Workspace workspace, CancellationToken token) =>
        {
            CoreFeature.ConfigureBackupTransfer(context);
            return workspace.ReviewApplicationAsync(context.Request.Body, token);
        });
        api.MapPost("/application-bundles/install", (BundleConfirmation request, Workspace workspace, CancellationToken token) =>
            workspace.FinishApplicationAsync(request, install: true, token));
        api.MapPost("/application-bundles/discard", (BundleConfirmation request, Workspace workspace, CancellationToken token) =>
            workspace.FinishApplicationAsync(request, install: false, token));
    }

    internal static void MapCatalog(RouteGroupBuilder bundles)
    {
        bundles.MapGet("/catalog", (Guid? key, Workspace workspace) => workspace.CatalogInputs(key));
        bundles.MapGet("/updates", (Guid? key, string target, Guid sourceId, bool? prerelease, string? prefix,
            Workspace workspace, CancellationToken token) =>
            workspace.CheckCatalogAsync(key, target, sourceId, prerelease == true, prefix, token));
    }

    internal static void MapHosts(RouteGroupBuilder api)
    {
        api.MapGet("/host-definitions", (Workspace workspace) => workspace.SavedHosts()).WithMetadata(new CatalogRead(Scope: CatalogScope.Metadata));
        api.MapPost("/host-definitions", (SaveHost request, Workspace workspace) => workspace.SaveDefinition(null, request));
        api.MapPost("/host-definitions/{id:guid}", (Guid id, SaveHost request, Workspace workspace) => workspace.SaveDefinition(id, request));
        api.MapPost("/host-definitions/{id:guid}/archive", (Guid id, ArchiveInput input, Workspace workspace) =>
            workspace.ArchiveDefinition(id, input.Archived));
        api.MapPost("/host-definitions/trash", (TrashBatchInput input, Workspace workspace) =>
            Workspace.MoveToTrash(input, id => workspace.ArchiveDefinition(id, true)));
    }
}
