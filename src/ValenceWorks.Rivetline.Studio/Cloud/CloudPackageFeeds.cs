using System.Text.RegularExpressions;

namespace ValenceWorks.Rivetline.Studio;

// Only providers that control their own v3 service index and resource URLs belong
// here. An arbitrary HTTPS endpoint can delegate downloads to other destinations.
internal static class ManagedFeed
{
    private const string Name = @"[A-Za-z0-9][A-Za-z0-9._-]{0,127}";
    private const string Project = @"[A-Za-z0-9](?:[A-Za-z0-9._-]|%20){0,127}";
    private static readonly Regex Index = new(
        @"\Ahttps://(?:pkgs\.dev\.azure\.com/" + Name + "/(?:" + Project + "/)?_packaging/" + Name +
        @"(?:@[A-Za-z0-9_-]+)?/nuget/v3|f\.feedz\.io/" + Name + "/" + Name +
        @"/nuget|nuget\.pkg\.github\.com/[A-Za-z0-9][A-Za-z0-9-]{0,38})/index\.json\z",
        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    internal static bool Supports(string location) => Index.IsMatch(location);
}

internal sealed partial class Workspace
{
    private bool PrivateFeeds => hostedWorkspace && connectionOwner && config.GetValue<bool>("Cloud:PrivateFeeds");

    private void CheckHostedFeed(PackageSourceEntry source)
    {
        if (!hostedWorkspace) return;
        if (source.Archived)
            throw new FeedConnectionException("Restore this package source from Trash before using it.");
        if (source.Location is not { } location || !location.StartsWith("https://", StringComparison.Ordinal))
            throw new FeedConnectionException("Use an HTTPS NuGet service index.");
        if (source.Authenticated && !canManageTemplates)
            throw new FeedConnectionException("Only a workspace owner can connect or use a private feed.");
        if (approvedFeedEndpoints.Contains(location)) return;
        if (!PrivateFeeds)
            throw new FeedConnectionException("Choose an approved feed or ask a workspace owner with private feed access.");
        if (source.Protocol != 3 || !ManagedFeed.Supports(location))
            throw new FeedConnectionException("Use a NuGet v3 index from Azure Artifacts, Feedz or GitHub Packages.");
        if (!source.Authenticated)
            throw new FeedConnectionException("Provide a username and a read token for this private feed.");
    }

    private FeedCredentials BindCredentials(PackageSourceEntry source, FeedCredentials input) =>
        input with { BoundFeed = hostedWorkspace ? source.Location : null };

    internal void DisconnectFeed(Guid id)
    {
        var source = GetSource(id);
        if (!hostedWorkspace || !canManageTemplates || source.Kind != FeedKind.NuGet || !source.Authenticated)
            throw new FeedConnectionException("Choose a private NuGet feed you manage.");
        if (secrets.Exists(id)) secrets.Remove(id);
        // Keep Authenticated true. Disconnection must never fall back to anonymous access.
    }
}
