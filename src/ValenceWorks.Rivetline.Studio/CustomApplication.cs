using System.Text.Json;
using System.Text.RegularExpressions;

namespace ValenceWorks.Rivetline.Studio;

// Values in this form are data only. The worker owns the Dockerfile and resolves every archive.
internal sealed record CustomApplication(SourceProvenance? Source, string Manifest, string Primary, DesignedHost[] Hosts,
    DesignedProbe? Probe = null);
internal sealed record DesignedProbe(string Target, int Port, string Path);
internal sealed record PackageFeatureNames(string PackageId, string[] Features);
internal sealed record DesignedHost(string Id, string Label, string Image, AdditionalTarget Options,
    string ProfileDirectory, string ShellDirectory, string[] Provided, Guid SourceId, PackageSelection[] Packages,
    Guid? ReviewId = null, string PackageFolder = "packages", PackageFeatureNames[]? PackageFeatures = null,
    PackageSelection[]? BaseDependencies = null);

internal sealed partial class Workspace
{
    private void CheckDesign(CustomApplication app, string platform)
    {
        if (app.Source is { } source)
        {
            if (source.Repository?.Length > 512) throw new ArgumentException("Choose a shorter Git repository URL.");
            try { DistributionBuilder.ValidateSource(source); }
            catch (InvalidOperationException e) { throw new ArgumentException(e.Message); }
        }
        CheckHosts(app.Hosts, app.Primary, platform, app.Manifest, app.Probe);
        foreach (var host in app.Hosts) CheckCloudHost(host, platform);
    }

    private static string DeclaredFeatureId(string target, string name) => $"cshells:{target}:{name}";

    private static void CheckHosts(DesignedHost[] hosts, string primary, string platform, string manifest, DesignedProbe? readiness)
    {
        if (!Platforms.Contains(platform) || hosts is not { Length: > 0 and <= 16 } ||
            hosts.Any(h => h is null) || !hosts.Any(h => h.Id == primary) ||
            hosts.DistinctBy(h => h.Id).Count() != hosts.Length ||
            hosts.DistinctBy(h => Label(h.Label, "host"), StringComparer.OrdinalIgnoreCase).Count() != hosts.Length)
            throw new ArgumentException("Choose a primary host and give each host a distinct name and ID.");
        if (readiness is { } probe && (!hosts.Any(h => h.Id == probe.Target) || probe.Port is < 1 or > 65535 ||
            !Regex.IsMatch(probe.Path ?? "", @"\A/[a-zA-Z0-9._/-]{0,255}\z")))
            throw new ArgumentException("Choose a readiness host, a valid HTTP port and a path such as /health/ready.");
        if (!Regex.IsMatch(manifest ?? "", @"\A[a-zA-Z0-9][a-zA-Z0-9._-]{0,95}\.json\z"))
            throw new ArgumentException("Choose a package manifest file name ending in .json.");

        static bool Name(string? name) => Regex.IsMatch(name ?? "", @"\A[A-Za-z0-9][A-Za-z0-9_.-]{0,127}\z");
        static bool DirectoryName(string? path) => path is { Length: <= 160 } && path.Split('/') is { Length: <= 8 } parts &&
            parts.All(p => Name(p) && !p.Equals("cli", StringComparison.OrdinalIgnoreCase)) &&
            parts[0] is not ("Dockerfile" or "shells.json");
        foreach (var host in hosts)
        {
            if (!Regex.IsMatch(host.Id ?? "", @"\A[a-z0-9][a-z0-9_-]{0,62}\z") ||
                host.Id is "composition" or "archives" or "bases" or "cli" or "pairs")
                throw new ArgumentException("Choose a lowercase host ID with letters, digits and hyphens, avoiding reserved names.");
            if (host.Image is not { Length: <= 512 } || !RepositoryDigest.IsMatch(host.Image))
                throw new ArgumentException($"Pin the {host.Label} image with its repository and full SHA-256 digest.");
            if (host.Options is not { DesiredFile: "desired.json" or "profile-desired.json" } options ||
                !Name(options.RuntimeKind) || !Name(options.Shell) || !Name(options.FeedName) ||
                !DirectoryName(host.ProfileDirectory) || !DirectoryName(host.ShellDirectory) ||
                !Name(host.PackageFolder) || host.PackageFolder is "cli" or "nuplane.lock.json" or "shells.json" ||
                host.PackageFolder == options.DesiredFile)
                throw new ArgumentException($"Check the runtime, shell, feed and relative directories for {host.Label}.");
            if (host.Provided is not { Length: <= 512 } || host.Provided.Any(f => !Name(f)) ||
                host.Provided.Distinct(StringComparer.OrdinalIgnoreCase).Count() != host.Provided.Length ||
                host.Packages is not { Length: <= 100 } || host.Packages.Any(p => !IsExactPackage(p)) ||
                host.Packages.DistinctBy(p => p.Id, StringComparer.OrdinalIgnoreCase).Count() != host.Packages.Length)
                throw new ArgumentException($"Use distinct built-in feature names and exact package versions for {host.Label}.");
            var supplied = host.BaseDependencies ?? [];
            if (supplied.Length > 512 || (supplied.Length > 0 && host.Packages.Length == 0) ||
                supplied.Any(p => !IsExactPackage(p) || host.Packages.Any(root =>
                    string.Equals(root.Id, p.Id, StringComparison.OrdinalIgnoreCase))) ||
                supplied.DistinctBy(p => p.Id, StringComparer.OrdinalIgnoreCase).Count() != supplied.Length)
                throw new ArgumentException($"Only distinct transitive package versions can be provided by the {host.Label} base image.");
            var mappings = host.PackageFeatures ?? [];
            if (mappings.Length > host.Packages.Length || mappings.Any(m => m is null ||
                !host.Packages.Any(p => string.Equals(p.Id, m.PackageId, StringComparison.OrdinalIgnoreCase)) ||
                m.Features is not { Length: > 0 and <= 128 } || m.Features.Any(f => !Name(f))) ||
                mappings.DistinctBy(m => m.PackageId, StringComparer.OrdinalIgnoreCase).Count() != mappings.Length)
                throw new ArgumentException($"Enter CShells feature names only for selected packages on {host.Label}.");
            var names = mappings.SelectMany(m => m.Features).Concat(host.Provided).ToArray();
            if (names.Length > 512 || names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Length)
                throw new ArgumentException($"Choose up to 512 distinct feature names for {host.Label}.");
        }
    }

    private async Task<object> DiscoverCustomAsync(CustomApplication custom, string platform, CancellationToken token)
    {
        lock (edits) CheckInstall();
        CheckDesign(custom, platform);
        var hosts = new List<DesignedHost>();
        foreach (var host in custom.Hosts)
        {
            var image = BaseImages().FirstOrDefault(b => !b.Archived && b.Reference == host.Image && b.Platforms.Contains(platform));
            image ??= RegisterBase(new($"{host.Label[..Math.Min(40, host.Label.Length)]} {host.Image[^10..]} {platform[6..]}",
                host.Image, [platform]));
            Guid? review = null;
            if (host.Packages.Length > 0)
            {
                if (host.SourceId == Guid.Empty) throw new ArgumentException($"Choose a package source for {host.Label}.");
                review = (await ReviewDependenciesAsync(new(image.Id, platform, host.SourceId, host.Packages), token)).Id;
            }
            hosts.Add(host with { ReviewId = review });
        }
        custom = custom with { Hosts = hosts.ToArray() };
        var selection = new HostSelection("", platform, [], hosts.ToDictionary(h => h.Id, h => Label(h.Label, "host")), "", custom);
        var hints = new SortedSet<string>(StringComparer.Ordinal);
        var (_, scans, revision) = InspectDesign(selection, token, hints);
        return new
        {
            selection = selection with { Revision = revision },
            manifestHints = hints,
            hosts = scans.Select(s => new
            {
                s.Host.Id, s.Enabled, s.Disabled, issues = CatalogIssues(s), s.Features, s.Provided, packages = s.Host.Pins, assets = s.Host.Assets
            })
        };
    }

    private (HostContract Contract, HostScan[] Scans, string Revision) InspectDesign(HostSelection selection, CancellationToken token, SortedSet<string>? manifestHints = null)
    {
        lock (edits) CheckInstall();
        var custom = selection.Custom!;
        CheckDesign(custom, selection.Platform);
        if (selection.Targets?.Count != custom.Hosts.Length || custom.Hosts.Any(h =>
            selection.Targets.GetValueOrDefault(h.Id) != Label(h.Label, "host")))
            throw new ArgumentException("Review the current host names again.");
        var probe = custom.Probe;
        var contract = new HostContract("", custom.Source, [selection.Platform], [], [], custom.Primary, custom.Manifest,
            custom.Hosts.Single(h => h.Id == custom.Primary).Options.RuntimeKind, "app/activities",
            probe is null ? null : new(probe.Target, probe.Port, probe.Path, null, []), []);
        var scans = new List<HostScan>();
        var rules = SourceRules();
        var sources = PackageSources().Where(s => !s.Archived).ToDictionary(s => s.Id);
        foreach (var host in custom.Hosts)
        {
            var pins = new List<HostPin>();
            var features = new List<DiscoveredFeature>();
            var diagnostics = new List<CatalogIssue>();
            var archives = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (host.Packages.Length > 0)
            {
                if (host.ReviewId is not { } id || !File.Exists(Path.Combine(ReviewDirectory(id), "review.json")))
                    throw new ArgumentException("Resolve the selected packages again.");
                var review = GetDependencyReview(id);
                if (review.Request.Platform != selection.Platform || review.Request.SourceId != host.SourceId ||
                    review.Request.TargetFramework != "net10.0" || !review.Request.Packages.SequenceEqual(host.Packages) ||
                    GetBase(review.Request.BaseId).Reference != host.Image)
                    throw new ArgumentException($"The package review no longer matches {host.Label}.");
                var included = BakedPackages(host, review);
                foreach (var p in review.Packages)
                {
                    token.ThrowIfCancellationRequested();
                    var rule = MatchingRule(rules, p.Id);
                    var trusted = p.Direct && (rule is null || rule.Pattern == "*") ? host.SourceId : rule?.SourceId;
                    var path = Path.Combine(ReviewDirectory(id), "feed", p.FileName);
                    if (p.SourceId is not { } origin || trusted != origin || !sources.TryGetValue(origin, out var source) ||
                        PackageInTrash(source, new(p.Id, p.Version)) || !File.Exists(path) || HashPackage(path) != "sha512:" + p.Sha512)
                        throw new ArgumentException($"The source or bytes for {p.Id} changed. Resolve packages again.");
                    if (!included.Contains(p.Id)) continue;
                    var pin = new HostPin(p.Id, p.Version, p.Sha512, source.Name, true,
                        p.Dependencies.Keys.Where(included.Contains).ToArray());
                    pins.Add(pin);
                    archives.Add(p.Id, path);
                    var metadata = InspectArchive(pin.Archive, path, options: host.Options, contract: contract, manifestHints: manifestHints);
                    diagnostics.AddRange(ManifestIssues(host.Label, [metadata]));
                    var namesForPackage = host.PackageFeatures?.SingleOrDefault(m =>
                        string.Equals(p.Id, m.PackageId, StringComparison.OrdinalIgnoreCase));
                    if (namesForPackage is null)
                        features.AddRange(metadata.Features);
                    else
                    {
                        // Only the reviewed root may supply these names. An existing manifest
                        // remains authoritative, even if it has no compatible features.
                        if (!p.Direct || !metadata.MissingManifest)
                            throw new ArgumentException($"Remove the manual feature names for {p.Id}. Use its package manifest instead.");
                        foreach (var name in namesForPackage.Features)
                            features.Add(new(name, DeclaredFeatureId(host.Id, name), p.Id, [], [], name,
                                "Declared by the application author.", [host.Options.RuntimeKind], []));
                    }
                }
            }
            var duplicates = features.Select(f => (f.Id, f.PackageId)).Concat(host.Provided.Select(id => (Id: id, PackageId: "base image")))
                .GroupBy(f => f.Id, StringComparer.OrdinalIgnoreCase).FirstOrDefault(group => group.Count() > 1);
            if (duplicates is not null)
                throw new ArgumentException($"{host.Label} · Choose one provider for {duplicates.Key} from {string.Join(", ", duplicates.Select(f => f.PackageId))}. Remove the other declarations and discover again.");
            if (features.DistinctBy(f => f.ManifestId).Count() != features.Count)
                throw new ArgumentException($"Duplicate manifest IDs on {host.Label}. Choose one provider per feature and discover again.");
            var definition = new HostDefinition(host.Id, host.Label, host.Image, host.ProfileDirectory + "/" + host.PackageFolder,
                pins.ToArray(), [], host.Options);
            scans.Add(new(definition, [], [], FeatureDependencies.ResolveNames(features.OrderBy(f => f.Id, StringComparer.Ordinal)), archives, host.Provided, diagnostics.ToArray()));
        }
        var revision = Fingerprint(JsonSerializer.SerializeToUtf8Bytes(new { custom, selection.Platform, PlannerRevision,
            inputs = scans.Select(s => s.Host) }, Json));
        return (contract with { Hosts = scans.Select(s => s.Host).ToArray() }, scans.ToArray(), revision);
    }

    // Stop at exact dependencies supplied by the pinned base. A shared descendant
    // remains baked if another path from a selected package still requires it.
    internal static HashSet<string> BakedPackages(DesignedHost host, DependencyReview review)
    {
        var packages = review.Packages.ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);
        var supplied = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pin in host.BaseDependencies ?? [])
        {
            if (!packages.TryGetValue(pin.Id, out var package) || package.Direct || package.Version != pin.Version)
                throw new ArgumentException($"Review dependencies for {host.Label} again. {pin.Id} {pin.Version} no longer matches.");
            supplied.Add(pin.Id);
        }
        var remaining = new Stack<string>(review.Packages.Where(p => p.Direct).Select(p => p.Id));
        var included = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (remaining.TryPop(out var id))
        {
            if (supplied.Contains(id) || !included.Add(id)) continue;
            if (!packages.TryGetValue(id, out var pin)) throw new ArgumentException($"Missing reviewed dependency {id}.");
            foreach (var dependency in pin.Dependencies.Keys) remaining.Push(dependency);
        }
        return included;
    }

    // Follow NuGet's reviewed edges only. No package is selected by a name supplied in a mapping.
    private static Dictionary<string, string[]> PackageEdges(HostPin[] pins) =>
        pins.OrderBy(p => p.Id, StringComparer.Ordinal).ToDictionary(p => p.Id,
            p => (p.Dependencies ?? []).Order(StringComparer.Ordinal).ToArray(), StringComparer.OrdinalIgnoreCase);

    private static CatalogIssue[] CatalogIssues(HostScan scan) =>
        [.. scan.Diagnostics ?? [], .. FeatureDependencies.FromScan(scan).Audit(scan.Host.Pins.Select(p => p.Archive))];

    private static HashSet<string> RequiredPins(HostScan scan, string[] features)
    {
        var graph = FeatureDependencies.FromScan(scan);
        var needed = RequiredPins(PackageEdges(scan.Host.Pins), graph.Owners(features));
        graph.Validate(features, scan.Host.Pins.Where(p => needed.Contains(p.Id) || !p.Optional).Select(p => p.Archive));
        return needed;
    }

    private static HashSet<string> RequiredPins(Dictionary<string, string[]> pins, IEnumerable<string> roots)
    {
        var needed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = new Stack<string>(roots);
        while (pending.TryPop(out var id))
        {
            if (!needed.Add(id)) continue;
            if (!pins.TryGetValue(id, out var dependencies) || dependencies is null || dependencies.Any(string.IsNullOrWhiteSpace))
                throw new ArgumentException($"Missing reviewed dependency {id}.");
            foreach (var dependency in dependencies) pending.Push(dependency);
        }
        return needed;
    }

    private static HostScan WithBaseline(HostScan scan, string[] enabled)
    {
        var known = scan.Features.Select(f => f.Id).Concat(scan.Provided ?? []);
        if (enabled.Distinct().Count() != enabled.Length || enabled.Except(known).Any())
            throw new ArgumentException($"Check the baseline features for {scan.Host.Label}.");
        var stock = RequiredPins(scan, enabled);
        var pins = scan.Host.Pins.Select(p => p with { Optional = !stock.Contains(p.Id) }).ToArray();
        return scan with { Enabled = enabled.Order(StringComparer.Ordinal).ToArray(), Host = scan.Host with { Pins = pins } };
    }
}
