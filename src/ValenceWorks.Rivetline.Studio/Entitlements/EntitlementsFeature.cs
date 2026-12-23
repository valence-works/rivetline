using CShells.Features;

namespace ValenceWorks.Rivetline.Studio.Entitlements;

[ShellFeature("Studio.Entitlements")]
public sealed class EntitlementsFeature : IShellFeature
{
    public void ConfigureServices(IServiceCollection services) =>
        services.AddSingleton<IStudioEntitlements, PreviewEntitlements>();
}

// Usage belongs to the operation's transaction. The policy never counts or reserves usage itself.
internal interface IStudioEntitlements
{
    TimeSpan BuildWindow { get; }
    void RequireWorkspaceCapacity(long ownedWorkspaces);
    void RequireBuildCapacity(long activeBuilds, long buildsInWindow);
    void RequireCatalogCapacity(long archiveBytes);
}

internal sealed class PreviewEntitlements : IStudioEntitlements
{
    private const int WorkspaceLimit = 5;
    private const int ConcurrentBuildLimit = 1;
    private const int BuildLimit = 3;
    internal const long CatalogLimit = 2L * 1024 * 1024 * 1024;

    public TimeSpan BuildWindow => TimeSpan.FromHours(24);

    public void RequireWorkspaceCapacity(long ownedWorkspaces)
    {
        if (ownedWorkspaces >= WorkspaceLimit)
            throw new ArgumentException($"You can create up to {WorkspaceLimit} workspaces during Preview.");
    }

    public void RequireBuildCapacity(long activeBuilds, long buildsInWindow)
    {
        if (activeBuilds >= ConcurrentBuildLimit || buildsInWindow >= BuildLimit)
            throw new ArgumentException($"Preview allows {ConcurrentBuildLimit} active build and {BuildLimit} builds per workspace every {BuildWindow.TotalHours} hours.");
    }

    public void RequireCatalogCapacity(long archiveBytes)
    {
        if (archiveBytes > CatalogLimit)
            throw new IOException("The workspace has reached its storage limit.");
    }
}
