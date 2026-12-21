using System.Text.Json;
using System.Text.RegularExpressions;

namespace ValenceWorks.Rivetline.Studio;

internal sealed record ManualImageInput(string Name, string Platform, bool HelloEnabled, Guid? BaseId, Guid? SourceId,
    IReadOnlyList<PackageSelection>? Packages, string? ShellsJson, Guid? DependencyReviewId, StartupInput? Startup,
    string? PreviousImageName = null);

internal sealed record ManualImage(string Name, string Platform, bool HelloEnabled, Guid BaseId, Guid SourceId,
    IReadOnlyList<PackageSelection>? Packages, string? ShellsJson, Guid? DependencyReviewId, StartupProfile? Startup)
{
    internal ManualImageInput Copy() => new(Name, Platform, HelloEnabled, BaseId, SourceId, Packages, ShellsJson,
        DependencyReviewId, Startup is { } startup ? new StartupInput(true, startup.Feeds.Select(feed =>
            new StartupFeedInput(feed.Id, feed.CredentialVariable, feed.Connected ? null : feed.Name,
                feed.Connected ? null : feed.ServiceIndex)).ToArray(), startup.Packages) : null);
}

internal sealed partial class Workspace
{
    // Keep the original fields as the first image so existing single-image files and snapshots need no migration.
    private static ManualImage[] Images(Edition recipe)
    {
        if (recipe.Composition is not null) return [];
        ManualImage[] images = [new(recipe.ImageName ?? TargetName(recipe.Name), recipe.Platform, recipe.HelloEnabled,
            recipe.BaseId, recipe.SourceId, recipe.Packages, recipe.ShellsJson, recipe.DependencyReviewId, recipe.Startup),
            .. recipe.AdditionalImages ?? []];
        CheckImageNames(images.Select(image => image?.Name));
        return images;
    }

    private static void CheckImageNames(IEnumerable<string?> names)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in names)
            if (name is null || !Regex.IsMatch(name, @"\A[a-z0-9][a-z0-9_-]{0,62}\z") || !seen.Add(name))
                throw new ArgumentException("Use a unique name for each image. Start with a lowercase letter or number and use up to 63 lowercase letters, numbers, hyphens or underscores.");
    }

    private Edition SaveManualImages(Guid id, string name, EditionInput input, Edition? current)
    {
        if (current?.ImageName is not null && input.AdditionalImages is null && (current.AdditionalImages is not null || input.ImageName is null))
            throw new ArgumentException("Reopen this recipe in a Studio version that supports named images before saving.");
        var previous = current is null ? [] : Images(current).ToDictionary(i => i.Name);
        var first = new ManualImageInput(input.ImageName ?? TargetName(name), input.Platform, input.HelloEnabled,
            input.BaseId, input.SourceId, input.Packages, input.ShellsJson, input.DependencyReviewId, input.Startup,
            input.PreviousImageName ?? (current is { ImageName: null } ? TargetName(current.Name) : null));
        ManualImageInput[] inputs = [first, .. input.AdditionalImages ?? []];
        CheckImageNames(inputs.Select(i => i?.Name));
        var validated = inputs.Select(image =>
        {
            // Match by the saved name, including when the first image was removed or renamed.
            previous.Remove(image.PreviousImageName ?? image.Name, out var existing);
            try { return ValidateManualImage(image, existing); }
            catch (Exception error) when (inputs.Length > 1 && error is ArgumentException or JsonException)
            {
                throw new ArgumentException($"Image '{image.Name}': {error.Message}", error);
            }
        }).ToArray();
        var primary = validated[0];
        return new Edition(id, name, primary.Platform, primary.HelloEnabled, primary.BaseId, primary.SourceId,
            primary.Packages, primary.ShellsJson, DependencyReviewId: primary.DependencyReviewId, Startup: primary.Startup,
            ImageName: inputs.Length > 1 ? primary.Name : input.ImageName,
            AdditionalImages: inputs.Length > 1 ? validated[1..] : null);
    }

    private ManualImage ValidateManualImage(ManualImageInput input, ManualImage? current)
    {
        var image = GetBase(input.BaseId ?? current?.BaseId ?? Guid.Empty);
        var source = GetSource(input.SourceId ?? current?.SourceId ?? Guid.Empty);
        if (!image.Platforms.Contains(input.Platform) || image.Archived && current?.BaseId != image.Id)
            throw new ArgumentException("Choose an available base image that supports the target platform.");
        if (source.Archived && current?.SourceId != source.Id)
            throw new ArgumentException("Choose an active package source.");
        var requested = input.Packages ?? (source.BuiltIn ? [SamplePackage] : []);
        ValidatePackageSelection(requested);
        var existing = current?.SourceId == source.Id ? current.Packages ?? (source.BuiltIn ? [SamplePackage] : []) : [];
        if (source.Archived && requested.Any(package => !existing.Any(candidate => SamePackage(candidate, package))))
            throw new ArgumentException("Restore this package source before selecting more packages from it.");
        if (source.Kind == FeedKind.Offline)
        {
            var available = Packages(source.Id);
            if (requested.Any(package => !available.Any(candidate => SamePackage(candidate, package))
                && !(PackageInTrash(source, package) && existing.Any(candidate => SamePackage(candidate, package)))))
                throw new ArgumentException("Choose package versions available in this upload source. Restore deleted versions to use them in new recipes.");
        }
        var shells = input.ShellsJson?.Trim();
        if (!string.IsNullOrEmpty(shells))
        {
            using var document = JsonDocument.Parse(shells);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                throw new ArgumentException("Shell settings must be a JSON object.");
        }
        var approval = input.DependencyReviewId ?? current?.DependencyReviewId;
        var review = approval is { } reviewId ? GetDependencyReview(reviewId) : null;
        if (review is not null && !ReviewMatches(review, image.Id, source.Id, input.Platform, requested))
            throw new ArgumentException("Review the dependencies again after changing the selected packages, source, base image, or platform.");
        if (review is not null)
            foreach (var reviewSource in review.Packages.Select(package => package.SourceId).Distinct())
                GetSource(reviewSource);
        var startup = input.Startup is null ? current?.Startup : ResolveStartup(input.Startup, current?.Startup);
        if (startup is not null)
            ValidateStartup(image, startup, review?.Packages.Select(package => package.Id) ?? requested.Select(package => package.Id));
        return new ManualImage(input.Name, input.Platform, input.HelloEnabled, image.Id, source.Id, requested,
            string.IsNullOrEmpty(shells) ? null : shells, approval, startup);
    }
}
