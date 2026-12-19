using CShells.Features;

namespace ValenceWorks.Rivetline.Studio.Hosting;

[ShellFeature("Studio.ApplicationBundles", DependsOn = [typeof(WorkerFeature)])]
public sealed class ApplicationBundlesFeature : IWorkerFeature
{
    public void ConfigureServices(IServiceCollection services) { }

    public void MapEndpoints(RouteGroupBuilder api)
    {
        api.MapGet("/application-bundles", (Workspace workspace) => workspace.BundleStatus());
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
}
