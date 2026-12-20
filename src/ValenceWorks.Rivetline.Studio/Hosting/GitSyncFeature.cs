using CShells.Features;

namespace ValenceWorks.Rivetline.Studio.Hosting;

[ShellFeature("Studio.GitSync", DependsOn = [typeof(WorkerFeature)])]
public sealed class GitSyncFeature : IWorkerFeature
{
    public void ConfigureServices(IServiceCollection services)
    {
        services.AddSingleton<GitRecipes>();
    }

    public void MapEndpoints(RouteGroupBuilder api)
    {
        api.MapGet("/git-repositories/builds/{buildId:guid}", (Guid buildId, Workspace workspace) =>
            workspace.ReadGitBuildRecipe(buildId));
        MapGit(api);
    }

    internal static void MapGit(RouteGroupBuilder api)
    {
        api.MapGet("/git-repositories", (GitRecipes git) => git.GitLinks());
        api.MapPost("/git-repositories", (GitLinkInput input, GitRecipes git, CancellationToken token) =>
            git.LinkGitAsync(input, token));
        api.MapPost("/git-repositories/{id:guid}/unlink", (Guid id, GitRecipes git) =>
        {
            git.UnlinkGit(id);
            return Results.Ok(new { unlinked = true });
        });
        api.MapGet("/git-repositories/{id:guid}/recipes", (Guid id, GitRecipes git, CancellationToken token) =>
            git.ReadGitFolderAsync(id, token));
        api.MapGet("/git-repositories/{id:guid}/recipe", (Guid id, string path, GitRecipes git, CancellationToken token) =>
            git.ReadGitRecipeAsync(id, path, token));
        api.MapPost("/git-repositories/{id:guid}/recipe", async (Guid id, GitRecipeChange change, GitRecipes git, CancellationToken token) =>
        {
            try { return Results.Ok(await git.PushGitRecipeAsync(id, change, token)); }
            catch (GitBranchChangedException error) { return Results.Conflict(new { error = error.Message }); }
        });
    }
}
