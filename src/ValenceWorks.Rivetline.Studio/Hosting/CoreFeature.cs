using System.Text.Json;
using CShells.Features;
using Microsoft.AspNetCore.Http.Features;
using ValenceWorks.Rivetline.Studio.Cloud;

namespace ValenceWorks.Rivetline.Studio.Hosting;

[ShellFeature("Studio.Core", DependsOn = [typeof(RecipeTemplatesFeature)])]
public sealed class CoreFeature : IShellFeature
{
    public void ConfigureServices(IServiceCollection services) => services.AddSingleton<RemoteNuGet>();

    internal static RouteGroupBuilder MapWorkspaceApi(WebApplication app, string prefix)
    {
        app.Use(async (context, next) =>
        {
            try
            {
                await next(context);
            }
            catch (DependencyResolutionException error)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await context.Response.WriteAsJsonAsync(new { error = error.Message, canSearch = error.CanSearch });
            }
            catch (Exception error) when (error is ArgumentException or BadHttpRequestException or JsonException)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await context.Response.WriteAsJsonAsync(new { error = error.Message });
            }
            catch (FileNotFoundException)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                await context.Response.WriteAsJsonAsync(new { error = "This workspace item could not be found." });
            }
        });

        var api = app.MapGroup(prefix);
        _ = app.Services.GetRequiredService<RecipeTemplatePolicy>();
        RecipeTemplatesFeature.Map(api);
        api.MapGet("/settings", (Workspace workspace) => workspace.Settings).WithMetadata(new CatalogRead());
        api.MapGet("/workspace-backup", (HttpContext context, Workspace workspace, CancellationToken token) =>
        {
            ConfigureBackupTransfer(context);
            return Results.File(workspace.ExportWorkspace(token), "application/zip", $"rivetline-workspace-{DateTime.UtcNow:yyyy-MM-dd}.zip");
        });
        api.MapPost("/workspace-backup", (HttpContext context, Workspace workspace, CancellationToken token) =>
        {
            ConfigureBackupTransfer(context);
            return workspace.ImportWorkspaceAsync(context.Request.Body, token);
        });
        api.MapGet("/dependency-source-rules", (Workspace workspace) => workspace.SourceRules()).WithMetadata(new CatalogRead());
        api.MapPost("/dependency-source-rules", (SourceRule[] rules, Workspace workspace) => workspace.SaveSourceRules(rules));
        api.MapPost("/dependency-reviews", (DependencyRequest request, Workspace workspace, CancellationToken token) =>
            workspace.ReviewDependenciesAsync(request, token));
        api.MapPost("/dependency-reviews/search", (DependencySearch search, Workspace workspace, CancellationToken token) =>
            workspace.ReviewDependenciesAsync(search.Request, token, search.AdditionalSourceIds ?? []));
        api.MapGet("/dependency-reviews/{id:guid}", (Guid id, Workspace workspace) => workspace.GetDependencyReview(id)).WithMetadata(new CatalogRead());
        api.MapGet("/bases", (Workspace workspace) => workspace.BaseImages()).WithMetadata(new CatalogRead());
        api.MapPost("/bases", (BaseImageInput input, Workspace workspace) => workspace.RegisterBase(input));
        api.MapPost("/bases/{id:guid}/archive", (Guid id, ArchiveInput input, Workspace workspace) => workspace.ArchiveBase(id, input.Archived));
        api.MapPost("/bases/trash", (TrashBatchInput input, Workspace workspace) =>
            Workspace.MoveToTrash(input, id => workspace.ArchiveBase(id, true)));
        api.MapGet("/package-sources", (Workspace workspace) => workspace.PackageSources()).WithMetadata(new CatalogRead());
        api.MapPost("/package-sources", (SourceInput input, Workspace workspace, CancellationToken token) =>
            workspace.CreateSourceAsync(input, token));
        api.MapPost("/package-sources/{id:guid}/archive", (Guid id, ArchiveInput input, Workspace workspace) => workspace.ArchiveSource(id, input.Archived));
        api.MapPost("/package-sources/trash", (TrashBatchInput input, Workspace workspace) =>
            Workspace.MoveToTrash(input, id =>
            {
                if (id == Guid.Empty)
                    throw new FileNotFoundException();
                workspace.ArchiveSource(id, true);
            }));
        api.MapPost("/package-sources/{id:guid}/credentials", (Guid id, FeedCredentials input, Workspace workspace, CancellationToken token) =>
            workspace.UpdateCredentialsAsync(id, input, token));
        api.MapGet("/package-sources/{id:guid}/packages", (Guid id, Workspace workspace) => workspace.Packages(id)).WithMetadata(new CatalogRead());
        api.MapPost("/package-sources/{id:guid}/packages/archive", (Guid id, PackageArchiveInput input, Workspace workspace) =>
            workspace.ArchivePackage(id, input));
        api.MapGet("/package-sources/{id:guid}/browse", (Guid id, string? query, bool? prerelease, int? offset, Workspace workspace, CancellationToken token) =>
            workspace.BrowseAsync(id, query, prerelease ?? false, offset ?? 0, token));
        api.MapGet("/package-sources/{id:guid}/search", (Guid id, string query, bool? prerelease, Workspace workspace, CancellationToken token) =>
            workspace.SearchAsync(id, query, prerelease ?? false, token));
        api.MapGet("/package-sources/{id:guid}/versions", (Guid id, string package, bool? prerelease, Workspace workspace, CancellationToken token) =>
            workspace.VersionsAsync(id, package, prerelease ?? false, token));
        api.MapPost("/package-sources/{id:guid}/packages", (Guid id, HttpRequest request, Workspace workspace, CancellationToken token) =>
            workspace.AddPackageAsync(id, request.Body, token));
        api.MapGet("/editions", (Workspace workspace) => workspace.Editions()).WithMetadata(new CatalogRead());
        api.MapPost("/editions", (EditionInput input, Workspace workspace) => workspace.Create(input));
        api.MapPost("/editions/{id:guid}", (Guid id, EditionInput input, Workspace workspace) => workspace.Save(id, input));
        api.MapPost("/editions/{id:guid}/duplicate", (Guid id, EditionName input, Workspace workspace) => workspace.Duplicate(id, input.Name));
        api.MapPost("/editions/{id:guid}/archive", (Guid id, ArchiveInput input, Workspace workspace) => workspace.ArchiveEdition(id, input.Archived));
        api.MapPost("/editions/trash", (TrashBatchInput input, Workspace workspace) =>
            Workspace.MoveToTrash(input, id => workspace.ArchiveEdition(id, true)));
        return api;
    }

    internal static void MapWorkspaceBuilds(RouteGroupBuilder api)
    {
        api.MapGet("/editions/{id:guid}/builds", (Guid id, Workspace workspace) => workspace.Builds(id).Select(build => build with { Output = null }));
        api.MapGet("/builds", (Workspace workspace) => workspace.Builds().Select(build => build with { Output = null }));
        api.MapGet("/builds/{id:guid}", (Guid id, Workspace workspace) => workspace.Build(id));
        api.MapPost("/builds/{id:guid}/archive", (Guid id, ArchiveInput input, Workspace workspace) => workspace.ArchiveBuild(id, input.Archived));
        api.MapPost("/builds/trash", (TrashBatchInput input, Workspace workspace) =>
            Workspace.MoveToTrash(input, id => workspace.ArchiveBuild(id, true)));
        api.MapPost("/trash/restore", (RestoreTrashInput input, Workspace workspace, CancellationToken token) =>
            workspace.RestoreTrashAsync(input, token));
        api.MapGet("/builds/{id:guid}/downloads/{kind}", (Guid id, string kind, Workspace workspace) =>
            workspace.Download(id, kind) is { } download
                ? Results.File(download.Path, download.ContentType, download.Name, enableRangeProcessing: true)
                : Results.NotFound());
    }

    internal static void ConfigureBackupTransfer(HttpContext context)
    {
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            limit.MaxRequestBodySize = Workspace.MaxBackupBytes;
        context.Response.Headers.CacheControl = "no-store";
    }
}
