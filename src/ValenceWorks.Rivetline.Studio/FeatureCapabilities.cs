using System.Text.Json;
using System.Text.Json.Serialization;

namespace ValenceWorks.Rivetline.Studio;

// Drafts describe edits to the suggestions. Package ownership, target and graph pins come from the worker.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record FeatureDraft(string Feature, string Id, string Title, string? Description,
    bool IncludeAssembly = false, Dictionary<string, bool>? Settings = null, string? Target = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record FeatureSelection(string Id, string Version, string Title, string[] Existing, FeatureDraft[] Drafts,
    Guid? ReviewId = null, string? GraphSha256 = null, string? Digest = null);

internal sealed partial class Workspace
{
    internal async Task<object> FeatureCapabilityAsync(FeatureSelection selection, bool save, CancellationToken token)
    {
        if (selection.Existing is null || selection.Drafts is null ||
            selection.Existing.Length + selection.Drafts.Length is < 1 or > 128 ||
            selection.Drafts.Any(d => d is null || string.IsNullOrWhiteSpace(d.Feature)) ||
            selection.Drafts.DistinctBy(d => (d.Target ?? App.Primary, d.Feature)).Count() != selection.Drafts.Length)
            throw new ArgumentException("Choose up to 128 distinct features or existing contributions.");
        CheckIdentity(selection.Id, selection.Version);
        var pin = PilotPin();
        var targets = selection.Drafts.Select(d => d.Target ?? App.Primary).Distinct();
        if (selection.ReviewId.HasValue) targets = targets.Append(App.Primary).Distinct();
        var inventories = targets.ToDictionary(id => id, id => Discovery(id == App.Primary ? selection.ReviewId : null, id));
        if (selection.GraphSha256 != inventories.GetValueOrDefault(App.Primary)?.GraphSha256)
            throw new ArgumentException("The selected package graph changed. Review the packages again.");
        var graphs = inventories.ToDictionary(pair => pair.Key,
            pair => FeatureDependencies.FromInventory(App.Targets[pair.Key], pair.Value.Features));
        var drafts = selection.Drafts.Select(draft =>
        {
            var inventory = inventories[draft.Target ?? App.Primary];
            var feature = inventory.Features.SingleOrDefault(f => (string?)f!["id"] == draft.Feature)
                ?? throw new ArgumentException($"Feature {draft.Feature} is unavailable on this host.");
            var owner = inventory.Packages.SingleOrDefault(p => p.Package.Id == (string?)feature["packageId"])
                ?? throw new ArgumentException($"No package provides {draft.Feature} on this host.");
            if (draft.IncludeAssembly && (!owner.HasAssembly || owner.Included))
                throw new ArgumentException($"No additional assembly is available for {draft.Feature}.");
            var settings = (draft.Settings ?? []).OrderBy(s => s.Key, StringComparer.Ordinal)
                .Select(s => new FeatureSetting(draft.Feature, s.Key, s.Value)).ToArray();
            if (settings.Select(s => s.Name).Except(Names(feature["publicBooleanSettings"]!)).Any())
                throw new ArgumentException($"Choose public Boolean settings for {draft.Feature}.");
            var providers = graphs[draft.Target ?? App.Primary].Owners([draft.Feature]);
            var needsReview = inventory.Packages.Any(p => !p.Staged && providers.Contains(p.Package.Id));
            var binding = new HostBinding(inventory.Host, [draft.Feature],
                owner.Staged && !owner.Included ? [owner.Package.Id] : [], settings,
                draft.IncludeAssembly ? [owner.Package.Id] : [], needsReview ? inventory.ReviewId : null,
                needsReview ? inventory.GraphSha256 : null, pin);
            var item = new LocalContribution(draft.Id, selection.Version, Label(draft.Title, "contribution"),
                draft.Description?.Trim(), [], binding);
            CheckContribution(item);
            CheckNewMapping(binding);
            return item;
        }).ToArray();

        var capability = new LocalCapability(selection.Id, selection.Version, selection.Title,
            [.. selection.Existing, .. drafts.Select(c => c.Key)], pin);
        var preview = await PreviewCapabilityAsync(capability, token, drafts: drafts);
        var digest = Fingerprint(JsonSerializer.SerializeToUtf8Bytes(new { preview.Definition, preview.Plan }, Json));
        if (save && digest != selection.Digest)
            throw new ArgumentException("The proposed capability or host plan changed. Review it again before saving.");

        // Check all conflicts before publishing any file. The same journal protects catalog and preset imports.
        CommitDeclarations([], [preview.Definition], token, preview: !save);
        return new { preview.Definition, preview.Plan, preview.MatchesReference, digest };
    }
}
