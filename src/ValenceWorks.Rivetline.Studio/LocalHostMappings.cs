using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace ValenceWorks.Rivetline.Studio;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record HostRule(string Contribution, string PackageId, string[] Features,
    bool IncludeSettings, bool IncludeAssets);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record LocalHostMapping(string Id, string Version, string Name, string Host, HostRule[] Rules,
    string? PilotSha256 = null)
{
    [JsonIgnore] public string Key => Id + "@" + Version;
}

internal sealed partial class Workspace
{
    private string MappingFolder => Path.Combine(applicationRoot, "host-mappings");
    private string MappingPath(LocalHostMapping item) => Path.Combine(MappingFolder, item.Key + ".json");

    internal LocalHostMapping[] LocalMappings()
    {
        lock (edits)
            return ApplicationDefinitions<LocalHostMapping>(MappingFolder).OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
                .ThenByDescending(m => Version.Parse(m.Version)).ToArray();
    }

    private static void CheckMapping(LocalHostMapping item)
    {
        if (item is null) throw new ArgumentException("Missing host mapping.");
        CheckIdentity(item.Id, item.Version);
        if (Label(item.Name, "mapping") != item.Name || item.PilotSha256 is not { Length: 64 } ||
            !item.PilotSha256.All(char.IsAsciiHexDigitLower) || string.IsNullOrWhiteSpace(item.Host) ||
            item.Rules is not { Length: > 0 } || item.Rules.Any(r => r is null ||
                string.IsNullOrWhiteSpace(r.Contribution) || r.PackageId is null ||
                r.Features is not { Length: <= 128 } || r.Features.Any(string.IsNullOrWhiteSpace) ||
                r.Features.Distinct().Count() != r.Features.Length) || item.Rules.DistinctBy(r => r.Contribution).Count() != item.Rules.Length)
            throw new ArgumentException("Choose distinct target features for each reference contribution.");
    }

    private void MergeMappings(IEnumerable<LocalHostMapping> items, Action<LocalHostMapping> add)
    {
        var existing = LocalMappings().ToDictionary(m => m.Key);
        foreach (var item in items)
        {
            CheckMapping(item);
            if (existing.TryAdd(item.Key, item)) add(item);
            else if (!SameBackupRecord(existing[item.Key], item))
                throw new ArgumentException($"Host mapping {item.Key} already exists with different contents.");
        }
    }

    // Derive the assembly pin from the package itself. Authors never supply paths or hashes.
    private JsonNode AssemblyAsset(PackageArchive package, string path)
    {
        var file = new PackageSelection(package.Id, package.Version).FileName;
        if (Path.GetFileName(file) != file || !File.Exists(path) || HashPackage(path, timings) != "sha512:" + package.Sha512)
            throw new ArgumentException("Restore the pinned package before mapping its assembly.");
        using var archive = ZipFile.OpenRead(path);
        var assembly = package.Id + ".dll";
        var entry = archive.GetEntry("lib/" + PrimaryRecipe.TargetFramework + "/" + assembly) ?? throw new ArgumentException("The package has no matching package assembly.");
        using var stream = entry.Open();
        return new JsonObject
        {
            ["packageId"] = package.Id, ["entry"] = entry.FullName, ["destination"] = App.AssetDirectory + "/" + assembly,
            ["sha256"] = Convert.ToHexStringLower(SHA256.HashData(stream))
        };
    }

    private void BindMapping(LocalHostMapping item, JsonNode inventory, JsonNode baseline, JsonNode mappings)
    {
        CheckMapping(item);
        if (item.PilotSha256 != PilotPin() || item.Host != (string?)Primary(baseline)["host"])
            throw new ArgumentException("This mapping requires a different host or application profile revision.");
        var hosts = inventory["hosts"]!.AsArray().ToDictionary(h => (string)h!["id"]!,
            h => h!["features"]!.AsArray().Select(f => (string)f!["id"]!).ToHashSet());
        var rules = new JsonArray();
        if (item.Rules.Length != mappings["rules"]!.AsArray().Count)
            throw new ArgumentException("Supply one rule for each reference contribution.");
        foreach (var reference in mappings["rules"]!.AsArray())
        {
            var contribution = (string)reference!["contribution"]!;
            var rule = item.Rules.SingleOrDefault(r => r.Contribution == contribution)
                ?? throw new ArgumentException($"Missing rule for {contribution}.");
            var packages = reference["packages"]!.AsArray();
            if (rule.PackageId != (packages.Count == 1 ? (string?)packages[0]!["id"] : ""))
                throw new ArgumentException($"Choose the pinned reference package for {contribution}.");
            var hostId = (string)reference["host"]!;
            if (!baseline["targets"]!.AsArray().Any(t => (string?)t!["id"] == (string?)reference["target"] &&
                (string?)t["host"] == hostId) || !hosts.TryGetValue(hostId, out var available))
                throw new ArgumentException($"Unknown target host for {contribution}.");
            if (rule.Features.Any(id => !available.Contains(id)))
                throw new ArgumentException($"Unknown target feature for {contribution}.");
            // The combined plan alone cannot detect a feature moved to the wrong
            // contribution. Each contribution must work independently.
            var required = Names(reference["features"]!);
            var missing = required.Except(rule.Features).ToArray();
            if (missing.Length > 0)
                throw new ArgumentException($"Add {string.Join(", ", missing)} to {contribution}.");
            if (rule.IncludeSettings != (reference["settings"]!.AsArray().Count > 0) ||
                rule.IncludeAssets != (reference["assets"]!.AsArray().Count > 0))
                throw new ArgumentException("Include the declared settings and assets for each contribution.");
            // Keep the pilot's order for reproducible plans regardless of checkbox order.
            var features = required.Concat(rule.Features.Except(required).Order(StringComparer.Ordinal));
            // Keep the host's exact package, setting and file pins, including host-only rules.
            var mapped = reference.DeepClone();
            mapped["features"] = JsonSerializer.SerializeToNode(features);
            rules.Add(mapped);
        }
        mappings["id"] = "local/" + item.Id;
        mappings["revision"] = item.Version;
        mappings["rules"] = rules;
    }

    internal async Task<object> PreviewMappingAsync(LocalHostMapping input, CancellationToken token, bool save = false)
    {
        var pin = PilotPin();
        if (input.PilotSha256 is not null && input.PilotSha256 != pin)
            throw new ArgumentException("This mapping requires a different application profile revision.");
        var item = input with { Name = Label(input.Name, "mapping"), PilotSha256 = pin };
        CheckMapping(item);
        var folder = Directory.CreateTempSubdirectory("rivetline-mapping-");
        try
        {
            var docs = folder.FullName;
            var (plan, _, _, _) = await PlanCompositionAsync(new Composition(App.Preset, true, HostMapping: item), docs, token);
            var reference = Directory.CreateDirectory(Path.Combine(docs, "reference")).FullName;
            await CopyDeclarationsAsync(reference, token);
            var referencePlan = await InvokePlannerAsync(reference, App.Reference + ".json", token);
            var mappings = JsonNode.Parse(File.ReadAllBytes(Path.Combine(docs, "mappings.json")))!;
            var original = JsonNode.Parse(File.ReadAllBytes(Path.Combine(reference, "mappings.json")))!;
            var matchesReference = JsonNode.DeepEquals(plan["targets"], referencePlan["targets"]) &&
                JsonNode.DeepEquals(mappings["rules"], original["rules"]);
            if (save)
            {
                lock (edits)
                {
                    if (LocalMappings().Any(value => value.Key == item.Key))
                        throw new ArgumentException("This mapping version already exists. Choose another version or identifier.");
                    Write(MappingPath(item), item);
                }
            }
            return new { definition = item, plan, mappings, matchesReference };
        }
        finally { DistributionFiles.TryCleanup(() => folder.Delete(true)); }
    }
}
