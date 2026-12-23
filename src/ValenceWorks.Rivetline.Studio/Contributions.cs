using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace ValenceWorks.Rivetline.Studio;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record LocalContribution(string Id, string Version, string Title, string? Description, string[] Requires,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] HostBinding? Mapping = null)
{
    [JsonIgnore] public string Key => Id + "@" + Version;
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record HostBinding(string Host, string[] Features, string[] Packages, FeatureSetting[] Settings,
    string[] AssemblyPackages, Guid? ReviewId = null, string? GraphSha256 = null, string? PilotSha256 = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record FeatureSetting(string Feature, string Name, bool Value);

internal sealed partial class Workspace
{
    private string ContributionFolder => Path.Combine(applicationRoot, "contributions");
    private string ContributionPath(LocalContribution item) => Path.Combine(ContributionFolder, item.Key + ".json");

    internal LocalContribution[] Contributions()
    {
        lock (edits)
            return ApplicationDefinitions<LocalContribution>(ContributionFolder).OrderBy(c => c.Title, StringComparer.OrdinalIgnoreCase)
                .ThenByDescending(c => Version.Parse(c.Version)).ToArray();
    }

    private static void CheckContribution(LocalContribution item)
    {
        if (item is null) throw new ArgumentException("Missing contribution.");
        CheckIdentity(item.Id, item.Version);
        static bool Invalid(string[] values) => values is null || values.Any(s => string.IsNullOrWhiteSpace(s) || s.Length > 200)
            || values.Distinct().Count() != values.Length;
        if (Label(item.Title, "contribution") != item.Title || item.Description?.Length > 500 ||
            Invalid(item.Requires) || item.Requires.Contains(item.Key))
            throw new ArgumentException("Check the contribution name, description and requirements.");
        if (item.Mapping is not { } m) return;
        if (string.IsNullOrWhiteSpace(m.Host) || Invalid(m.Features) || Invalid(m.Packages) || Invalid(m.AssemblyPackages) ||
            m.Settings is null || m.Settings.Any(s => s is null || string.IsNullOrWhiteSpace(s.Feature) || string.IsNullOrWhiteSpace(s.Name)) ||
            m.Settings.DistinctBy(s => (s.Feature, s.Name)).Count() != m.Settings.Length ||
            m.Features.Length + m.Packages.Length + m.Settings.Length + m.AssemblyPackages.Length == 0)
            throw new ArgumentException("Select native features, packages or settings for this mapping.");
    }

    private void MergeContributions(IEnumerable<LocalContribution> incoming, Action<LocalContribution> add)
    {
        var existing = Contributions().ToDictionary(c => c.Key);
        foreach (var item in incoming)
        {
            CheckContribution(item);
            if (existing.TryAdd(item.Key, item)) add(item);
            else if (!SameBackupRecord(existing[item.Key], item))
                throw new ArgumentException($"Contribution {item.Key} already exists with different contents.");
        }
    }

    // Package and host details stay outside the portable catalog. Pin the transitive
    // declaration and mapping snapshots so editing a catalog cannot change a recipe.
    private LocalContribution[]? ResolveContributions(string[] ids, LocalContribution[]? drafts = null)
    {
        var local = Contributions().ToDictionary(c => c.Key);
        foreach (var draft in drafts ?? []) local[draft.Key] = draft;
        var builtin = PilotDocument("catalog")["contributions"]!.AsArray().Select(c => (string)c!["id"]!).ToHashSet();
        var result = new Dictionary<string, LocalContribution>();
        var pending = new Queue<string>(ids);
        while (pending.TryDequeue(out var key))
        {
            if (builtin.Contains(key) || result.ContainsKey(key)) continue;
            if (!local.TryGetValue(key, out var item)) throw new ArgumentException($"Unknown contribution {key}.");
            if (item.Mapping is null) throw new ArgumentException($"Map {item.Title} to the application first.");
            result.Add(key, item);
            foreach (var dependency in item.Requires) pending.Enqueue(dependency);
        }
        return result.Count == 0 ? null : result.Values.OrderBy(c => c.Key, StringComparer.Ordinal).ToArray();
    }

    private void CheckNewMapping(HostBinding mapping)
    {
        // Old Designer bundles can replay their existing library, but cannot infer new package closures.
        if (App.PrimaryTarget is null || App.PackageDependencies is not null) return;
        var host = PilotDocument("inventory")["hosts"]!.AsArray().SingleOrDefault(h => (string?)h!["id"] == mapping.Host)
            ?? throw new ArgumentException("Choose a host from this application.");
        var optional = host["available"]!.AsArray().Select(p => (string)p!["id"]!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var owners = host["features"]!.AsArray().Where(f => mapping.Features.Contains((string)f!["id"]!))
            .Select(f => (string?)f!["packageId"]).OfType<string>();
        if (optional.Overlaps(mapping.Packages.Concat(mapping.AssemblyPackages).Concat(owners)))
            throw new ArgumentException("This application predates saved package dependencies. Discover the packages again in the Designer and export a new bundle.");
    }

    internal async Task<object> ContributionAsync(LocalContribution input, bool save, CancellationToken token, bool installingBundle = false)
    {
        var item = input with { Title = Label(input.Title, "contribution"), Description = input.Description?.Trim() };
        CheckContribution(item);
        JsonNode? plan = null;
        if (item.Mapping is { } mapping)
        {
            if (!installingBundle) CheckNewMapping(mapping);
            if (mapping.PilotSha256 is not null && mapping.PilotSha256 != PilotPin())
                throw new ArgumentException("This mapping requires a different host revision.");
            item = item with { Mapping = mapping with { PilotSha256 = PilotPin() } };
            var cap = new LocalCapability("local.preview", "1.0.0", item.Title, [item.Key], PilotPin(),
                ResolveContributions([item.Key], [item]));
            var folder = Directory.CreateTempSubdirectory("rivetline-contribution-");
            try
            {
                var result = await PlanCompositionAsync(new Composition(App.Preset, false, Capabilities: [cap]), folder.FullName, token);
                plan = result.Plan;
            }
            finally { DistributionFiles.TryCleanup(() => folder.Delete(true)); }
        }
        else
        {
            var known = Contributions().Select(c => c.Key)
                .Concat(PilotDocument("catalog")["contributions"]!.AsArray().Select(c => (string)c!["id"]!));
            if (item.Requires.Except(known).Any()) throw new ArgumentException("Choose existing contribution requirements.");
        }
        if (save)
        {
            lock (edits)
            {
                var file = ContributionPath(item);
                if (active.Bundle is not null && File.Exists(Path.Combine(ApplicationDirectory, "contributions", item.Key + ".json")))
                    throw new ArgumentException("This contribution belongs to the installed application. Choose another version.");
                if (File.Exists(file))
                {
                    var previous = Read<LocalContribution>(file);
                    if (item.Mapping is null || previous.Mapping is not null || !SameBackupRecord(previous, item with { Mapping = null }))
                        throw new ArgumentException("This contribution version already exists. Use a new version.");
                }
                Write(file, item);
            }
        }
        return new { definition = item, plan };
    }

    private JsonNode PilotDocument(string name, string? pair = null) => JsonNode.Parse(File.ReadAllBytes(Path.Combine(pair ?? pilot, name + ".json")))!;

    private static IEnumerable<LocalContribution> Entries(Composition intent) =>
        (intent.Capabilities ?? []).SelectMany(c => c.Definitions ?? []);

    private async Task AddContributionsAsync(Composition intent, JsonNode catalog, JsonNode mappings, JsonNode inventory, JsonNode baseline, CancellationToken token)
    {
        var checkedTargets = new HashSet<string>();
        foreach (var group in Entries(intent).GroupBy(c => c.Key).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var item = group.First();
            CheckContribution(item);
            if (group.Any(c => !SameBackupRecord(c, item))) throw new ArgumentException($"Conflicting definitions for {item.Key}.");
            var m = item.Mapping;
            if (m is null || m.PilotSha256 != PilotPin())
                throw new ArgumentException($"No compatible mapping for {item.Key}.");
            var matches = baseline["targets"]!.AsArray().Where(t => (string?)t!["host"] == m.Host).ToArray();
            if (matches.Length != 1)
                throw new ArgumentException($"Expected one application target for host {m.Host}.");
            var target = (string)matches[0]!["id"]!;
            var host = inventory["hosts"]!.AsArray().Single(h => (string?)h!["id"] == m.Host)!;
            var options = TargetOptions(target);
            if (m.AssemblyPackages.Length > 0 && (options is not null || App.PrimaryTarget is not null))
                throw new ArgumentException($"Separate assembly assets are unavailable for {target}.");
            if (options is not null && checkedTargets.Add(target))
            {
                // A custom secondary mapping must still pass whole-host discovery,
                // including checks for duplicate providers outside the final plan.
                if (reviewPackages is not null && IsCloudApplication)
                {
                    var (_, _, feed, staged) = DiscoveryInputs(target);
                    await reviewPackages.EnsureAsync(pilot, staged.Select(package => (feed, package)), token);
                }
                Discovery(null, target);
            }
            catalog["contributions"]!.AsArray().Add(JsonSerializer.SerializeToNode(new { id = item.Key, revision = item.Version, requires = item.Requires }));
            var packages = NativePackages(m, host);
            var assets = new JsonArray();
            foreach (var id in m.AssemblyPackages)
            {
                var package = packages.SingleOrDefault(p => p.Id == id)
                    ?? throw new ArgumentException($"Select the package that supplies {id}.");
                assets.Add(AssemblyAsset(package, ArchivePath(package, [item])));
            }
            mappings["rules"]!.AsArray().Add(new JsonObject
            {
                ["contribution"] = item.Key, ["target"] = target, ["host"] = m.Host,
                ["packages"] = JsonSerializer.SerializeToNode(packages, Json),
                ["features"] = JsonSerializer.SerializeToNode(m.Features),
                ["settings"] = JsonSerializer.SerializeToNode(m.Settings, Json), ["assets"] = assets
            });
        }
    }
}
