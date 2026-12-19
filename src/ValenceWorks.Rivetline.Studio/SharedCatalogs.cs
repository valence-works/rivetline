using System.Text.Json;
using System.Text.Json.Serialization;

namespace ValenceWorks.Rivetline.Studio;

internal sealed record CatalogSelection(string Kind, string Key, string? Digest = null);
internal sealed record PublishedGraph(string Sha256, PackageSelection[] Roots);
internal sealed record CatalogItem(string Kind, string Key, string Name, string Digest);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record PublishedEntry(string Schema, LocalPreset[] Presets, LocalCapability? Capability, PublishedGraph[]? Graphs = null)
{
    internal const string Format = "keelchart/catalog-entry-1";
    internal static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = V1Names.Instance,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        AllowDuplicateProperties = false
    };
    internal LocalCapability[] Standalone => Capability is null ? [] : [Capability];
    internal IEnumerable<LocalCapability> AllCapabilities => Standalone.Concat(Presets.SelectMany(p => p.Capabilities ?? []));
    internal byte[] Bytes => JsonSerializer.SerializeToUtf8Bytes(this, Wire);
    internal CatalogItem Item => new(Capability is null ? "preset" : "capability",
        Capability?.Key ?? Presets[^1].Key, Capability?.Title ?? Presets[^1].Name,
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Bytes)));

    internal PublishedEntry MapBindings(Func<LocalContribution, LocalContribution> bind)
    {
        LocalCapability Map(LocalCapability c) => c with { Definitions = c.Definitions?.Select(bind).ToArray() };
        return this with {
            Presets = Presets.Select(p => p with { Capabilities = p.Capabilities?.Select(Map).ToArray() }).ToArray(),
            Capability = Capability is null ? null : Map(Capability)
        };
    }
}

internal sealed partial class Workspace
{
    internal static void ValidateEntry(PublishedEntry entry)
    {
        if (entry.Schema != PublishedEntry.Format || entry.Presets is null || entry.Presets.Length > 32 ||
            (entry.Presets.Length == 0) != (entry.Capability is not null))
            throw new ArgumentException("Expected a single versioned capability or preset chain.");
        foreach (var preset in entry.Presets)
        {
            CheckDefinition(preset);
            if (preset.HostMapping is { } mapping) CheckMapping(mapping);
        }
        foreach (var graph in entry.Graphs ?? [])
        {
            if (graph?.Sha256 is not { Length: 64 } || !graph.Sha256.All(char.IsAsciiHexDigitLower))
                throw new ArgumentException("Invalid package graph fingerprint.");
            ValidatePackageSelection(graph.Roots);
        }
        foreach (var capability in entry.AllCapabilities)
        {
            CheckCapability(capability);
            if (capability.Definitions?.Any(c => c.Mapping is null || c.Mapping.ReviewId.HasValue) == true)
                throw new ArgumentException("Publish mapped contributions without workspace review identifiers.");
        }
        var expected = entry.AllCapabilities.SelectMany(c => c.Definitions ?? []).Select(c => c.Mapping!.GraphSha256)
            .OfType<string>().Distinct().Order(StringComparer.Ordinal);
        if (!expected.SequenceEqual((entry.Graphs ?? []).Select(g => g.Sha256)))
            throw new ArgumentException("Package requirements do not match the published mappings.");
    }

    private PublishedEntry ForPublication(CatalogSelection selection)
    {
        var entry = selection.Kind switch
        {
            "preset" => new PublishedEntry(PublishedEntry.Format, ExportPreset(selection.Key).Presets, null),
            "capability" => new PublishedEntry(PublishedEntry.Format, [], LocalCapabilities().SingleOrDefault(c => c.Key == selection.Key)
                ?? throw new ArgumentException("Select a saved capability.")),
            _ => throw new ArgumentException("Select a preset or capability.")
        };
        // A dependency review belongs to one workspace. Only the graph fingerprint travels.
        var graphs = new SortedDictionary<string, PublishedGraph>(StringComparer.Ordinal);
        var portable = entry.MapBindings(c =>
        {
            if (c.Mapping is not { ReviewId: not null } binding) return c;
            var review = BoundReview(binding);
            var pin = GraphPin(review);
            graphs[pin] = new(pin, review.Request.Packages.ToArray());
            return c with { Mapping = binding with { ReviewId = null, GraphSha256 = pin } };
        });
        return portable with { Graphs = graphs.Count == 0 ? null : graphs.Values.ToArray() };
    }

    private PublishedEntry BindPublished(PublishedEntry entry, Dictionary<string, Guid> reviews)
    {
        var known = Contributions().ToDictionary(c => c.Key);
        return entry.MapBindings(c =>
        {
            if (c.Mapping?.GraphSha256 is not { } graph) return c;
            var id = reviews[graph];
            if (known.GetValueOrDefault(c.Key)?.Mapping is { ReviewId: Guid previous } existing && existing.GraphSha256 == graph)
                id = previous;
            return c with { Mapping = c.Mapping with { ReviewId = id } };
        });
    }

    internal async Task<object> ShareAsync(CatalogClient client, string source, string action, CatalogSelection selection,
        CancellationToken token)
    {
        var publishing = action is "prepare" or "publish";
        if (!publishing && action is not ("review" or "import")) throw new ArgumentException("Unknown catalog operation.");
        var connection = client.Connection(source, publishing);
        var entry = publishing ? ForPublication(selection) : await client.FetchAsync(connection, selection, token);
        ValidateEntry(entry);
        var item = entry.Item;
        if (item.Kind != selection.Kind || item.Key != selection.Key || (action != "prepare" && selection.Digest != item.Digest))
            throw new ArgumentException("The selected version changed. Refresh the catalog and review it again.");

        var reviews = entry.Graphs is null ? [] : ExistingReviews().Values
            .Where(r => r.Request.Platform == PrimaryRecipe.Platform && r.Request.TargetFramework == PrimaryRecipe.TargetFramework)
            .OrderBy(r => r.Id).GroupBy(GraphPin).ToDictionary(g => g.Key, g => g.First().Id);
        var missing = (entry.Graphs ?? []).Where(g => !reviews.ContainsKey(g.Sha256)).ToArray();
        if (missing.Length > 0)
        {
            if (action == "review") return new { item, missing };
            throw new ArgumentException("Review the required package graphs in this workspace first.");
        }
        var local = BindPublished(entry, reviews);
        foreach (var cap in local.AllCapabilities)
        {
            // Reject unrelated definitions that would otherwise be installed alongside a reviewed capability.
            var pending = new Queue<string>(cap.Contributions);
            var unused = (cap.Definitions ?? []).GroupBy(c => c.Key).ToDictionary(g => g.Key, g => g.First());
            while (pending.TryDequeue(out var key))
                if (unused.Remove(key, out var contribution))
                    foreach (var required in contribution.Requires) pending.Enqueue(required);
            if (unused.Count > 0) throw new ArgumentException("The catalog entry contains unrelated contributions.");
        }
        if (local.Capability is { } capability)
        {
            var intent = new Composition(App.Preset, false, Capabilities: [capability]);
            var folder = Directory.CreateTempSubdirectory("rivetline-review-");
            try { await PlanCompositionAsync(intent, folder.FullName, token); }
            finally { DistributionFiles.TryCleanup(() => folder.Delete(true)); }
        }
        else await ValidatePresetBundleAsync(new(PresetSchema, local.Presets), token);

        CommitDeclarations(local.Presets, local.Standalone, token, preview: action != "import");
        if (action == "publish") await client.PublishAsync(connection, entry, token);
        return new { item, entry, document = JsonSerializer.SerializeToElement(entry, PublishedEntry.Wire) };
    }
}
