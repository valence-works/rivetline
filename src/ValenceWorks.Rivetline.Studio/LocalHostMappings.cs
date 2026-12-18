using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace ValenceWorks.Rivetline.Studio;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record HostRule(string Contribution, string PackageId, string[] Features,
    bool PreparedStarts, bool IncludeActivity);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record LocalHostMapping(string Id, string Version, string Name, string Host, HostRule[] Rules,
    string? PilotSha256 = null)
{
    [JsonIgnore] public string Key => Id + "@" + Version;
}

internal sealed partial class Workspace
{
    private string MappingFolder => Path.Combine(root, "host-mappings");
    private string MappingPath(LocalHostMapping item) => Path.Combine(MappingFolder, item.Key + ".json");

    internal LocalHostMapping[] LocalMappings()
    {
        lock (edits)
            return ReadDirectory<LocalHostMapping>(MappingFolder).OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
                .ThenByDescending(m => Version.Parse(m.Version)).ToArray();
    }

    private static void CheckMapping(LocalHostMapping item)
    {
        if (item is null) throw new ArgumentException("Missing host mapping.");
        CheckIdentity(item.Id, item.Version);
        if (Label(item.Name, "mapping") != item.Name || item.PilotSha256 is not { Length: 64 } ||
            !item.PilotSha256.All(char.IsAsciiHexDigitLower) || string.IsNullOrWhiteSpace(item.Host) ||
            item.Rules is not { Length: > 0 } || item.Rules.Any(r => r is null ||
                string.IsNullOrWhiteSpace(r.Contribution) || string.IsNullOrWhiteSpace(r.PackageId) ||
                r.Features is not { Length: > 0 and <= 128 } || r.Features.Any(string.IsNullOrWhiteSpace) ||
                r.Features.Distinct().Count() != r.Features.Length) || item.Rules.DistinctBy(r => r.Contribution).Count() != item.Rules.Length)
            throw new ArgumentException("Choose a package and distinct Server features for each Scheduling contribution.");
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

    // Derive the activity pin from the package itself. Authors never supply paths or hashes.
    private JsonNode ActivityAsset(PackageArchive package, string? archivePath = null)
    {
        var file = new PackageSelection(package.Id, package.Version).FileName;
        var path = archivePath ?? Path.Combine(pilot, ServerFeed, file);
        if (Path.GetFileName(file) != file || !File.Exists(path) || HashPackage(path) != "sha512:" + package.Sha512)
            throw new ArgumentException("Restore the pinned package before mapping its activity.");
        using var archive = ZipFile.OpenRead(path);
        var assembly = package.Id + ".dll";
        var entry = archive.GetEntry("lib/net10.0/" + assembly) ?? throw new ArgumentException("The package has no matching activity assembly.");
        using var stream = entry.Open();
        return new JsonObject
        {
            ["packageId"] = package.Id, ["entry"] = entry.FullName, ["destination"] = "app/profile-activities/" + assembly,
            ["sha256"] = Convert.ToHexStringLower(SHA256.HashData(stream))
        };
    }

    private void BindMapping(LocalHostMapping item, JsonNode host, JsonNode mappings)
    {
        CheckMapping(item);
        if (item.PilotSha256 != PilotPin() || item.Host != (string?)host["id"])
            throw new ArgumentException("This mapping requires a different host or Core pilot revision.");
        var available = host["features"]!.AsArray().Select(f => (string)f!["id"]!).ToHashSet();
        var rules = new JsonArray();
        if (item.Rules.Length != mappings["rules"]!.AsArray().Count)
            throw new ArgumentException("Supply one rule for each reference contribution.");
        foreach (var reference in mappings["rules"]!.AsArray())
        {
            var contribution = (string)reference!["contribution"]!;
            var rule = item.Rules.SingleOrDefault(r => r.Contribution == contribution)
                ?? throw new ArgumentException($"Missing rule for {contribution}.");
            var package = host["available"]!.AsArray().SingleOrDefault(p => (string?)p!["id"] == rule.PackageId);
            if (package is null || rule.PackageId != (string?)reference["packages"]![0]!["id"])
                throw new ArgumentException($"Choose the pinned Scheduling package for {contribution}.");
            if (rule.Features.Any(id => !available.Contains(id)))
                throw new ArgumentException($"Unknown Server feature for {contribution}.");
            // The combined plan alone cannot detect a feature moved to the wrong
            // contribution. A Timer-only capability must keep working independently.
            var required = Names(reference["features"]!);
            var missing = required.Except(rule.Features).ToArray();
            if (missing.Length > 0)
                throw new ArgumentException($"Add {string.Join(", ", missing)} to {contribution}.");
            if (rule.PreparedStarts != (reference["settings"]!.AsArray().Count > 0) ||
                rule.IncludeActivity != (reference["assets"]!.AsArray().Count > 0))
                throw new ArgumentException("Enable prepared starts for recurring starts and include the activity assembly for Timer.");
            // Keep the pilot's order for reproducible plans regardless of checkbox order.
            var features = required.Concat(rule.Features.Except(required).Order(StringComparer.Ordinal));
            var settings = new JsonArray();
            if (rule.PreparedStarts)
                settings = reference["settings"]!.DeepClone().AsArray();
            var assets = new JsonArray();
            if (rule.IncludeActivity) assets.Add(ActivityAsset(package.Deserialize<PackageArchive>(Json)!));
            rules.Add(new JsonObject
            {
                ["contribution"] = rule.Contribution, ["target"] = "server", ["host"] = item.Host,
                ["packages"] = new JsonArray(package.DeepClone()),
                ["features"] = JsonSerializer.SerializeToNode(features),
                ["settings"] = settings, ["assets"] = assets
            });
        }
        mappings["id"] = "local/" + item.Id;
        mappings["revision"] = item.Version;
        mappings["rules"] = rules;
    }

    internal async Task<object> PreviewMappingAsync(LocalHostMapping input, CancellationToken token, bool save = false)
    {
        var pin = PilotPin();
        if (input.PilotSha256 is not null && input.PilotSha256 != pin)
            throw new ArgumentException("This mapping requires a different Core pilot revision.");
        var item = input with { Name = Label(input.Name, "mapping"), PilotSha256 = pin };
        CheckMapping(item);
        var folder = Directory.CreateTempSubdirectory("rivetline-mapping-");
        try
        {
            var docs = folder.FullName;
            var (plan, _, _, _) = await PlanCoreAsync(new Composition("elsa-core", true, HostMapping: item), docs, token);
            var reference = Directory.CreateDirectory(Path.Combine(docs, "reference")).FullName;
            await CopyDeclarationsAsync(pilot, reference, token);
            var scheduled = await InvokePlannerAsync(reference, "scheduling.json", token);
            var mappings = JsonNode.Parse(File.ReadAllBytes(Path.Combine(docs, "mappings.json")))!;
            var original = JsonNode.Parse(File.ReadAllBytes(Path.Combine(reference, "mappings.json")))!;
            var matchesScheduling = JsonNode.DeepEquals(plan["targets"], scheduled["targets"]) &&
                JsonNode.DeepEquals(mappings["rules"], original["rules"]);
            if (save)
            {
                lock (edits)
                {
                    if (File.Exists(MappingPath(item)))
                        throw new ArgumentException("This mapping version already exists. Choose another version or identifier.");
                    Write(MappingPath(item), item);
                }
            }
            return new { definition = item, plan, mappings, matchesScheduling };
        }
        finally { DistributionFiles.TryCleanup(() => folder.Delete(true)); }
    }
}
