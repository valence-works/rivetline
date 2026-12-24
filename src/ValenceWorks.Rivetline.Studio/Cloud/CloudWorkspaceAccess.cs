using Azure.Security.KeyVault.Secrets;
using Microsoft.AspNetCore.DataProtection;

namespace ValenceWorks.Rivetline.Studio.Cloud;

internal sealed class CloudWorkspaceAccess(IConfiguration config, IDataProtectionProvider protection, RemoteNuGet remote,
    IServiceProvider services)
{
    internal static readonly object OwnerKey = new();
    internal static readonly object WorkspaceKey = new();
    internal static readonly object CatalogKey = new();
    private readonly string root = Path.GetFullPath(CloudAuthentication.Required(config, "Cloud:WorkspaceRoot"));

    internal Workspace Open(Guid workspaceId, string? catalog, bool owner = false, string? application = null,
        CatalogPackages? reviewPackages = null, ReviewTimings? timings = null)
    {
        var scope = Path.Combine(root, workspaceId.ToString("N"));
        var workspaceSettings = new ConfigurationManager();
        workspaceSettings.AddConfiguration(config);
        workspaceSettings.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["RIVETLINE_WORKSPACE"] = catalog ?? Path.Combine(scope, "catalog"),
            ["RIVETLINE_LOCAL_FEED_ROOT"] = Path.Combine(scope, "mounts")
        });
        if (config.GetValue<bool>("Cloud:ApplicationLibrary"))
        {
            var key = Workspace.SelectApplication(workspaceSettings, application);
            workspaceSettings.AddInMemoryCollection(new Dictionary<string, string?> { ["Cloud:ApplicationKey"] = key });
        }
        IFeedSecrets credentials = services.GetService<SecretClient>() is { } vault
            ? new VaultFeedSecrets(workspaceId, vault)
            : new FeedSecrets(Path.Combine(scope, "credentials"),
                protection.CreateProtector("Rivetline Studio Cloud workspace", workspaceId.ToString("N")));
        var connections = owner && CloudConnections.Enabled(config, workspaceId);
        var bases = connections && config.GetValue<bool>("Cloud:RegistryBases")
            ? new CloudConnections(workspaceId, services.GetRequiredService<Npgsql.NpgsqlDataSource>(), services) : null;
        return new Workspace(workspaceSettings, credentials, remote, registryBases: bases, reviewPackages: reviewPackages, timings: timings,
            recipeTemplates: services.GetRequiredService<RecipeTemplatePolicy>(), canManageTemplates: owner, connectionOwner: connections);
    }
}
