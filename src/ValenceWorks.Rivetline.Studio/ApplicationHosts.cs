using System.Text.Json;
using System.Text.Json.Nodes;
using CShells.Configuration;

namespace ValenceWorks.Rivetline.Studio;

// Operator-owned compatibility data describes the inputs a pinned host can load. It contains no
// application, catalog, capability, preset or user mapping. Never run a Dockerfile from a feed.
internal sealed record HostContract(string Product, SourceProvenance? Source, string[] Platforms,
    Dictionary<string, string> Sources, HostDefinition[] Hosts, string Primary, string Manifest, string RuntimeKind,
    string AssetDirectory, ReadinessProbe? Readiness, Dictionary<string, string> Guidance);
internal sealed record HostDefinition(string Id, string Label, string Image, string PackageSource, HostPin[] Pins, HostAsset[] Assets, AdditionalTarget? Options = null);
internal sealed record HostPin(string Id, string Version, string Sha512, string Source, bool Optional = false, string[]? Dependencies = null)
{
    internal PackageArchive Archive => new(Id, Version, Sha512);
    internal PackageSelection Selection => new(Id, Version);
}
internal sealed record HostAsset(string PackageId, string Entry, string Destination, string Sha256, string? RequiredBy = null);
internal sealed record HostLookup(string Reference);
internal sealed record HostSelection(string Reference, string Platform, Dictionary<string, Guid> Sources,
    Dictionary<string, string> Targets, string Revision, CustomApplication? Custom = null);
internal sealed record HostScan(HostDefinition Host, string[] Enabled, string[] Disabled, DiscoveredFeature[] Features,
    Dictionary<string, string> Archives, string[]? Provided = null, CatalogIssue[]? Diagnostics = null);

internal sealed partial class Workspace
{
    private readonly string contracts = Path.GetFullPath(config["RIVETLINE_HOST_CONTRACTS"] ?? "/host-contracts");

    private (HostContract Contract, string Folder, string Revision) FindContract(string reference)
    {
        lock (edits) CheckInstall();
        if (reference is null || reference.Length > 512 || !RepositoryDigest.IsMatch(reference))
            throw new ArgumentException("Enter a full image reference pinned with @sha256 and its digest.");
        if (Directory.Exists(contracts))
        {
            foreach (var directory in Directory.EnumerateDirectories(contracts))
            {
                var file = Path.Combine(directory, "contract.json");
                if (!File.Exists(file)) continue;
                var bytes = File.ReadAllBytes(file);
                var contract = JsonSerializer.Deserialize<HostContract>(bytes, ProfileJson) ?? throw new InvalidDataException();
                if (contract.Hosts.Any(h => h.Image == reference))
                {
                    // Pin the actual hosting instructions as well as the package manifest.
                    var files = contract.Hosts.SelectMany(h => Directory.EnumerateFiles(Path.Combine(directory, h.Id)))
                        .Order(StringComparer.Ordinal).Select(path => new
                        {
                            path = Path.GetRelativePath(directory, path), sha256 = Fingerprint(File.ReadAllBytes(path))
                        });
                    return (contract, directory, Fingerprint(JsonSerializer.SerializeToUtf8Bytes(
                        new { contract = Fingerprint(bytes), files, PlannerRevision })));
                }
            }
        }
        throw new ArgumentException("This image has no matching host definition on this worker. Check its digest or use a manual recipe.");
    }

    internal object MatchHosts(string reference)
    {
        var (contract, _, revision) = FindContract(reference);
        return new
        {
            contract.Product, contract.Source, contract.Primary, contract.Platforms, contract.Guidance, revision,
            readiness = contract.Readiness?.Path,
            hosts = contract.Hosts.Select(h => new { h.Id, h.Label, h.Image, packages = h.Pins.Length }),
            sources = contract.Sources.Select(s => new { key = s.Key, url = s.Value,
                packages = contract.Hosts.Sum(h => h.Pins.Count(p => p.Source == s.Key)) }),
            connections = PackageSources().Where(s => !s.Archived).Select(s => new { s.Name, s.Id, s.Location })
        };
    }

    private (HostContract Contract, string Folder) ValidateSelection(HostSelection selection)
    {
        if (selection?.Sources is null || selection.Targets is null) throw new ArgumentException("Choose hosts and package sources.");
        var (contract, folder, revision) = FindContract(selection.Reference);
        if (selection.Revision != revision || !contract.Platforms.Contains(selection.Platform) ||
            !contract.Hosts.Select(h => h.Id).ToHashSet().SetEquals(selection.Targets.Keys) ||
            !contract.Sources.Keys.ToHashSet().SetEquals(selection.Sources.Keys))
            throw new ArgumentException("Review the matching images, platform and feeds again.");
        var names = selection.Targets.Values.Select(n => Label(n, "host")).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (names.Count != contract.Hosts.Length) throw new ArgumentException("Use a different name for each host.");
        return (contract, folder);
    }

    internal async Task<object> DiscoverHostsAsync(HostSelection selection, CancellationToken token)
    {
        await applicationGate.WaitAsync(token);
        try
        {
            if (selection is null) throw new ArgumentException("Choose application hosts.");
            if (selection.Custom is not null)
                return await DiscoverCustomAsync(selection.Custom, selection.Platform, token);
            var (contract, folder) = ValidateSelection(selection);
            // Empty IDs mean the user explicitly chose the displayed public source. Reuse an
            // anonymous connection on retry, never silently send an existing credential.
            foreach (var (key, url) in contract.Sources)
            {
                if (selection.Sources[key] != Guid.Empty) continue;
                var saved = PackageSources().FirstOrDefault(s => !s.Archived && !s.Authenticated && s.Location == url);
                saved ??= await CreateSourceAsync(new(key, FeedKind.NuGet, url), token);
                selection.Sources[key] = saved.Id;
            }
            var scans = await ScanHostsAsync(contract, folder, selection, token);
            ValidateSelection(selection);
            foreach (var host in contract.Hosts)
            {
                if (BaseImages().Any(b => !b.Archived && b.Reference == host.Image && b.Platforms.Contains(selection.Platform))) continue;
                RegisterBase(new(contract.Product + " " + selection.Targets[host.Id], host.Image, contract.Platforms));
            }
            return new
            {
                selection,
                hosts = scans.Select(s => new
                {
                    s.Host.Id, s.Enabled, s.Disabled, issues = CatalogIssues(s), features = s.Host.Id == contract.Primary || s.Host.Options != null ? s.Features : [], packages = s.Host.Pins,
                    assets = s.Host.Assets.Where(a => s.Host.Pins.Any(p => p.Optional && p.Id == a.PackageId))
                })
            };
        }
        finally { applicationGate.Release(); }
    }

    internal static (string[] Enabled, string[] Disabled) InspectHostShell(JsonNode? profile)
    {
        // ProjectProfile edits a single feature map. Keep that contract even though CShells also accepts lists.
        if (profile is not JsonObject root || root["CShells"] is not JsonObject section ||
            section["Shells"] is not JsonObject { Count: 1 } shells ||
            shells.Single().Value is not JsonObject shell || shell["Features"] is not JsonObject)
            throw new ArgumentException("The host profile must declare one shell with a feature map.");
        try
        {
            var definition = shell.Deserialize<ShellConfig>(ProfileJson)!;
            definition.Configuration ??= [];
            var builder = new ShellBuilder(shells.Single().Key).FromConfiguration(definition);
            // Pinned archives have not been opened yet. Only report confirmed failures and keep authored
            // choices separate from dependencies that the Designer adds after discovery.
            var inspection = ShellConfigurationInspector.Inspect(builder);
            if (inspection.Diagnostics.Any(d => !d.IsConditional && d.Code == "MissingValue"))
                throw new ArgumentException("The host shell configuration refers to a missing named value.");
            return (inspection.RequestedFeatures.Order(StringComparer.Ordinal).ToArray(),
                inspection.DisabledFeatures.Order(StringComparer.Ordinal).ToArray());
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            throw new ArgumentException("Check the feature map and named values in the host shell profile.");
        }
    }

    private async Task<HostScan[]> ScanHostsAsync(HostContract contract, string folder, HostSelection selection, CancellationToken token)
    {
        var sources = PackageSources().Where(s => !s.Archived).ToDictionary(s => s.Id);
        if (selection.Sources.Values.Any(id => !sources.ContainsKey(id))) throw new ArgumentException("Select active sources and discover packages again.");
        var rules = SourceRules();
        foreach (var pin in contract.Hosts.SelectMany(host => host.Pins))
        {
            var source = sources[selection.Sources[pin.Source]];
            if (PackageInTrash(source, pin.Selection)) throw new ArgumentException($"Restore {pin.Id} from Trash first.");
            var rule = MatchingRule(rules, pin.Id);
            if (rule is not null && rule.Pattern != "*" && rule.SourceId != source.Id)
                throw new ArgumentException($"Choose the configured trusted source for {pin.Id}.");
        }
        var scans = new List<HostScan>();
        foreach (var host in contract.Hosts)
        {
            var (enabled, disabled) = InspectHostShell(JsonNode.Parse(File.ReadAllBytes(Path.Combine(folder, host.Id, "shells.json"))));
            var archives = new System.Collections.Concurrent.ConcurrentDictionary<string, string>();
            await Parallel.ForEachAsync(host.Pins, new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = 6 },
                async (pin, ct) =>
                {
                    var source = sources[selection.Sources[pin.Source]];
                    var path = await AcquirePackageAsync(source, pin.Selection, ct);
                    if (HashPackage(path) != "sha512:" + pin.Sha512 || !SamePackage(ReadPackage(path), pin.Selection))
                        throw new ArgumentException($"The bytes for {pin.Id} {pin.Version} from {source.Name} do not match this host. Check the source.");
                    archives[pin.Id] = path;
                });
            var metadata = host.Pins.Select(pin => InspectArchive(pin.Archive, archives[pin.Id], options: host.Options, contract: contract)).ToArray();
            var features = metadata.SelectMany(p => p.Features)
                .OrderBy(f => f.Id, StringComparer.Ordinal).ToArray();
            if (features.GroupBy(f => f.Id).FirstOrDefault(g => g.Count() > 1) is { } duplicate)
                throw new ArgumentException($"{host.Label} · Choose one provider for {duplicate.Key} from {string.Join(", ", duplicate.Select(f => f.PackageId))} and discover again.");
            scans.Add(new(host, enabled, disabled, FeatureDependencies.ResolveNames(features), new(archives), Diagnostics: ManifestIssues(host.Label, metadata).ToArray()));
        }
        return scans.ToArray();
    }
}
