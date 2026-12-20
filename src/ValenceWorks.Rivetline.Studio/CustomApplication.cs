using System.Text.Json;
using System.Text.RegularExpressions;

namespace ValenceWorks.Rivetline.Studio;

// Values in this form are data only. The worker owns the Dockerfile and resolves every archive.
internal sealed record CustomApplication(SourceProvenance Source, string Manifest, string Primary, DesignedHost[] Hosts,
    DesignedProbe? Probe = null);
internal sealed record DesignedProbe(string Target, int Port, string Path);
internal sealed record DesignedHost(string Id, string Label, string Image, AdditionalTarget Options,
    string ProfileDirectory, string ShellDirectory, string[] Provided, Guid SourceId, PackageSelection[] Packages,
    Guid? ReviewId = null, string PackageFolder = "packages");

internal sealed partial class Workspace
{
    private static void CheckDesign(CustomApplication app, string platform)
    {
        if (app.Source is null || app.Source.Repository is not { Length: > 0 and <= 512 } ||
            app.Source.Repository.Any(char.IsWhiteSpace) || !Uri.TryCreate(app.Source.Repository, UriKind.Absolute, out var url) ||
            url.Scheme != "https" || url.UserInfo.Length + url.Query.Length + url.Fragment.Length != 0 ||
            !Regex.IsMatch(app.Source.Revision ?? "", @"\A[0-9a-f]{40}(?:[0-9a-f]{24})?\z"))
            throw new ArgumentException("Enter an HTTPS source repository without credentials and a full Git commit.");
        if (!Platforms.Contains(platform) || app.Hosts is not { Length: > 0 and <= 16 } ||
            app.Hosts.Any(h => h is null) || !app.Hosts.Any(h => h.Id == app.Primary) ||
            app.Hosts.DistinctBy(h => h.Id).Count() != app.Hosts.Length ||
            app.Hosts.DistinctBy(h => Label(h.Label, "host"), StringComparer.OrdinalIgnoreCase).Count() != app.Hosts.Length)
            throw new ArgumentException("Choose a primary host and give each host a distinct name and ID.");
        if (app.Probe is { } probe && (!app.Hosts.Any(h => h.Id == probe.Target) || probe.Port is < 1 or > 65535 ||
            !Regex.IsMatch(probe.Path ?? "", @"\A/[a-zA-Z0-9._/-]{0,255}\z")))
            throw new ArgumentException("Choose a readiness host, a valid HTTP port and a path such as /health/ready.");
        if (!Regex.IsMatch(app.Manifest ?? "", @"\A[a-zA-Z0-9][a-zA-Z0-9._-]{0,95}\.json\z"))
            throw new ArgumentException("Choose a package manifest file name ending in .json.");

        static bool Name(string? name) => Regex.IsMatch(name ?? "", @"\A[A-Za-z0-9][A-Za-z0-9_.-]{0,127}\z");
        static bool DirectoryName(string? path) => path is { Length: <= 160 } && path.Split('/') is { Length: <= 8 } parts &&
            parts.All(p => Name(p) && !p.Equals("cli", StringComparison.OrdinalIgnoreCase)) &&
            parts[0] is not ("Dockerfile" or "shells.json");
        foreach (var host in app.Hosts)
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
                host.Packages is not { Length: <= 100 } || host.Packages.Any(p => !IsExactPackage(p)))
                throw new ArgumentException($"Use distinct built-in feature names and exact package versions for {host.Label}.");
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
        var (_, scans, revision) = InspectDesign(selection, token);
        return new
        {
            selection = selection with { Revision = revision },
            hosts = scans.Select(s => new
            {
                s.Host.Id, s.Enabled, s.Disabled, s.Features, s.Provided, packages = s.Host.Pins, assets = s.Host.Assets
            })
        };
    }

    private (HostContract Contract, HostScan[] Scans, string Revision) InspectDesign(HostSelection selection, CancellationToken token)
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
                foreach (var p in review.Packages)
                {
                    token.ThrowIfCancellationRequested();
                    var rule = MatchingRule(rules, p.Id);
                    var trusted = p.Direct && (rule is null || rule.Pattern == "*") ? host.SourceId : rule?.SourceId;
                    var path = Path.Combine(ReviewDirectory(id), "feed", p.FileName);
                    if (trusted != p.SourceId || !sources.TryGetValue(p.SourceId, out var source) ||
                        PackageInTrash(source, new(p.Id, p.Version)) || !File.Exists(path) || HashPackage(path) != "sha512:" + p.Sha512)
                        throw new ArgumentException($"The source or bytes for {p.Id} changed. Resolve packages again.");
                    var pin = new HostPin(p.Id, p.Version, p.Sha512, source.Name, true, p.Dependencies.Keys.ToArray());
                    pins.Add(pin);
                    archives.Add(p.Id, path);
                    features.AddRange(InspectArchive(pin.Archive, path, options: host.Options, contract: contract).Features);
                }
            }
            var names = features.Select(f => f.Id).Concat(host.Provided).ToArray();
            if (names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Length ||
                features.DistinctBy(f => f.ManifestId).Count() != features.Count)
                throw new ArgumentException($"Multiple declarations supply the same feature for {host.Label}.");
            var definition = new HostDefinition(host.Id, host.Label, host.Image, host.ProfileDirectory + "/" + host.PackageFolder,
                pins.ToArray(), [], host.Options);
            scans.Add(new(definition, [], [], features.OrderBy(f => f.Id, StringComparer.Ordinal).ToArray(), archives, host.Provided));
        }
        var revision = Fingerprint(JsonSerializer.SerializeToUtf8Bytes(new { custom, selection.Platform, PlannerRevision,
            inputs = scans.Select(s => s.Host) }, Json));
        return (contract with { Hosts = scans.Select(s => s.Host).ToArray() }, scans.ToArray(), revision);
    }

    // Follow NuGet's reviewed edges only. No package is selected by a name supplied in a mapping.
    private static HashSet<string> RequiredPins(HostScan scan, string[] features)
    {
        var pins = scan.Host.Pins.ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);
        var needed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = new Stack<string>(scan.Features.Where(f => features.Contains(f.Id)).Select(f => f.PackageId));
        while (pending.TryPop(out var id))
        {
            if (!needed.Add(id)) continue;
            if (!pins.TryGetValue(id, out var pin)) throw new ArgumentException($"Missing reviewed dependency {id}.");
            foreach (var dependency in pin.Dependencies ?? []) pending.Push(dependency);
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
