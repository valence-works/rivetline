using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace ValenceWorks.Rivetline.Studio;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record LocalCapability(string Id, string Version, string Title, string[] Contributions, string? PilotSha256 = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] LocalContribution[]? Definitions = null)
{
    [JsonIgnore] public string Key => Id + "@" + Version;
}

internal sealed record CapabilityPreview(LocalCapability Definition, JsonNode Plan, bool MatchesReference,
    string Catalog, string Mappings);

internal sealed partial class Workspace
{
    private string CapabilityFolder => Path.Combine(applicationRoot, "capabilities");
    private string CapabilityPath(LocalCapability item) => Path.Combine(CapabilityFolder, item.Key + ".json");

    internal LocalCapability[] LocalCapabilities()
    {
        lock (edits)
            return ApplicationDefinitions<LocalCapability>(CapabilityFolder).OrderBy(c => c.Title, StringComparer.OrdinalIgnoreCase)
                .ThenByDescending(c => Version.Parse(c.Version)).ToArray();
    }

    private static void CheckCapability(LocalCapability item)
    {
        if (item is null) throw new ArgumentException("Missing capability declaration.");
        CheckIdentity(item.Id, item.Version);
        foreach (var entry in item.Definitions ?? []) CheckContribution(entry);
        if (Label(item.Title, "capability") != item.Title || item.PilotSha256 is not { Length: 64 } ||
            !item.PilotSha256.All(char.IsAsciiHexDigitLower) || item.Contributions is not { Length: > 0 } ||
            item.Contributions.Any(id => string.IsNullOrWhiteSpace(id) || id.Length > 200) ||
            item.Contributions.Distinct().Count() != item.Contributions.Length)
            throw new ArgumentException("Choose distinct contributions and a valid capability name.");
    }

    private void MergeCapabilities(IEnumerable<LocalCapability> items, Action<LocalCapability> add)
    {
        var existing = LocalCapabilities().ToDictionary(c => c.Key);
        foreach (var item in items)
        {
            CheckCapability(item);
            if (existing.TryAdd(item.Key, item)) add(item);
            else if (!SameBackupRecord(existing[item.Key], item))
                throw new ArgumentException($"Capability {item.Key} already exists with different contents.");
        }
    }

    // Resolve the catalog and mapping independently, then pin their final bytes together.
    private async Task BindDeclarationsAsync(Composition intent, JsonNode inventory, JsonNode baseline, string docs, JsonNode request, CancellationToken token)
    {
        var catalogFile = Path.Combine(docs, "catalog.json");
        var mappingFile = Path.Combine(docs, "mappings.json");
        var catalog = JsonNode.Parse(File.ReadAllBytes(catalogFile))!;
        var mappings = JsonNode.Parse(File.ReadAllBytes(mappingFile))!;
        if (intent.HostMapping is { } mapping)
            BindMapping(mapping, inventory, baseline, mappings);
        await AddContributionsAsync(intent, catalog, mappings, inventory, baseline, token);
        var available = catalog["contributions"]!.AsArray().Select(c => (string)c!["id"]!).ToHashSet();
        var pin = PilotPin();
        foreach (var item in (intent.Capabilities ?? []).OrderBy(c => c.Key, StringComparer.Ordinal))
        {
            if (item.PilotSha256 != pin || item.Contributions.Any(id => !available.Contains(id)))
                throw new ArgumentException($"Capability {item.Key} needs a different contribution or pilot revision.");
            catalog["capabilities"]!.AsArray().Add(new { id = item.Key, title = item.Title, contributions = item.Contributions });
            request["capabilities"]!.AsArray().Add(item.Key);
        }

        if (intent.Capabilities is { Length: > 0 })
        {
            var revision = Fingerprint(JsonSerializer.SerializeToUtf8Bytes(catalog, Json));
            catalog["id"] = App.LocalCatalog;
            mappings["catalogId"] = App.LocalCatalog;
            catalog["revision"] = revision;
            mappings["catalogRevision"] = revision;
            if (intent.HostMapping is null)
            {
                mappings["id"] = App.LocalCatalog + "/mappings";
                mappings["revision"] = Entries(intent).Any() ? Fingerprint(JsonSerializer.SerializeToUtf8Bytes(mappings, Json)) : revision;
            }
            Pin("catalog", catalogFile, catalog);
        }
        Pin("mappings", mappingFile, mappings);

        void Pin(string kind, string file, JsonNode document)
        {
            File.Move(file, Path.Combine(docs, "stock-" + kind + ".json"));
            Write(file, document);
            request[kind] = new JsonObject
            {
                ["id"] = (string)document["id"]!, ["revision"] = (string)document["revision"]!,
                ["sha256"] = Fingerprint(File.ReadAllBytes(file))
            };
        }
    }

    internal async Task<CapabilityPreview> PreviewCapabilityAsync(LocalCapability input, CancellationToken token,
        bool save = false, Stream? export = null, LocalContribution[]? drafts = null)
    {
        var pin = PilotPin();
        if (input.PilotSha256 is not null && input.PilotSha256 != pin)
            throw new ArgumentException("This capability requires a different application profile revision.");
        var item = input with { Title = Label(input.Title, "capability"), PilotSha256 = pin };
        CheckCapability(item);
        var definitions = ResolveContributions(item.Contributions, drafts);
        if (item.Definitions is not null && !SameBackupRecord(item.Definitions, definitions))
            throw new ArgumentException("The selected contribution definitions changed. Review them again.");
        item = item with { Contributions = item.Contributions.Order(StringComparer.Ordinal).ToArray(), Definitions = definitions };
        var folder = Directory.CreateTempSubdirectory("rivetline-capability-");
        try
        {
            var docs = folder.FullName;
            var intent = new Composition(App.Preset, false, Capabilities: [item]);
            var (plan, _, _, _) = await PlanCompositionAsync(intent, docs, token);
            var baseline = Directory.CreateDirectory(Path.Combine(docs, "reference")).FullName;
            await CopyDeclarationsAsync(baseline, token);
            var referencePlan = await InvokePlannerAsync(baseline, App.Reference + ".json", token);
            var result = new CapabilityPreview(item, plan, JsonNode.DeepEquals(plan["targets"], referencePlan["targets"]),
                File.ReadAllText(Path.Combine(docs, "catalog.json")), File.ReadAllText(Path.Combine(docs, "mappings.json")));
            if (export is not null)
            {
                using var zip = new ZipArchive(export, ZipArchiveMode.Create, leaveOpen: true);
                if (App.Integration is not null)
                    zip.CreateEntryFromFile(Path.Combine(docs, "application.json"), "application.json");
                foreach (var file in new[] { "intent", "catalog", "mappings", "inventory", "preset" })
                    zip.CreateEntryFromFile(Path.Combine(docs, file + ".json"), file + ".json");
            }
            if (save)
            {
                lock (edits)
                {
                    if (LocalCapabilities().Any(value => value.Key == item.Key))
                        throw new ArgumentException("This capability version already exists. Choose another version or identifier.");
                    Write(CapabilityPath(item), item);
                }
            }
            return result;
        }
        finally { DistributionFiles.TryCleanup(() => folder.Delete(true)); }
    }

    internal async Task<IResult> ExportCapabilityAsync(string key, CancellationToken token)
    {
        var item = LocalCapabilities().SingleOrDefault(c => c.Key == key) ?? throw new FileNotFoundException();
        using var buffer = new MemoryStream();
        await PreviewCapabilityAsync(item, token, export: buffer);
        return Results.File(buffer.ToArray(), "application/zip", item.Key + ".keelchart.zip");
    }
}
