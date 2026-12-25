using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace ValenceWorks.Rivetline.Studio;

internal sealed record DiscoveredFeature(string Id, string ManifestId, string PackageId, string[] Requires,
    string[] PublicBooleanSettings, string? DisplayName, string? Description, string[] RuntimeKinds, string[] Categories,
    [property: JsonIgnore] ManifestRule[]? Rules = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CapabilityGroupId = null);
internal sealed record DiscoveryRequest(Guid SourceId, PackageSelection Package, bool AllRuntimes = false);
internal sealed record PackageMetadata(PackageArchive Package, DiscoveredFeature[] Features, bool HasAssembly,
    LocalContribution[] Contributions, string? Diagnostic)
{
    internal bool MissingManifest { get; init; }
}

internal sealed record DiscoveredPackage(PackageArchive Package, bool HasAssembly, string? Diagnostic,
    LocalContribution[] Contributions, bool Included, bool Staged);
internal sealed record FeatureInventory(string Host, JsonArray Features, Guid? ReviewId, string? GraphSha256,
    DiscoveredPackage[] Packages, CatalogIssue[] Issues);

internal sealed partial class Workspace
{
    // This optional hint affects suggestions only. Unsupported hints must not block a package.
    private static string? CapabilityGroup(JsonNode? value)
    {
        if (value is not JsonValue json || !json.TryGetValue<string>(out var id) || id.Length > 128) return null;
        return Regex.IsMatch(id, @"\A[A-Za-z0-9][A-Za-z0-9_-]*(?:\.[A-Za-z0-9][A-Za-z0-9_-]*)*\z")
            ? id.ToLowerInvariant() : null;
    }

    // Inspect bounded JSON records only. No assembly loading or feature activation.
    private PackageMetadata InspectArchive(PackageArchive package, string path, bool allRuntimes = false, AdditionalTarget? options = null, HostContract? contract = null,
        SortedSet<string>? manifestHints = null)
    {
        using var measure = timings?.Manifest.Start();
        using var archive = ZipFile.OpenRead(path);
        JsonNode? Metadata(string name)
        {
            var entries = archive.Entries.Where(e => e.FullName == name).ToArray();
            if (entries.Length == 0) return null;
            if (entries.Length != 1 || entries[0].Length > 2 * 1024 * 1024)
                throw new ArgumentException($"Invalid or oversized {name} in {package.Id}.");
            using var stream = entries[0].Open();
            return JsonNode.Parse(stream) ?? throw new ArgumentException($"Empty {name} in {package.Id}.");
        }
        try
        {
            var file = contract?.Manifest ?? (PilotReady ? App.Manifest : null);
            var manifest = file is null ? null : Metadata(file);
            // Only suggest file names. Changing the application contract requires a new discovery.
            if (manifest is null && manifestHints is not null)
                foreach (var entry in archive.Entries)
                    if (manifestHints.Count < 8 && entry.Length <= 2 * 1024 * 1024 &&
                        System.Text.RegularExpressions.Regex.IsMatch(entry.FullName, @"\A[a-zA-Z0-9][a-zA-Z0-9._-]{0,87}-package\.json\z"))
                        manifestHints.Add(entry.FullName);
            var declarations = Metadata("acs-contributions.json")?.Deserialize<LocalContribution[]>(Json) ?? [];
            foreach (var item in declarations)
            {
                CheckContribution(item);
                if (item.Mapping is not null) throw new ArgumentException("Package declarations must omit host mappings.");
            }
            PackageMetadata Result(DiscoveredFeature[] features, string? diagnostic = null) =>
                new(package, features, options is null && PilotReady && App.PrimaryTarget is null &&
                    archive.GetEntry("lib/" + PrimaryRecipe.TargetFramework + "/" + package.Id + ".dll") is not null, declarations, diagnostic);
            if (contract is null && !PilotReady) return Result([], "Mount an application profile to discover host features.");
            if (manifest is null) return Result([], "No host feature manifest.") with { MissingManifest = true };
            if ((string?)manifest["schemaVersion"] != "1.0") return Result([], "Unsupported host manifest version.");
            if (!string.Equals((string?)manifest["package"]?["id"], package.Id, StringComparison.OrdinalIgnoreCase) ||
                (string?)manifest["package"]?["version"] != package.Version)
                return Result([], "The manifest and package identities differ.");
            var features = new List<DiscoveredFeature>();
            // The profile defines the default runtime. A package can narrow or override it per feature.
            string[] defaults = manifest["compatibility"]?["runtimeKinds"] is JsonArray hosts ? Names(hosts)
                : [contract?.RuntimeKind ?? App.RuntimeKind];
            foreach (var f in manifest["features"]?.AsArray() ?? [])
            {
                var id = (string?)f?["extensions"]?["cshellsFeatureName"];
                var native = (string?)f?["id"];
                if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(native)) continue;
                var runtimes = f!["compatibility"]?["runtimeKinds"] is JsonArray kinds ? Names(kinds) : defaults;
                if (!allRuntimes && runtimes.Length > 0 && !runtimes.Contains(options?.RuntimeKind ?? contract?.RuntimeKind ?? App.RuntimeKind)) continue;
                var categories = f["categories"] is JsonArray names ? Names(names)
                    : (string?)f["category"] is { } category ? [category] : Array.Empty<string>();
                var rules = new List<ManifestRule>();
                var requires = new List<string>();
                foreach (var owner in new[] { manifest, f })
                {
                    ReadRules(owner["dependencies"], false);
                    ReadRules(owner["compatibility"]?["packageRules"], false);
                    ReadRules(owner["conflicts"], true);
                }
                void ReadRules(JsonNode? items, bool conflict)
                {
                    foreach (var rule in items?.AsArray() ?? [])
                    {
                        if (!conflict && (bool?)rule!["optional"] == true) continue;
                        var name = (string?)rule!["featureId"];
                        var provider = (string?)rule["packageId"];
                        var range = (string?)rule["versionRange"];
                        if (string.IsNullOrWhiteSpace(name) && string.IsNullOrWhiteSpace(provider))
                            throw new ArgumentException($"Incomplete dependency metadata for {id} in {package.Id}.");
                        if (!conflict && name != null) requires.Add(name);
                        if (conflict || provider != null || range != null)
                            rules.Add(new(name, provider, range, conflict));
                    }
                }
                var settings = (f["settings"]?.AsArray() ?? []).Where(s => (string?)s!["jsonType"] == "boolean" &&
                    (bool?)s["secret"] != true && (bool?)s["extensions"]?["sensitive"] != true)
                    .Select(s => (string)s!["name"]!).ToArray();
                if (requires.Any(string.IsNullOrWhiteSpace) || settings.Any(string.IsNullOrWhiteSpace))
                    throw new ArgumentException($"Incomplete feature metadata for {id}.");
                features.Add(new(id, native, package.Id, requires.Distinct().ToArray(), settings, (string?)f["displayName"],
                    (string?)f["description"], runtimes, categories, rules.ToArray(),
                    CapabilityGroup(f["extensions"]?["capabilityGroupId"])));
            }
            return Result(FeatureDependencies.ResolveNames(features), features.Count != 0 ? null
                : allRuntimes || manifest["features"] is not JsonArray { Count: > 0 } ? "No declared features." : "No compatible target features.");
        }
        catch (Exception e) when (e is InvalidOperationException or JsonException or NullReferenceException or FormatException)
        {
            throw new ArgumentException($"Invalid feature metadata in {package.Id}.", e);
        }
    }

    internal async Task<PackageMetadata> DiscoverPackageAsync(DiscoveryRequest request, CancellationToken token)
    {
        var source = GetSource(request.SourceId);
        if (source.Archived || source.BuiltIn || !IsExactPackage(request.Package) ||
            source.DeletedPackages?.Any(p => SamePackage(p, request.Package)) == true)
            throw new ArgumentException("Choose an active package version.");
        var rule = MatchingRule(SourceRules(), request.Package.Id);
        if (rule is not null && rule.Pattern != "*" && rule.SourceId != source.Id)
            throw new ArgumentException("Use the configured trusted source for this package.");
        var path = await AcquirePackageAsync(source, request.Package, token);
        var identity = ReadPackage(path);
        if (!SamePackage(identity, request.Package)) throw new ArgumentException("Unexpected package identity.");
        // Cross-runtime browsing is read-only. Discovery and dependency reviews still filter for the host.
        return InspectArchive(new(identity.Id, identity.Version, ReviewHash(path)[7..]), path, request.AllRuntimes);
    }

    private static IEnumerable<CatalogIssue> ManifestIssues(string label, IEnumerable<PackageMetadata> packages)
    {
        foreach (var pkg in packages.Where(p => !p.MissingManifest && p.Diagnostic is not null and not "No declared features."))
            yield return new(label, "manifest", [pkg.Package.Id], pkg.Diagnostic + " Check the runtime kind and package version.");
    }

    private PackageArchive[] BaselinePackages() => PilotDocument("preset")["targets"]!.AsArray()
        .Single(t => (string?)t!["id"] == App.Primary)!["packages"]!.Deserialize<PackageArchive[]>(Json)!;

    private string VerifiedArchivePath(PackageArchive pkg, string feed, string targetId)
    {
        var name = new PackageSelection(pkg.Id, pkg.Version).FileName;
        if (Path.GetFileName(name) != name) throw new ArgumentException("Invalid package identity.");
        var path = Path.Combine(pilot, feed, name);
        if (ReviewHash(path) != "sha512:" + pkg.Sha512)
            throw new ArgumentException($"Restore the pinned {pkg.Id} archive for {targetId}.");
        return path;
    }

    private (JsonNode Host, PackageArchive[] Baseline, string Feed, PackageArchive[] Staged) DiscoveryInputs(string targetId)
    {
        var inventory = PilotDocument("inventory");
        var target = PilotDocument("preset")["targets"]!.AsArray().Single(t => (string?)t!["id"] == targetId)!;
        var host = inventory["hosts"]!.AsArray().Single(h => (string?)h!["id"] == (string?)target["host"])!;
        var baseline = target["packages"]!.Deserialize<PackageArchive[]>(Json)!;
        var staged = baseline.Concat(host["available"]!.Deserialize<PackageArchive[]>(Json)!).ToArray();
        var feed = staged.Length == 0 && (string?)target["packageSource"] == "baked"
            ? "" : ApplicationProfile.Relative(TargetSpec(targetId).PackageFeed);
        return (host, baseline, feed, staged);
    }

    internal FeatureInventory Discovery(Guid? reviewId, string? targetId = null)
    {
        targetId ??= App.Primary;
        var options = TargetOptions(targetId);
        if (options is not null && reviewId.HasValue)
            throw new ArgumentException("Additional hosts use only the packages pinned in the application.");
        var (host, baseline, feed, staged) = DiscoveryInputs(targetId);
        var packages = new List<PackageMetadata>();
        foreach (var pkg in staged)
        {
            var path = VerifiedArchivePath(pkg, feed, targetId);
            packages.Add(InspectArchive(pkg, path, options: options));
        }
        string? graphSha256 = null;
        if (reviewId is { } id)
        {
            var review = GetDependencyReview(id);
            graphSha256 = GraphPin(review);
            ExtendInventory(host, review, packages);
        }
        var descriptions = new Dictionary<string, DiscoveredFeature>();
        foreach (var feature in packages.SelectMany(p => p.Features))
            if (!descriptions.TryAdd(feature.ManifestId, feature))
                throw new ArgumentException($"Duplicate manifest ID {feature.ManifestId} on {targetId}. Choose one provider and review the packages again.");
        foreach (var f in host["features"]!.AsArray())
        {
            // This evidence belongs to this read, never to an imported inventory.
            f!.AsObject().Remove("manifestVerified");
            f.AsObject().Remove("capabilityGroupId");
            if ((string?)f["manifestId"] is not { } manifest)
            {
                if (options is not null && f["packageId"] is not null)
                    throw new ArgumentException($"Missing package feature manifest ID on {targetId}.");
                continue;
            }
            if (descriptions.TryGetValue(manifest, out var metadata) && (string?)f["id"] == metadata.Id &&
                (string?)f["packageId"] == metadata.PackageId)
            {
                f["manifestVerified"] = true;
                if (metadata.CapabilityGroupId is { } group) f["capabilityGroupId"] = group;
                f["categories"] = JsonSerializer.SerializeToNode(metadata.Categories, Json);
                f["description"] = metadata.Description;
                f["displayName"] = metadata.DisplayName;
            }
            // The Designer also accepts explicit CShells names for packages without a manifest.
            // Never substitute these for a present but incompatible manifest or a live feed review.
            else if (App.PrimaryTarget is not null && f["id"] is JsonValue name &&
                manifest == DeclaredFeatureId(targetId, name.GetValue<string>()) &&
                f["requires"] is JsonArray { Count: 0 } && f["publicBooleanSettings"] is JsonArray { Count: 0 } &&
                packages.Any(p => p.MissingManifest && staged.Contains(p.Package) && p.Package.Id == (string?)f["packageId"]))
            {
                f["description"] = "Declared by the application author.";
                f["displayName"] = name.GetValue<string>();
            }
            else if (options is not null)
                throw new ArgumentException($"Feature {manifest} does not match the pinned package and runtime for {targetId}.");
        }
        var label = App.Targets[targetId];
        var issues = FeatureDependencies.FromInventory(label, host["features"]!.AsArray(), descriptions)
            .Audit(packages.Select(p => p.Package)).ToList();
        issues.AddRange(ManifestIssues(label, packages));
        return new((string)host["id"]!, host["features"]!.AsArray(), reviewId, graphSha256,
            packages.Select(p => new DiscoveredPackage(p.Package, p.HasAssembly, p.Diagnostic, p.Contributions,
                baseline.Contains(p.Package), staged.Contains(p.Package))).ToArray(), issues.ToArray());
    }

    private static string GraphPin(DependencyReview review) => Fingerprint(JsonSerializer.SerializeToUtf8Bytes(
        review.Packages.Select(p => new PackageArchive(p.Id, p.Version, p.Sha512)).OrderBy(p => p.Id, StringComparer.Ordinal), Json));

    private DependencyReview BoundReview(HostBinding mapping)
    {
        var review = GetDependencyReview(mapping.ReviewId!.Value);
        if (review.Request.Platform != PrimaryRecipe.Platform || review.Request.TargetFramework != PrimaryRecipe.TargetFramework ||
            GraphPin(review) != mapping.GraphSha256)
            throw new ArgumentException("Review the package graph for this application target again.");
        return review;
    }

    private void ExtendInventory(JsonNode host, DependencyReview review, List<PackageMetadata>? discovered = null)
    {
        var available = host["available"]!.AsArray();
        var features = host["features"]!.AsArray();
        var known = BaselinePackages().Concat(available.Deserialize<PackageArchive[]>(Json)!)
            .ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);
        var ids = features.Select(f => (string)f!["id"]!).ToHashSet();
        foreach (var p in review.Packages)
        {
            var package = new PackageArchive(p.Id, p.Version, p.Sha512);
            if (known.TryGetValue(p.Id, out var existing))
            {
                if (existing != package) throw new ArgumentException($"The reviewed {p.Id} conflicts with the pinned target package.");
                continue;
            }
            var path = Path.Combine(ReviewDirectory(review.Id), "feed", p.FileName);
            if (ReviewHash(path) != "sha512:" + package.Sha512) throw new ArgumentException($"Changed archive for {package.Id}.");
            var metadata = InspectArchive(package, path);
            discovered?.Add(metadata);
            available.Add(JsonSerializer.SerializeToNode(package, Json));
            foreach (var f in metadata.Features)
            {
                if (!ids.Add(f.Id))
                {
                    var existingId = (string?)features.First(n => (string?)n!["id"] == f.Id)!["packageId"] ?? "the base image";
                    throw new ArgumentException($"{App.Targets[App.Primary]} · Both {existingId} and {package.Id} provide {f.Id}. Choose one provider and resolve the packages again.");
                }
                features.Add(JsonSerializer.SerializeToNode(new { f.Id, f.ManifestId, f.PackageId, f.Requires, f.PublicBooleanSettings }, Json));
            }
        }
        var aliases = FeatureDependencies.Aliases(features);
        foreach (var feature in features)
        {
            var requires = Names(feature!["requires"]!);
            if (requires.Any(aliases.ContainsKey))
                feature["requires"] = JsonSerializer.SerializeToNode(requires.Select(id => aliases.GetValueOrDefault(id, id)).Distinct());
        }
    }

    private PackageArchive[] NativePackages(HostBinding mapping, JsonNode host)
    {
        var available = host["available"]!.Deserialize<PackageArchive[]>(Json)!.ToDictionary(p => p.Id);
        var selected = mapping.Packages.ToHashSet();
        var staged = PilotDocument("inventory")["hosts"]!.AsArray().Single(h => (string?)h!["id"] == mapping.Host)!;
        var approved = staged["available"]!.AsArray().Select(p => (string)p!["id"]!).ToHashSet();
        if (!selected.IsSubsetOf(approved))
            throw new ArgumentException("Choose external packages through a dependency review.");
        var providers = FeatureDependencies.FromInventory(mapping.Host, host["features"]!.AsArray()).Owners(mapping.Features);
        selected.UnionWith(providers.Where(available.ContainsKey));
        // An installed Designer bundle has no live review. Follow only the original host's pinned edges.
        if (App.PackageDependencies is { } graphs)
        {
            if (!graphs.TryGetValue(mapping.Host, out var edges) || edges is null)
                throw new ArgumentException("The selected host has no reviewed package graph.");
            var stock = PilotDocument("preset")["targets"]!.AsArray().Single(t => (string?)t!["host"] == mapping.Host)!;
            var baked = stock["packages"]!.AsArray().Select(p => (string)p!["id"]!);
            var optional = staged["available"]!.AsArray().Select(p => (string)p!["id"]!).ToArray();
            var graph = new Dictionary<string, string[]>(edges, StringComparer.OrdinalIgnoreCase);
            if (!graph.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(baked.Concat(optional)))
                throw new ArgumentException("The reviewed package graph does not match the host inventory.");
            var required = RequiredPins(graph, selected.Concat(providers).Where(graph.ContainsKey));
            selected.UnionWith(optional.Where(required.Contains));
        }
        if (mapping.ReviewId.HasValue)
            foreach (var package in BoundReview(mapping).Packages)
                if (available.ContainsKey(package.Id))
                {
                    selected.Add(package.Id);
                    approved.Add(package.Id);
                }
        if (selected.Except(approved).FirstOrDefault() is { } unapproved)
            throw new ArgumentException($"Review {unapproved} with the requesting feature before adding it.");
        if (selected.Except(available.Keys).Any()) throw new ArgumentException("Select available add-on packages.");
        return selected.Order(StringComparer.Ordinal).Select(id => available[id]).ToArray();
    }

    private string ArchivePath(PackageArchive package, IEnumerable<LocalContribution> items, string? compositionRoot = null, string? feed = null)
    {
        var file = new PackageSelection(package.Id, package.Version).FileName;
        if (Path.GetFileName(file) != file) throw new ArgumentException("Invalid package identity.");
        var staged = Path.Combine(compositionRoot ?? pilot, feed ?? PrimaryFeed, file);
        if (File.Exists(staged)) return staged;
        foreach (var m in items.Select(i => i.Mapping).OfType<HostBinding>().Where(m => m.ReviewId.HasValue))
        {
            var review = BoundReview(m);
            if (review.Packages.Any(p => p.Id == package.Id && p.Version == package.Version && p.Sha512 == package.Sha512))
                return Path.Combine(ReviewDirectory(review.Id), "feed", file);
        }
        throw new ArgumentException($"Missing reviewed archive for {package.Id}.");
    }
}
