using System.Text.Json;
using System.Text.Json.Nodes;

namespace ValenceWorks.Rivetline.Studio;

internal sealed record BundlePresetDraft(string Id, string Version, string Name, string? Description,
    Guid? RecipeId, string? Pair, bool IncludeReference);
internal sealed record BundleContributionLabel(string Title, string? Description);
internal sealed record BundleDraft(string? Revision, string Id, string Name, string Version, string PresetName,
    string Description, Dictionary<string, string> Targets, string Capability, string DescriptionOfCapability,
    string Configuration, Dictionary<string, BundleContributionLabel> Labels, bool IncludeReadiness,
    string[] Pairs, string[] Presets, BundlePresetDraft[] NewPresets, string[] Library, HostTemplate[] Templates);
internal sealed record BundlePlan(ApplicationProfile Profile, ApplicationBundle Manifest, string[] Pairs);

internal sealed partial class Workspace
{
    internal object BundleAuthoring()
    {
        lock (edits)
        {
            if (!PilotReady) throw new ArgumentException("Choose a source folder or connect an application first.");
            var summary = active.Bundle?.Summary;
            var revision = AuthoringRevision();
            return new
            {
                revision,
                id = summary?.Id ?? App.Preset, name = summary?.Name ?? App.Name, version = summary?.Version,
                profile = Presentation(), pairs = HostPairs().Where(p => p.Registered).ToArray(),
                readinessVariables = App.Readiness?.Environment.Keys,
                includedLibrary = InstalledLibrary(),
                templates = TemplateEditor().Rows.Where(r => r.Source.Available && Portable(r.Source.Key)),
                presets = LocalPresets().Select(p => new { p.Key, p.Definition.Name, p.Definition.Description,
                    p.Definition.Parent, pair = p.Composition.HostPair }),
                recipes = BundleRecipes().Select(r => new { r.Id, r.Name, pair = r.Composition!.HostPair }),
                capabilities = LocalCapabilities().Select(c => new { c.Key, c.Title }),
                contributions = Contributions().Select(c => new { c.Key, c.Title,
                    available = c.Mapping is { ReviewId: null, GraphSha256: null } }),
                mappings = LocalMappings().Select(m => new { m.Key, title = m.Name })
            };
        }
    }

    private string[] InstalledLibrary() => active.Bundle is null ? [] :
    [
        .. ReadDirectory<LocalCapability>(Path.Combine(ApplicationDirectory, "capabilities")).Select(c => "capability:" + c.Key),
        .. ReadDirectory<LocalContribution>(Path.Combine(ApplicationDirectory, "contributions")).Select(c => "contribution:" + c.Key),
        .. ReadDirectory<LocalHostMapping>(Path.Combine(ApplicationDirectory, "host-mappings")).Select(m => "mapping:" + m.Key)
    ];

    private static bool Portable(string key) => key.StartsWith("preset:", StringComparison.Ordinal) ||
        key.StartsWith("pair:", StringComparison.Ordinal);

    private IEnumerable<Edition> BundleRecipes() => Editions().Where(r => !r.Archived && r.Composition?.Preset == App.Preset);
    private string AuthoringRevision() => Fingerprint(JsonSerializer.SerializeToUtf8Bytes(new
    {
        App, planner = PlannerRevision, pairs = HostPairs(), presets = Definitions(), recipes = BundleRecipes(),
        capabilities = LocalCapabilities(), contributions = Contributions(), mappings = LocalMappings(),
        templates = TemplateEditor().Revision
    }));

    // Resolve the selection from trusted workspace records. Never accept browser-supplied paths, approvals or package pins.
    private BundlePlan PlanBundle(BundleDraft draft, bool fromFolder)
    {
        lock (edits)
        {
            if (draft is not { Pairs.Length: <= 16, Presets.Length: <= 32, NewPresets.Length: <= 32,
                Templates.Length: > 0 and <= 100, Library.Length: <= 448 } || !PilotReady)
                throw new ArgumentException("Choose a complete application and at least one recipe template.");
            if (!fromFolder && draft.Revision != AuthoringRevision())
                throw new ArgumentException("The source changed. Reopen Create bundle to review the current inputs.");
            CheckIdentity(draft.Id, draft.Version);
            TemplateChoice.ValidateText(draft.Name, null);
            TemplateChoice.ValidateText(draft.PresetName, draft.Description);
            TemplateChoice.ValidateText(draft.Capability, draft.DescriptionOfCapability);
            if (string.IsNullOrWhiteSpace(draft.Name) || string.IsNullOrWhiteSpace(draft.PresetName) ||
                string.IsNullOrWhiteSpace(draft.Capability) || !App.Targets.Keys.ToHashSet().SetEquals(draft.Targets.Keys))
                throw new ArgumentException("Name the application, baseline preset, capability and all targets.");
            foreach (var name in draft.Targets.Values) Label(name, "target");
            TemplateChoice.ValidateText(null, draft.Configuration);
            var labels = App.Labels.DeepClone().AsObject();
            foreach (var (key, label) in draft.Labels)
            {
                if (labels[key] is not JsonObject original || string.IsNullOrWhiteSpace(label.Title))
                    throw new ArgumentException("Choose a title for each application contribution.");
                TemplateChoice.ValidateText(label.Title, label.Description);
                original["title"] = label.Title;
                original["description"] = label.Description;
            }
            var profile = App with
            {
                Name = draft.PresetName, Description = draft.Description, Targets = draft.Targets,
                Capability = draft.Capability, DescriptionOfCapability = draft.DescriptionOfCapability,
                Configuration = draft.Configuration, Labels = labels, Readiness = draft.IncludeReadiness ? App.Readiness : null
            };

            var pairs = draft.Pairs.ToHashSet();
            var known = HostPairs().Where(p => fromFolder || p.Registered).Select(p => p.Id);
            if (pairs.Except(known).Any()) throw new ArgumentException("Choose a registered host pair.");
            var catalog = Definitions().ToDictionary(p => p.Key);
            var presets = new Dictionary<string, SavePreset>();
            var library = draft.Library.ToHashSet();

            void AddPreset(SavePreset value)
            {
                var current = value.Composition;
                if (current.HostPair is { } pair && !pairs.Contains(pair))
                    throw new ArgumentException($"Include the host pair {pair} required by {value.Name}.");
                foreach (var c in current.Capabilities ?? []) library.Add("capability:" + c.Key);
                if (current.HostMapping is { } m) library.Add("mapping:" + m.Key);
                if (!presets.TryAdd(value.Id + "@" + value.Version, value))
                    throw new ArgumentException("Choose a unique ID and version for each new preset.");
            }

            void IncludeChain(string key)
            {
                foreach (var layer in Lineage(key, catalog))
                {
                    if (presets.ContainsKey(layer.Key)) continue;
                    if (layer.PilotSha256 != PilotPin(layer.HostPair))
                        throw new ArgumentException($"Restore the pinned host inputs for {layer.Name}.");
                    var resolved = ResolvePreset(layer.Key, catalog).Composition;
                    AddPreset(new(layer.Id, layer.Version, layer.Name, layer.Description,
                        resolved with { LocalPreset = layer.Parent }));
                }
            }

            foreach (var key in draft.Presets) IncludeChain(key);
            foreach (var extra in draft.NewPresets)
            {
                CheckIdentity(extra.Id, extra.Version);
                if (catalog.ContainsKey(extra.Id + "@" + extra.Version))
                    throw new ArgumentException($"The preset version for {extra.Name} already exists. Choose a new version.");
                var intent = extra.RecipeId is { } id
                    ? BundleRecipes().SingleOrDefault(r => r.Id == id)?.Composition ??
                        throw new ArgumentException("Choose an available application recipe.")
                    : new Composition(App.Preset, extra.IncludeReference, HostPair: extra.Pair);
                if (intent.LocalPreset is { } parent) IncludeChain(parent);
                AddPreset(new(extra.Id, extra.Version, extra.Name, extra.Description, intent with { Approval = null }));
            }
            if (presets.Count > 32) throw new ArgumentException("Include up to 32 presets including parent versions.");
            RecipeTemplatePolicy.ValidateItems(draft.Templates);
            foreach (var t in draft.Templates)
                if (t.Preset is { } key ? key != App.Preset && !presets.ContainsKey(key) : t.Pair is null || !pairs.Contains(t.Pair))
                    throw new ArgumentException("Choose an included preset or host pair for each template.");
            var manifest = new ApplicationBundle("rivetline/application-1", draft.Id, draft.Version, draft.Name, PlannerRevision!,
                draft.Templates, presets.Values.ToArray(), [], SelectLibrary(library));
            return new(profile, manifest, [.. pairs.Order(StringComparer.Ordinal)]);
        }
    }

    private BundleLibrary? SelectLibrary(HashSet<string> selection)
    {
        if (selection.Count == 0) return null;
        var caps = LocalCapabilities().Where(c => selection.Remove("capability:" + c.Key)).ToArray();
        var mappings = LocalMappings().Where(m => selection.Remove("mapping:" + m.Key)).ToArray();
        var local = Contributions().ToDictionary(c => c.Key);
        var ordered = new Dictionary<string, LocalContribution>();
        var visiting = new HashSet<string>();
        void Include(LocalContribution item)
        {
            if (ordered.ContainsKey(item.Key)) return;
            if (item.Mapping is not { ReviewId: null, GraphSha256: null })
                throw new ArgumentException($"{item.Title} needs a host mapping with packaged inputs. Workspace feed reviews cannot be exported.");
            if (!visiting.Add(item.Key)) throw new ArgumentException("The contribution requirements are cyclic.");
            foreach (var dependency in item.Requires)
                if (local.TryGetValue(dependency, out var other)) Include(other);
            visiting.Remove(item.Key);
            ordered.Add(item.Key, item);
        }
        foreach (var item in local.Values)
            if (selection.Remove("contribution:" + item.Key)) Include(item);
        foreach (var c in caps)
            foreach (var item in ResolveContributions(c.Contributions) ?? []) Include(item);
        if (selection.Count > 0) throw new ArgumentException("A selected library item is no longer available.");
        return new(ordered.Values.ToArray(), caps, mappings);
    }
}
