using System.Text.Json;
using System.Text.Json.Nodes;
using NuGet.Versioning;

namespace ValenceWorks.Rivetline.Studio;

internal sealed record CatalogInput(string Id, string Label, Guid? SourceId, PackageSelection[] Packages);
internal sealed record CatalogUpdate(string Id, string Current, string? Latest, string? Issue = null);

internal sealed partial class Workspace
{
    private (string Directory, ApplicationSummary Summary, ApplicationDesign? Design) CatalogSource(Guid? key)
    {
        if (!cloudLibrary && key is null && active.Bundle is { } bundle)
            return (ApplicationDirectory, bundle.Summary, null);
        if (!cloudLibrary || !canManageTemplates || key is null ||
            Applications().SingleOrDefault(a => a.Key == key && !a.Archived) is not { } item)
            throw new ArgumentException("Choose an installed application version in this workspace.");
        return (Path.Combine(LibraryDirectory, item.Key.ToString("N"), "application"), item.Summary,
            item.Editable ? EditApplication(item.Key) : null);
    }

    // Imported bundles omit authoring state. Offer lookup for feature providers only,
    // never infer direct roots or a trusted feed from the resolved dependency graph.
    internal CatalogInput[] CatalogInputs(Guid? key)
    {
        var (directory, _, design) = CatalogSource(key);
        if (design?.Selection.Custom is { } custom)
            return custom.Hosts.Select(h => new CatalogInput(h.Id, h.Label, h.SourceId, h.Packages)).ToArray();
        var source = OpenBundleSource(directory);
        var inventory = source.PilotDocument("inventory")["hosts"]!.AsArray();
        return source.PilotDocument("preset")["targets"]!.AsArray().Select(t =>
        {
            var id = (string)t!["id"]!;
            var host = inventory.Single(h => (string?)h!["id"] == (string?)t["host"])!;
            var providers = host["features"]!.AsArray().Select(f => (string?)f!["packageId"]).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var pins = t["packages"]!.AsArray().Concat(host["available"]!.AsArray())
                .Where(p => providers.Contains((string?)p!["id"])).Select(p => p.Deserialize<PackageSelection>(Json)!)
                .OrderBy(p => p.Id).ToArray();
            return new CatalogInput(id, source.App.Targets[id], null, pins);
        }).ToArray();
    }

    internal async Task<CatalogUpdate[]> CheckCatalogAsync(Guid? key, string target, Guid sourceId,
        bool prerelease, string? prefix, CancellationToken token)
    {
        var host = CatalogInputs(key).SingleOrDefault(h => h.Id == target)
            ?? throw new ArgumentException("Choose an available host.");
        var source = GetSource(sourceId);
        if (source.Archived || source.BuiltIn || host.SourceId is { } original && original != sourceId)
            throw new ArgumentException("Use the original active source or edit the application to change feeds.");
        var pins = host.Packages.Where(p => p.Id.StartsWith(prefix?.Trim() ?? "", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (pins.Length is < 1 or > 200) throw new ArgumentException("Narrow the package prefix to between 1 and 200 packages.");
        var rules = SourceRules();
        var local = source.Kind == FeedKind.NuGet ? null : Packages(sourceId).ToLookup(p => p.Id, StringComparer.OrdinalIgnoreCase);
        var credentials = local is null ? Credentials(source) : null;
        var results = new CatalogUpdate[pins.Length];
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(60));
        await Parallel.ForEachAsync(Enumerable.Range(0, pins.Length),
            new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = token }, async (i, _) =>
        {
            var pin = pins[i];
            CatalogUpdate Problem(string issue) => new(pin.Id, pin.Version, null, issue);
            if (MatchingRule(rules, pin.Id) is { Pattern: not "*" } rule && rule.SourceId != sourceId)
            {
                results[i] = Problem("Assigned to another source by a package rule.");
                return;
            }
            try
            {
                budget.Token.ThrowIfCancellationRequested();
                var versions = local is null
                    ? await remote.VersionsAsync(source, credentials, pin.Id, prerelease, budget.Token)
                    : local[pin.Id];
                var latest = versions.Where(p => !PackageInTrash(source, p))
                    .Select(p => NuGetVersion.Parse(p.Version)).Where(v => prerelease || !v.IsPrerelease)
                    .OrderByDescending(v => v, VersionComparer.VersionRelease).FirstOrDefault();
                results[i] = latest is null ? Problem("No matching version on this source.") :
                    new(pin.Id, pin.Version, VersionComparer.VersionRelease.Compare(latest, NuGetVersion.Parse(pin.Version)) > 0
                        ? latest.ToNormalizedString() : null);
            }
            catch (FeedConnectionException) { results[i] = Problem("Check feed access and try again."); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            { results[i] = Problem("Lookup timed out. Try a narrower prefix."); }
        });
        return results;
    }

    private Guid? PreviousCatalog(ApplicationBundle manifest, Guid? from)
    {
        if (!cloudLibrary) return null;
        if (from is null)
            return Applications().Where(a => !a.Archived && a.Summary.Id == manifest.Id &&
                    Version.Parse(a.Summary.Version) < Version.Parse(manifest.Version))
                .OrderByDescending(a => Version.Parse(a.Summary.Version)).FirstOrDefault()?.Key;
        var previous = CatalogSource(from).Summary;
        if (previous.Id != manifest.Id || Version.Parse(previous.Version) >= Version.Parse(manifest.Version))
            throw new ArgumentException($"Choose a newer bundle for {previous.Id} than {previous.Version}.");
        return from;
    }

    // Reopen both verified profiles. Group hints come from hash-checked archives,
    // not untrusted fields supplied in inventory.json.
    private sealed record CatalogCapability(string Id, string Title, string[] Contributions,
        string? LogicalId = null, string? Version = null);

    // Fixed targets have a shipped inventory, but no authoring or discovery conventions.
    // Verify their pins and omit all inferred manifest metadata.
    private FeatureInventory FixedCatalogInventory(JsonNode target)
    {
        var id = (string)target["id"]!;
        var host = PilotDocument("inventory")["hosts"]!.AsArray().Single(h => (string?)h!["id"] == (string?)target["host"])!;
        var baseline = target["packages"]!.Deserialize<PackageArchive[]>(Json)!;
        var available = host["available"]!.Deserialize<PackageArchive[]>(Json)!;
        var feed = ApplicationProfile.Relative(TargetSpec(id).PackageFeed);
        var packages = baseline.Concat(available).Select(pkg =>
        {
            VerifiedArchivePath(pkg, feed, id);
            return new DiscoveredPackage(pkg, false, null, [], baseline.Contains(pkg), true);
        }).ToArray();
        var features = host["features"]!.AsArray();
        foreach (var feature in features)
        {
            feature!.AsObject().Remove("manifestVerified");
            feature.AsObject().Remove("capabilityGroupId");
        }
        return new((string)host["id"]!, features, null, null, packages, []);
    }

    private object CatalogSnapshot(string directory, ApplicationSummary summary)
    {
        var source = OpenBundleSource(directory);
        var mappings = source.PilotDocument("mappings")["rules"]!.AsArray();
        var bindings = source.Contributions();
        var rules = source.LocalMappings();
        var hosts = source.PilotDocument("preset")["targets"]!.AsArray().Select(t =>
        {
            var id = (string)t!["id"]!;
            var fixedTarget = id != source.App.Primary && source.App.AdditionalTargets?.ContainsKey(id) != true;
            var inventory = fixedTarget ? source.FixedCatalogInventory(t) : source.Discovery(null, id);
            var edges = source.App.PackageDependencies?.GetValueOrDefault(inventory.Host);
            return new
            {
                id, fixedTarget, label = source.App.Targets[id], image = (string?)t["baseImage"], platform = (string?)t["platform"],
                enabled = t["enabled"], disabled = t["disabled"],
                packages = inventory.Packages.Select(p => new { p.Package.Id, p.Package.Version, p.Package.Sha512,
                    baseline = p.Included, dependencies = edges?.GetValueOrDefault(p.Package.Id) }),
                features = inventory.Features.Select(f => new { id = (string?)f!["id"], package = (string?)f["packageId"],
                    requires = f["requires"], group = (string?)f["capabilityGroupId"], settings = f["publicBooleanSettings"] }),
                mappings = mappings.Where(r => (string?)r!["target"] == id).Select(r => new
                {
                    id = (string?)r!["contribution"], features = r["features"], settings = r["settings"], assets = r["assets"],
                    packages = r["packages"]?.AsArray().Select(p => (string)p!["id"]!).Order(StringComparer.Ordinal).ToArray() ?? []
                }),
                bindings = bindings.Where(c => c.Mapping?.Host == inventory.Host).Select(c => new
                {
                    id = c.Key, logicalId = c.Id, c.Version, c.Title, c.Requires, c.Mapping!.Features,
                    c.Mapping.Packages, c.Mapping.Settings, c.Mapping.AssemblyPackages
                }),
                rules = rules.Where(m => m.Host == inventory.Host).Select(m => new
                {
                    id = m.Key, logicalId = m.Id, m.Version, title = m.Name, m.Rules
                })
            };
        }).ToArray();
        // Compare shipped membership, excluding workspace additions and per-release validation hashes.
        var capabilities = source.PilotDocument("catalog")["capabilities"]!.AsArray()
            .Select(c => new CatalogCapability((string)c!["id"]!, (string?)c["title"] ?? (string)c["id"]!,
                c["contributions"]!.AsArray().Select(value => (string)value!).Order(StringComparer.Ordinal).ToArray()))
            .Concat(source.LocalCapabilities().Select(c => new CatalogCapability(c.Key, c.Title,
                c.Contributions.Order(StringComparer.Ordinal).ToArray(), c.Id, c.Version))).ToArray();
        var presets = Read<InstalledBundle>(Path.Combine(directory, "installed.json")).Presets.Select(p => new
        {
            id = p.Key, logicalId = p.Id, p.Version, title = p.Name, p.Parent, p.IncludeReference, p.Features, p.HostPair, p.Package, p.SettingOverride,
            capabilities = p.Capabilities?.Select(c => c.Key).Order(StringComparer.Ordinal).ToArray() ?? [],
            mapping = p.HostMapping?.Key, p.ResetHostMapping
        }).ToArray();
        return new { summary, hosts, capabilities, presets };
    }

    internal object CompareCatalog(Guid review)
    {
        if (pendingApplication is not { } pending || pending.Confirmation.Review != review ||
            pending.Confirmation.Previous is not { } previous)
            throw new ArgumentException("Reopen the current upgrade review.");
        var original = CatalogSource(previous);
        return new { before = CatalogSnapshot(original.Directory, original.Summary),
            after = CatalogSnapshot(ReviewDirectoryPath, pending.Bundle.Summary) };
    }

    internal async Task<object> CompareLocalCatalogAsync(Stream body, CancellationToken token)
    {
        var original = CatalogSource(null);
        var temp = Directory.CreateTempSubdirectory("rivetline-compare-");
        try
        {
            var isolated = new Workspace(new ConfigurationManager
            {
                ["RIVETLINE_WORKSPACE"] = temp.FullName, ["RIVETLINE_KEELCHART"] = planner, ["RIVETLINE_SAMPLE"] = sample
            }, secrets, remote);
            await isolated.ReviewApplicationAsync(body, token);
            var candidate = isolated.pendingApplication!.Bundle.Summary;
            if (candidate.Id != original.Summary.Id || Version.Parse(candidate.Version) <= Version.Parse(original.Summary.Version))
                throw new ArgumentException($"Choose a newer bundle for {original.Summary.Id} than {original.Summary.Version}.");
            return new { before = CatalogSnapshot(original.Directory, original.Summary),
                after = CatalogSnapshot(isolated.ReviewDirectoryPath, candidate) };
        }
        finally { DistributionFiles.TryCleanup(() => temp.Delete(true)); }
    }
}
