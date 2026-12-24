using System.Text.Json;
using System.Text.Json.Nodes;

namespace ValenceWorks.Rivetline.Studio;

internal sealed record UpgradeDestination(Guid Key, string Version);
internal sealed record SaveRecipeUpgrade(string Name, string Review);
internal sealed record UpgradeHost(string Id, string Label, string Image, string Platform,
    string[] Enabled, string[] Disabled, string[] Closure, PackageArchive[] Packages, string Context,
    string[] Settings, string[] Assets);
internal sealed record UpgradePlan(string Version, string? Preset, string[] Capabilities, string? Mapping, UpgradeHost[] Hosts);
internal sealed record RecipeUpgrade(string Review, string Name, UpgradePlan Before, UpgradePlan After);

internal sealed partial class Workspace
{
    internal UpgradeDestination[] UpgradeDestinations()
    {
        if (!IsCloudApplication || !canManageTemplates) return [];
        var source = active.Bundle!.Summary;
        return Applications().Where(item => !item.Archived && item.Summary.Id == source.Id &&
                Version.Parse(item.Summary.Version) > Version.Parse(source.Version))
            .OrderByDescending(item => Version.Parse(item.Summary.Version))
            .Select(item => new UpgradeDestination(item.Key, item.Summary.Version)).ToArray();
    }

    private Workspace UpgradeTarget(Guid target)
    {
        if (!UpgradeDestinations().Any(item => item.Key == target))
            throw new ArgumentException("Choose a newer installed version of the same application. Refresh to see available versions.");
        var settings = new ConfigurationManager();
        settings.AddConfiguration(config);
        settings.AddInMemoryCollection(new Dictionary<string, string?> { ["Cloud:ApplicationKey"] = target.ToString("D") });
        return new Workspace(settings, secrets, remote, recipeTemplates: recipeTemplates, canManageTemplates: canManageTemplates,
            registryBases: registryBases, connectionOwner: connectionOwner, reviewPackages: reviewPackages, timings: timings);
    }

    // A publisher can reuse the same reference ID for a different first capability.
    // The primary setting override is also positional. Never retarget either silently.
    internal static void CheckUpgradeReference(Composition source, (string Id, string Title) current,
        (string Id, string Title) proposed, FeatureSetting? setting, FeatureSetting? replacement)
    {
        if ((source.IncludeReference || source.SettingOverride.HasValue) && current != proposed)
            throw new ArgumentException($"Cannot safely match the primary capability “{current.Title}”. Choose another version or recreate the selection there.");
        if (source.SettingOverride.HasValue && (setting is null || replacement is null ||
            setting.Feature != replacement.Feature || setting.Name != replacement.Name))
            throw new ArgumentException("The overridden feature setting changed. Reset the override or configure it in a new recipe there.");
    }

    // Recipes store the full selection. Preserve overrides, replacing only the declaration pins.
    // Designer IDs may be positional, so a matching ID with a different name needs manual review.
    private Composition Rebind(Composition source, Workspace destination)
    {
        static T Match<T>(IEnumerable<T> items, string kind, string name, string version, Func<T, string> title, Func<T, string> revision)
        {
            var candidates = items.ToArray();
            if (candidates.Length != 1 || name != title(candidates[0]) ||
                Version.Parse(revision(candidates[0])) < Version.Parse(version))
                throw new ArgumentException($"Cannot safely match {kind} “{name}” in this version. Choose another version or recreate the selection there.");
            return candidates[0];
        }
        if (App.Primary != destination.App.Primary || !App.Targets.Keys.ToHashSet().SetEquals(destination.App.Targets.Keys))
            throw new ArgumentException("The image targets changed. Create a recipe in the new version and review its host assignments.");
        if (source.IncludeReference || source.SettingOverride.HasValue)
            CheckUpgradeReference(source, ReferenceCapability(), destination.ReferenceCapability(),
                ReferenceSetting()?.Deserialize<FeatureSetting>(Json), destination.ReferenceSetting()?.Deserialize<FeatureSetting>(Json));
        var preset = source.LocalPreset is { } key ? ExportPreset(key).Presets[^1] : null;
        var capabilities = destination.LocalCapabilities();
        return source with
        {
            Preset = destination.App.Preset,
            Approval = null,
            LocalPreset = preset is null ? null : Match(destination.Definitions().Where(p => p.Id == preset.Id),
                "preset", preset.Name, preset.Version, p => p.Name, p => p.Version).Key,
            Capabilities = source.Capabilities?.Select(c => Match(capabilities.Where(d => d.Id == c.Id),
                "capability", c.Title, c.Version, d => d.Title, d => d.Version)).ToArray(),
            HostMapping = source.HostMapping is not { } m ? null : Match(destination.LocalMappings().Where(d => d.Id == m.Id && d.Host == m.Host),
                "mapping", m.Name, m.Version, d => d.Name, d => d.Version)
        };
    }

    private UpgradePlan UpgradeSummary(Composition intent, CompositionReview review)
    {
        var hosts = review.Plan["targets"]!.AsArray().Select(t =>
        {
            var id = (string)t!["id"]!;
            var spec = TargetSpec(id);
            return new UpgradeHost(id, App.Targets[id], spec.BaseImage, spec.Platform,
                Names(t["enabled"]!), Names(t["disabled"]!), t["closure"]!.AsArray().Select(f => (string)f!["id"]!).ToArray(),
                t["packages"]!.Deserialize<PackageArchive[]>(Json)!, review.Contexts[id],
                t["settings"]!.AsArray().Select(e => $"{e!["feature"]}.{e["name"]} = {e["value"]}").ToArray(),
                t["assets"]!.AsArray().Select(e => $"{e!["packageId"]} → {e["destination"]} · {e["sha256"]}").ToArray());
        }).ToArray();
        var preset = intent.LocalPreset is { } key ? ExportPreset(key).Presets[^1] : null;
        return new(active.Bundle!.Summary.Version, preset is null ? App.Name : $"{preset.Name} · v{preset.Version}",
            [.. intent.IncludeReference ? new[] { ReferenceCapability().Title } : Array.Empty<string>(),
             .. (intent.Capabilities ?? []).Select(c => $"{c.Title} · v{c.Version}")],
            intent.HostMapping is { } mapping ? $"{mapping.Name} · v{mapping.Version}" : null, hosts);
    }

    private async Task<(Workspace Destination, Composition Intent, RecipeUpgrade Preview)> PlanUpgradeAsync(
        Guid id, Guid target, CancellationToken token)
    {
        var destination = UpgradeTarget(target);
        var recipe = GetEdition(id);
        if (recipe.Archived || recipe.Composition is not { } source)
            throw new ArgumentException("Open an active recipe created from an installed application.");
        var before = await ReviewCompositionAsync(source, token);
        var updated = Rebind(source, destination);
        var after = await destination.ReviewCompositionAsync(updated, token);
        var original = UpgradeSummary(source, before);
        var proposed = destination.UpgradeSummary(updated, after);
        var digest = Fingerprint(JsonSerializer.SerializeToUtf8Bytes(new
        {
            SelectedApplication, target, recipe, original, proposed, previous = before.Digest, next = after.Digest,
            from = active.Bundle!.Summary.Sha256, to = destination.active.Bundle!.Summary.Sha256
        }, Json));
        return (destination, updated, new(digest, recipe.Name, original, proposed));
    }

    internal async Task<RecipeUpgrade> ReviewUpgradeAsync(Guid id, Guid target, CancellationToken token) =>
        (await PlanUpgradeAsync(id, target, token)).Preview;

    internal async Task<Edition> SaveUpgradeAsync(Guid id, Guid target, SaveRecipeUpgrade request, CancellationToken token)
    {
        var (destination, intent, preview) = await PlanUpgradeAsync(id, target, token);
        if (request.Review != preview.Review)
            throw new ArgumentException("The recipe or its inputs changed. Compare the images again before saving.");
        token.ThrowIfCancellationRequested();
        return destination.Create(new EditionInput(request.Name, destination.CompositionPlatform(null), false, Composition: intent));
    }
}
