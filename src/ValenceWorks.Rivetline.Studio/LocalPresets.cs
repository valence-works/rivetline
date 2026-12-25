using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace ValenceWorks.Rivetline.Studio;

internal sealed record SavePreset(string Id, string Version, string Name, string? Description, Composition Composition);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record LocalPreset(string Id, string Version, string Name, string? Description, string PilotSha256,
    string? Parent, bool? IncludeReference, string? Package, string? SettingOverride, SortedDictionary<string, bool?> Features,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] LocalCapability[]? Capabilities = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] LocalHostMapping? HostMapping = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool ResetHostMapping = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? HostPair = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Integrations? Integrations = null)
{
    [JsonIgnore] public string Key => Id + "@" + Version;
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record PresetBundle(string Schema, LocalPreset[] Presets);
internal sealed record PresetEntry(string Key, LocalPreset Definition, Composition Composition);

internal sealed partial class Workspace
{
    private const string PresetSchema = "rivetline/local-preset-1";
    private string PresetFolder => Path.Combine(applicationRoot, "presets");
    private string PresetPath(LocalPreset preset) => Path.Combine(PresetFolder, preset.Key + ".json");
    private LocalPreset[] Definitions() => ReadDirectory<LocalPreset>(PresetFolder)
        .Concat(active.Bundle?.Presets ?? []).ToArray();

    // The pinned intents reference the exact host, inventory, catalog and mapping documents.
    private string PilotPin(string? pair = null)
    {
        if (!PilotReady) throw new ArgumentException("Set up the application profile to use local presets.");
        if (pair is not null)
        {
            var registered = ReadHostPair(pair);
            if (!registered.Registered) throw new ArgumentException("Register the required host pair before using this preset.");
            return registered.Fingerprint;
        }
        // Preserve the v1 pin exactly for profiles without additional writable targets.
        var conventions = App.AdditionalTargets is { Count: > 0 } targets
            ? JsonSerializer.SerializeToUtf8Bytes(targets.OrderBy(t => t.Key, StringComparer.Ordinal), Json) : Array.Empty<byte>();
        if (App.PrimaryTarget is not null)
            conventions = [.. JsonSerializer.SerializeToUtf8Bytes(App.PrimaryTarget, Json), .. conventions];
        if (App.PackageDependencies is not null)
            conventions = [.. conventions, .. JsonSerializer.SerializeToUtf8Bytes(App.PackageDependencies, Json)];
        if (App.Integration is not null)
            conventions = [.. conventions, .. JsonSerializer.SerializeToUtf8Bytes(App.Integration, Json)];
        return Fingerprint([.. conventions, .. File.ReadAllBytes(Path.Combine(pilot, App.Baseline + ".json")),
            .. File.ReadAllBytes(Path.Combine(pilot, App.Reference + ".json"))]);
    }

    internal static void CheckIdentity(string id, string version)
    {
        if (id is not { Length: <= 64 } ||
            !Regex.IsMatch(id, @"\A[a-z0-9]+([.-][a-z0-9]+)*\z") ||
            version is not { Length: <= 32 } || !Regex.IsMatch(version, @"\A(0|[1-9][0-9]{0,8})(\.(0|[1-9][0-9]{0,8})){2}\z"))
            throw new ArgumentException("Use a lowercase identifier such as team.orders and an exact version such as 1.0.0.");
    }

    private static void CheckDefinition(LocalPreset preset)
    {
        if (preset is null) throw new ArgumentException("Missing preset definition.");
        CheckIdentity(preset.Id, preset.Version);
        if (preset.HostPair is not null) CheckPairId(preset.HostPair);
        if (preset.ResetHostMapping && preset.HostMapping is not null)
            throw new ArgumentException("Choose either the built-in mapping or a local mapping.");
        if (Label(preset.Name, "preset") != preset.Name || preset.Description?.Length > 300 ||
            preset.PilotSha256 is not { Length: 64 } || !preset.PilotSha256.All(char.IsAsciiHexDigitLower) ||
            preset.Features is null || preset.Features.Count > 128 ||
            preset.Features.Keys.Any(k => string.IsNullOrWhiteSpace(k) || k.Length > 200))
            throw new ArgumentException("Invalid preset metadata or overrides.");
    }

    private static string? Change(bool? previous, bool? current) =>
        previous == current ? null : current is null ? "auto" : current.Value ? "on" : "off";

    private static bool? Apply(string? change, bool? previous) => change switch
    {
        null => previous, "auto" => null, "on" => true, "off" => false,
        _ => throw new ArgumentException("Invalid preset override. Use on, off or auto.")
    };

    // Resolve only exact, immutable parents. A null feature value clears an inherited override.
    private static LocalPreset[] Lineage(string key, IReadOnlyDictionary<string, LocalPreset> catalog)
    {
        var path = new List<LocalPreset>();
        while (true)
        {
            if (!catalog.TryGetValue(key, out var item))
                throw new ArgumentException($"Missing preset {key}. Import its definition first.");
            if (path.Count >= 32 || path.Any(p => p.Key == key || p.PilotSha256 != item.PilotSha256 || p.HostPair != item.HostPair))
                throw new ArgumentException("The preset chain is cyclic, too deep or mixes application profile revisions.");
            path.Add(item);
            if (item.Parent is null) break;
            key = item.Parent;
        }
        path.Reverse();
        return path.ToArray();
    }

    private PresetEntry ResolvePreset(string key, IReadOnlyDictionary<string, LocalPreset> catalog)
    {
        var intent = new Composition(App.Preset, false, new(), LocalPreset: key, HostPair: catalog.GetValueOrDefault(key)?.HostPair);
        foreach (var layer in Lineage(key, catalog))
        {
            foreach (var (feature, enabled) in layer.Features)
                if (enabled is bool value) intent.Features![feature] = value;
                else intent.Features!.Remove(feature);
            intent = intent with { Integrations = layer.Integrations ?? intent.Integrations, HostMapping = layer.ResetHostMapping ? null : layer.HostMapping ?? intent.HostMapping,
                Capabilities = layer.Capabilities ?? intent.Capabilities, IncludeReference = layer.IncludeReference ?? intent.IncludeReference,
                Package = Apply(layer.Package, intent.Package), SettingOverride = Apply(layer.SettingOverride, intent.SettingOverride) };
            ValidateComposition(intent);
        }
        return new(key, catalog[key], intent);
    }

    internal PresetEntry[] LocalPresets()
    {
        lock (edits)
        {
            var catalog = Definitions().ToDictionary(p => p.Key);
            return catalog.Values.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ThenByDescending(p => Version.Parse(p.Version))
                .Select(p => ResolvePreset(p.Key, catalog)).ToArray();
        }
    }

    internal PresetBundle ExportPreset(string key)
    {
        lock (edits) return new(PresetSchema, Lineage(key, Definitions().ToDictionary(p => p.Key)));
    }

    private void CheckReference(Composition intent)
    {
        if (intent.HostMapping is { } mapping)
            MergeMappings([mapping], m => throw new ArgumentException($"Missing local mapping {m.Key}."));
        if (intent.Capabilities is { Length: > 0 } selected)
            MergeCapabilities(selected, c => throw new ArgumentException($"Missing local capability {c.Key}."));
        if (intent.HostPair is { } pair) CompositionDirectory(pair);
        if (intent.LocalPreset is { } key)
        {
            var definition = ExportPreset(key).Presets[^1];
            if (definition.HostPair != intent.HostPair || definition.PilotSha256 != PilotPin(intent.HostPair))
                throw new ArgumentException("This preset requires a different pinned host pair or application profile revision.");
        }
    }

    internal async Task<PresetEntry> SavePresetAsync(SavePreset request, CancellationToken token)
    {
        var current = request.Composition ?? throw new ArgumentException("Select a preset composition.");
        ValidateComposition(current);
        var parent = current.LocalPreset;
        var previous = parent is null ? new Composition(App.Preset, false, new())
            : ResolvePreset(parent, Definitions().ToDictionary(p => p.Key)).Composition;
        var changes = new SortedDictionary<string, bool?>(StringComparer.Ordinal);
        var features = current.Features ?? [];
        foreach (var key in previous.Features!.Keys.Union(features.Keys))
            if (!features.TryGetValue(key, out var value)) changes[key] = null;
            else if (!previous.Features.TryGetValue(key, out var old) || old != value) changes[key] = value;
        var item = new LocalPreset(request.Id, request.Version, Label(request.Name, "preset"), request.Description?.Trim(),
            PilotPin(current.HostPair), parent, previous.IncludeReference == current.IncludeReference ? null : current.IncludeReference,
            Change(previous.Package, current.Package), Change(previous.SettingOverride, current.SettingOverride), changes,
            SameBackupRecord(previous.Capabilities ?? [], current.Capabilities ?? []) ? null : current.Capabilities ?? [],
            SameBackupRecord(previous.HostMapping, current.HostMapping) ? null : current.HostMapping,
            previous.HostMapping is not null && current.HostMapping is null, current.HostPair,
            current.Integrations ?? (previous.Integrations is not null && App.Integration is { } profile
                ? new Integrations([profile.Default], profile.Default, []) : null));
        CheckDefinition(item);
        await ReviewCompositionAsync(current with { Approval = null }, token);
        lock (edits)
        {
            var catalog = Definitions().ToDictionary(p => p.Key);
            if (!catalog.TryAdd(item.Key, item))
                throw new ArgumentException("This preset version already exists. Choose another version or identifier.");
            var result = ResolvePreset(item.Key, catalog);
            Write(PresetPath(item), item);
            return result;
        }
    }

    private Dictionary<string, LocalPreset> MergePresets(LocalPreset[] incoming, Action<LocalPreset> add)
    {
        var catalog = Definitions().ToDictionary(p => p.Key);
        foreach (var item in incoming)
        {
            CheckDefinition(item);
            if (catalog.TryAdd(item.Key, item)) add(item);
            else if (!SameBackupRecord(catalog[item.Key], item))
                throw new ArgumentException($"Preset {item.Key} already exists with different contents.");
        }
        foreach (var item in incoming) ResolvePreset(item.Key, catalog);
        return catalog;
    }

    internal async Task<PresetEntry> ImportPresetAsync(JsonElement document, CancellationToken token)
    {
        PresetBundle bundle;
        try { bundle = document.Deserialize<PresetBundle>(Json) ?? throw new JsonException(); }
        catch (JsonException) { throw new ArgumentException("Choose a valid preset export."); }
        await ValidatePresetBundleAsync(bundle, token);
        return CommitDeclarations(bundle.Presets, [], token)!;
    }

    private async Task ValidatePresetBundleAsync(PresetBundle bundle, CancellationToken token)
    {
        if (bundle.Schema != PresetSchema || bundle.Presets is not { Length: > 0 and <= 32 })
            throw new ArgumentException("Choose a local preset JSON export with its base presets.");
        var chain = new Dictionary<string, LocalPreset>();
        string? parent = null;
        var pin = PilotPin(bundle.Presets[0]?.HostPair);
        foreach (var item in bundle.Presets)
        {
            CheckDefinition(item);
            if (item.Parent != parent || item.PilotSha256 != pin || !chain.TryAdd(item.Key, item))
                throw new ArgumentException("The preset chain is incomplete, duplicated or incompatible with this application profile.");
            parent = item.Key;
            var intent = ResolvePreset(parent, chain).Composition;
            // Validate imported data against the mounted planner before publishing any layer.
            var folder = Directory.CreateTempSubdirectory("rivetline-preset-");
            try { await PlanCompositionAsync(intent, folder.FullName, token); }
            finally { DistributionFiles.TryCleanup(() => folder.Delete(true)); }
        }
    }

    // File import and catalog import share the same conflict checks and rollback journal.
    private PresetEntry? CommitDeclarations(LocalPreset[] presets, LocalCapability[] standalone, CancellationToken token,
        bool preview = false)
    {
        lock (edits)
        {
            token.ThrowIfCancellationRequested();
            var staging = Path.Combine(ImportRoot, Guid.NewGuid().ToString("N"));
            var writes = new List<ImportWrite>();
            try
            {
                void Stage<T>(string destination, T value)
                {
                    if (preview) return;
                    var path = Guid.NewGuid().ToString("N") + ".json";
                    Write(Path.Combine(staging, path), value);
                    writes.Add(new(path, Path.GetRelativePath(root, destination)));
                }
                var catalog = MergePresets(presets, item => Stage(PresetPath(item), item));
                MergeMappings(presets.Select(p => p.HostMapping).OfType<LocalHostMapping>(), m => Stage(MappingPath(m), m));
                var capabilities = standalone.Concat(presets.SelectMany(p => p.Capabilities ?? [])).ToArray();
                MergeContributions(capabilities.SelectMany(c => c.Definitions ?? []),
                    c => Stage(ContributionPath(c), c));
                MergeCapabilities(capabilities, c => Stage(CapabilityPath(c), c));
                if (!preview) PublishImport(staging, writes);
                return presets.Length == 0 ? null : ResolvePreset(presets[^1].Key, catalog);
            }
            finally
            {
                if (!File.Exists(ImportJournalPath(staging)))
                    DistributionFiles.TryCleanup(() => Directory.Delete(staging, true));
            }
        }
    }
}
