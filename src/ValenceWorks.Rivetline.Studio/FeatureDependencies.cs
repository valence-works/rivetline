using System.Text.Json.Nodes;
using NuGet.Versioning;

namespace ValenceWorks.Rivetline.Studio;

internal sealed record ManifestRule(string? FeatureId, string? PackageId, string? VersionRange, bool Conflict);
internal sealed record CatalogIssue(string Host, string Kind, string[] Chain, string Message);

// Only follow references on this host. Keelchart remains responsible for activation.
internal sealed class FeatureDependencies
{
    internal sealed record Entry(string Id, string? PackageId, string[] Requires, ManifestRule[]? Rules = null);
    private readonly Dictionary<string, Entry> entries = new(StringComparer.Ordinal);
    private readonly string host;

    internal FeatureDependencies(string host, IEnumerable<Entry> features)
    {
        this.host = host;
        foreach (var feature in features)
            if (!entries.TryAdd(feature.Id, feature))
                throw new ArgumentException($"{host} has multiple providers for {feature.Id}. Choose one of {entries[feature.Id].PackageId ?? "base image"} and {feature.PackageId ?? "base image"}, then discover again.");
    }

    // A manifest reference may use the published ID or the CShells name. Never guess by suffix.
    internal static DiscoveredFeature[] ResolveNames(IEnumerable<DiscoveredFeature> source)
    {
        var features = source.ToArray();
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var f in features)
            if (!aliases.TryAdd(f.ManifestId, f.Id))
                throw new ArgumentException($"Duplicate manifest ID {f.ManifestId}. Choose one provider and discover again.");
        return features.Select(f => ResolveNames(f, aliases)).ToArray();
    }

    private static DiscoveredFeature ResolveNames(DiscoveredFeature f, Dictionary<string, string> aliases) =>
        f with
        {
            Requires = f.Requires.Select(id => aliases.GetValueOrDefault(id, id)).Distinct().ToArray(),
            Rules = f.Rules?.Select(r => r.FeatureId is { } id && aliases.TryGetValue(id, out var name)
                ? r with { FeatureId = name } : r).ToArray()
        };

    internal static FeatureDependencies FromScan(HostScan scan) => new(scan.Host.Label,
        scan.Features.Select(f => new Entry(f.Id, f.PackageId, f.Requires, f.Rules))
            .Concat(scan.Enabled.Concat(scan.Disabled).Concat(scan.Provided ?? []).Except(scan.Features.Select(f => f.Id))
                .Select(id => new Entry(id, null, []))));

    internal static FeatureDependencies FromInventory(string host, JsonArray features,
        IReadOnlyDictionary<string, DiscoveredFeature>? manifests = null)
    {
        var aliases = Aliases(features);
        return new(host, features.Select(f =>
        {
            var id = (string)f!["id"]!;
            var package = (string?)f["packageId"];
            var requires = f["requires"]!.AsArray().Select(n => (string)n!).ToArray();
            if ((string?)f["manifestId"] is { } key && manifests?.TryGetValue(key, out var metadata) == true &&
                metadata.Id == id && metadata.PackageId == package)
            {
                metadata = ResolveNames(metadata, aliases);
                if (!requires.ToHashSet().SetEquals(metadata.Requires))
                    throw new ArgumentException($"{host} · {id} has different requirements in {package}. Rediscover the pinned packages and regenerate this application.");
                return new Entry(id, package, requires, metadata.Rules);
            }
            return new Entry(id, package, requires);
        }));
    }

    internal static Dictionary<string, string> Aliases(JsonArray features)
    {
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var f in features)
            if ((string?)f!["manifestId"] is { } key && !aliases.TryAdd(key, (string)f["id"]!))
                throw new ArgumentException($"Duplicate manifest ID {key}. Choose one provider and discover again.");
        return aliases;
    }

    // Explicit stack so a long or cyclic imported graph cannot exhaust the call stack.
    private Dictionary<string, Entry> Walk(IEnumerable<string> roots, Action<CatalogIssue> report)
    {
        var reached = new Dictionary<string, Entry>();
        var active = new HashSet<string>();
        var path = new List<string>();
        var pending = new Stack<(string Id, bool Leave)>();
        foreach (var root in roots)
        {
            pending.Push((root, false));
            while (pending.TryPop(out var step))
            {
                var id = step.Id;
                if (step.Leave)
                {
                    active.Remove(id);
                    path.RemoveAt(path.Count - 1);
                    continue;
                }
                if (!entries.TryGetValue(id, out var feature))
                {
                    report(new(host, "missing", [.. path, id], $"No provider for {id} on this host. Review a compatible package or remove the requesting feature."));
                    continue;
                }
                if (active.Contains(id))
                {
                    report(new(host, "cycle", [.. path, id], "Circular feature requirement. Choose a corrected package version or remove the requesting feature."));
                    continue;
                }
                if (!reached.TryAdd(id, feature)) continue;
                active.Add(id);
                path.Add(id);
                pending.Push((id, true));
                foreach (var dependency in feature.Requires.Reverse()) pending.Push((dependency, false));
            }
        }
        return reached;
    }

    private static void Reject(CatalogIssue issue) =>
        throw new ArgumentException($"{issue.Host} · {string.Join(" → ", issue.Chain)}. {issue.Message}");

    internal HashSet<string> RequiredFeatures(IEnumerable<string> roots) => Walk(roots, Reject).Keys.ToHashSet();

    internal string[] Owners(IEnumerable<string> roots) =>
        Walk(roots, Reject).Values.Select(f => f.PackageId).OfType<string>().Distinct().ToArray();

    internal CatalogIssue[] Audit(IEnumerable<PackageArchive> packages)
    {
        var issues = new List<CatalogIssue>();
        Walk(entries.Keys, issues.Add);
        CheckRules(entries, packages, issues.Add);
        return issues.ToArray();
    }

    internal void Validate(IEnumerable<string> roots, IEnumerable<PackageArchive> packages)
    {
        var selected = Walk(roots, Reject);
        CheckRules(selected, packages, Reject);
    }

    private void CheckRules(Dictionary<string, Entry> selected, IEnumerable<PackageArchive> packages, Action<CatalogIssue> report)
    {
        var versions = packages.ToDictionary(p => p.Id, p => p.Version, StringComparer.OrdinalIgnoreCase);
        foreach (var f in selected.Values)
        foreach (var rule in f.Rules ?? [])
        {
            var other = rule.FeatureId is { } id ? selected.GetValueOrDefault(id) : null;
            var provider = rule.PackageId ?? other?.PackageId;
            var version = provider is null ? null : versions.GetValueOrDefault(provider);
            var match = (rule.FeatureId is null || other is not null) &&
                (provider is null || version is not null && (other is null ||
                    string.Equals(other.PackageId, provider, StringComparison.OrdinalIgnoreCase)));
            if (rule.VersionRange is { Length: > 0 } range)
            {
                if (!VersionRange.TryParse(range, out var allowed))
                    throw new ArgumentException($"{host} · {f.Id} declares invalid version range {range}. Choose a corrected package.");
                match &= NuGetVersion.TryParse(version, out var actual) && allowed.Satisfies(actual);
            }
            if (match != rule.Conflict) continue;
            var target = string.Join(" ", new[] { rule.FeatureId, provider, rule.VersionRange }.Where(s => s != null));
            var reason = rule.Conflict ? $"Conflicts with {target}. Choose only one or use compatible versions."
                : $"Requires {target}. Review a compatible package for this host.";
            report(new(host, rule.Conflict ? "conflict" : "version", [f.Id], reason));
        }
    }
}
