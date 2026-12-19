namespace ValenceWorks.Rivetline.Studio;

internal sealed partial class Workspace
{
    private readonly bool hostedWorkspace = config.GetValue("Cloud:Enabled", false);
    private readonly HashSet<string> approvedFeedEndpoints = config.GetSection("Cloud:ApprovedFeedEndpoints")
        .Get<string[]>()?.ToHashSet(StringComparer.Ordinal) ?? [];
    private readonly HashSet<string> approvedImages = config.GetSection("Cloud:ApprovedBaseImages")
        .Get<string[]>()?.ToHashSet(StringComparer.Ordinal) ?? [];

    private void CheckHostedFeed(string location)
    {
        if (hostedWorkspace && (!location.StartsWith("https://", StringComparison.Ordinal) ||
            !approvedFeedEndpoints.Contains(location)))
            throw new FeedConnectionException("Choose a NuGet service index approved for Rivetline Studio Cloud.");
    }

    private void CheckHostedBase(string reference)
    {
        if (hostedWorkspace && reference != BaseImage && !approvedImages.Contains(reference))
            throw new ArgumentException("Choose a base image approved for Rivetline Studio Cloud.");
    }

    internal Edition HostedBuildEdition(Guid id)
    {
        var edition = GetEdition(id);
        if (edition.Composition is not null)
            throw new ArgumentException("Application profiles require a local worker.");
        if (edition.Archived)
            throw new ArgumentException("Restore this recipe before starting a build.");
        if (edition.Platform != "linux/amd64")
            throw new ArgumentException("Studio Cloud Preview builds Linux AMD64 images.");
        CheckHostedBase(GetBase(edition.BaseId).Reference);
        var source = GetSource(edition.SourceId);
        if (source.Kind == FeedKind.Folder && edition.DependencyReviewId is null)
            throw new ArgumentException("Add the package archives to an upload source or restore an approved dependency review.");
        if (source.Kind == FeedKind.NuGet && edition.DependencyReviewId is null)
            CheckHostedFeed(source.Location!);
        return edition;
    }
}
