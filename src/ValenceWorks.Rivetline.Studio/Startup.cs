using System.Text.RegularExpressions;

namespace ValenceWorks.Rivetline.Studio;

internal sealed record StartupInput(bool Enabled, IReadOnlyList<StartupFeedInput>? Feeds = null,
    IReadOnlyList<StartupPackage>? Packages = null);
internal sealed record StartupFeedInput(Guid SourceId, string? CredentialVariable = null, string? Name = null,
    string? ServiceIndex = null);
internal sealed record StartupFeed(Guid Id, string Name, string ServiceIndex, string? CredentialVariable, bool Connected);
internal sealed record StartupPackage(Guid SourceId, string Id, string Version);
internal sealed record StartupProfile(IReadOnlyList<StartupFeed> Feeds, IReadOnlyList<StartupPackage> Packages);

internal sealed partial class Workspace
{
    private static readonly Regex CredentialVariable = new(@"\ARIVETLINE_FEED_[A-Z0-9_]{1,48}\z", RegexOptions.CultureInvariant);

    private StartupProfile? ResolveStartup(StartupInput input, StartupProfile? existing)
    {
        if (!input.Enabled)
            return null;
        if (input.Feeds is not { Count: > 0 } || input.Feeds.Any(feed => feed is null)
            || input.Feeds.Select(feed => feed.SourceId).Distinct().Count() != input.Feeds.Count)
            throw new ArgumentException("Choose at least one runtime feed and add each feed once.");

        var feeds = input.Feeds.Select(feed => ResolveStartupFeed(feed, existing)).ToArray();

        var variables = feeds.Select(feed => feed.CredentialVariable).OfType<string>().ToArray();
        if (feeds.Select(feed => feed.ServiceIndex).Distinct(StringComparer.Ordinal).Count() != feeds.Length ||
            variables.Distinct(StringComparer.Ordinal).Count() != variables.Length)
            throw new ArgumentException("Each runtime feed needs its own URL and credential variable.");

        var packages = input.Packages;
        if (packages is not { Count: > 0 } || packages.Any(package => package is null ||
            !feeds.Any(feed => feed.Id == package.SourceId)))
            throw new ArgumentException("Choose at least one startup package from the selected runtime feeds.");
        ValidatePackageSelection(packages.Select(package => new PackageSelection(package.Id, package.Version)).ToArray());
        foreach (var feed in feeds.Where(feed => feed.Connected && GetSource(feed.Id).Archived))
        {
            if (packages.Any(package => package.SourceId == feed.Id && !existing!.Packages.Any(saved =>
                saved.SourceId == feed.Id && SamePackage(new PackageSelection(saved.Id, saved.Version), new PackageSelection(package.Id, package.Version)))))
                throw new ArgumentException("Restore this runtime feed before selecting more startup packages from it.");
        }

        return new StartupProfile(feeds, packages);
    }

    private StartupFeed ResolveStartupFeed(StartupFeedInput feed, StartupProfile? existing)
    {
        var variable = feed.CredentialVariable?.Trim();
        if (string.IsNullOrEmpty(variable))
            variable = null;
        if (variable is not null && !CredentialVariable.IsMatch(variable))
            throw new ArgumentException("Enter a deployment variable name such as RIVETLINE_FEED_PRIVATE. Supply its value at deployment.");

        if (feed.ServiceIndex is not null || feed.Name is not null)
        {
            var name = Label(feed.Name, "runtime feed");
            var url = ValidateRemote(feed.ServiceIndex?.Trim(), 3, null);
            if (feed.SourceId == Guid.Empty || !url.StartsWith("https://", StringComparison.Ordinal))
                throw new ArgumentException("Enter an HTTPS NuGet v3 service index for the deployment feed.");
            return new StartupFeed(feed.SourceId, name, url, variable, Connected: false);
        }

        var source = GetSource(feed.SourceId);
        if (source.Archived && existing?.Feeds.FirstOrDefault(saved => saved.Connected && saved.Id == source.Id) is { } retained
            && retained.CredentialVariable == variable)
            return retained;
        if (source.Archived || source.Kind != FeedKind.NuGet || source.Protocol != 3 ||
            source.Location is null || !source.Location.StartsWith("https://", StringComparison.Ordinal))
            throw new ArgumentException("Choose active HTTPS NuGet v3 feeds for startup packages.");
        if (source.Authenticated && variable is null)
            throw new ArgumentException("Enter the deployment credential variable for the private runtime feed.");
        return new StartupFeed(source.Id, source.Name, source.Location, variable, Connected: true);
    }

    private static void ValidateStartup(BaseImageEntry image, StartupProfile startup, IEnumerable<string> baked, bool restoring = false)
    {
        if (!restoring && image.Reference == PreviousBaseImage)
            throw new ArgumentException(UpgradeStartupHost);
        if (image.Reference is not (BaseImage or PreviousBaseImage))
            throw new ArgumentException("Startup packages require the stock CShells Host supported by Studio.");
        var bakedIds = baked.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var duplicate = startup.Packages.FirstOrDefault(package => bakedIds.Contains(package.Id));
        if (duplicate is not null)
            throw new ArgumentException($"'{duplicate.Id}' is already baked. Remove it from startup packages to keep the image pin.");
    }

    private const string UpgradeStartupHost = "Select the CShells 0.0.36 host for startup packages or replay the original exported bundle.";

    private void CheckStartupHosts(Edition recipe)
    {
        foreach (var image in Images(recipe))
            if (image.Startup is not null && GetBase(image.BaseId).Reference != BaseImage)
                throw new ArgumentException(UpgradeStartupHost);
    }

    private static void StageStartup(string context, BaseImageEntry image, StartupProfile startup)
    {
        // A queue snapshot may have been accepted by an earlier worker.
        if (image.Reference != BaseImage)
            throw new DistributionBuildException(new DistributionBuildFailure(DistributionBuildPhase.BaseResolution,
                null, DistributionFailureCategory.Integrity, UpgradeStartupHost));
        Write(Path.Combine(context, "startup.json"), startup);
        File.AppendAllText(Path.Combine(context, "Dockerfile"), "\nCOPY startup.json /app/profile/startup.json\n");
    }
}
