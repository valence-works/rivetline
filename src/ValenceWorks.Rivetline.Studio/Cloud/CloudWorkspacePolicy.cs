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
        if (!RequiresRegistryPull(reference) || HasRegistryPin(reference)) return;
        throw new ArgumentException(registryBases is null
            ? "Choose an operator-approved base or ask a workspace owner with registry access to build this image."
            : "Register the exact Linux AMD64 digest in Explore → Images or restore the base image from Trash.");
    }

    internal Edition HostedBuildEdition(Guid id)
    {
        var edition = GetEdition(id);
        if (edition.Archived)
            throw new ArgumentException("Restore this recipe before starting a build.");
        RequireBuildable(edition);
        var images = Images(edition);
        if (edition.Platform != "linux/amd64" || images.Any(image => image.Platform != "linux/amd64"))
            throw new ArgumentException("Studio Cloud Preview builds Linux AMD64 images.");
        if (edition.Composition is { } intent)
        {
            ValidateComposition(intent);
            return edition;
        }
        foreach (var image in images)
        {
            CheckHostedBase(GetBase(image.BaseId).Reference);
            var source = GetSource(image.SourceId);
            if (source.Kind == FeedKind.Folder && image.DependencyReviewId is null)
                throw new ArgumentException("Add the package archives to an upload source or restore an approved dependency review.");
            if (source.Kind == FeedKind.NuGet && image.DependencyReviewId is null)
                CheckHostedFeed(source.Location!);
        }
        return edition;
    }

    internal void RequireHostedProfile()
    {
        if (!PilotReady)
            throw new InvalidOperationException("The configured Cloud application profile or planner is missing.");
        CheckHostedProfile(FoundationRecipe);
    }

    private void CheckHostedProfile(DistributionRecipe recipe, ApplicationProfile? profile = null)
    {
        profile ??= App;
        if (recipe.ApplicationProfile is not null || recipe.Targets.Count == 0 || recipe.Targets.Count != profile.Targets.Count ||
            !profile.Targets.Keys.ToHashSet().SetEquals(recipe.Targets.Select(t => t.Name)))
            throw new ArgumentException("The hosted profile and recipe must describe the same images.");
        foreach (var target in recipe.Targets)
        {
            CheckHostedBase(target.BaseImage);
            if (target.Platform != "linux/amd64" || target.BaseLayout is not null || target.PackageFeed is null ||
                target.PackageInventory is null || target.Packages is not null || target.NuGetConfig is not null ||
                target.PackageSources is not null || target.Assembly is not null)
                throw new ArgumentException("Hosted profiles require pinned Linux AMD64 bases and baked package inventories.");
        }
    }

    internal async Task<HostedInput> StageHostedInputAsync(StudioBuild build, string? approval, string archive, CancellationToken token)
    {
        try
        {
            Dictionary<string, string>? contexts = null;
            if (build.Edition.Composition is not null)
                contexts = (await StageApprovedCompositionAsync(build, approval, token)).Contexts;
            else if (approval is not null)
                throw new ArgumentException("This recipe does not use a composition review.");

            var path = await PrepareAsync(build, new Progress<DistributionBuildProgress>(), token);
            var (recipe, hash) = DistributionFiles.ReadSnapshot<DistributionRecipe>(await File.ReadAllBytesAsync(path, token));
            if (contexts is not null) CheckHostedProfile(recipe);
            if (recipe.Targets.Any(t => RequiresRegistryPull(t.BaseImage)))
            {
                await StageRegistryBasesAsync(recipe, path, token);
                (recipe, hash) = DistributionFiles.ReadSnapshot<DistributionRecipe>(await File.ReadAllBytesAsync(path, token));
            }
            var expected = recipe.Targets.ToDictionary(t => t.Name, t => new HostedTarget(t.BaseImage, t.Platform,
                contexts?[t.Name], RequiresRegistryPull(t.BaseImage) ? t.BaseImage.Split('@')[1] : null));
            System.IO.Compression.ZipFile.CreateFromDirectory(Input(build.Id), archive, System.IO.Compression.CompressionLevel.NoCompression, false);
            return new(hash, expected);
        }
        finally
        {
            DistributionFiles.TryCleanup(() => Directory.Delete(BuildDirectory(build.Id), recursive: true));
        }
    }
}

internal sealed record HostedTarget(string BaseImage, string Platform, string? ContextSha256, string? BasePlatformDigest = null);
internal sealed record HostedInput(string RecipeSha256, Dictionary<string, HostedTarget> Targets);

internal sealed partial record StudioBuild
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public HostedInput? HostedInput { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ApplicationKey { get; init; }

    // Only the operator recovery script sets this. The immutable input and output keys keep the original build ID.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Guid? RecoveryJobId { get; init; }
}
