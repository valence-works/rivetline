using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ValenceWorks.Rivetline.Studio;

internal sealed record ApplicationDesign(HostSelection Selection, string Id, string Name, string Version,
    string Baseline, string Extended, string Capability, string Description, MappedContribution[] Contributions,
    string BaselineTemplate, string ExtendedTemplate, bool Readiness);
internal sealed record MappedContribution(string Title, string Target, string[] Features, FeatureSetting[] Settings, string[] Assets);

internal sealed partial class Workspace
{
    internal async Task<object> ReviewExportAsync(Guid id, CancellationToken token)
    {
        FileStream input;
        lock (edits)
        {
            if (preparedApplication?.Id != id) throw new ArgumentException("Review the current export first.");
            input = File.Open(preparedApplication.Path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        }
        await using (input) return await ReviewApplicationAsync(input, token);
    }

    internal Task<object> CreateApplicationAsync(ApplicationDesign draft, CancellationToken token) =>
        PrepareExportAsync(async (inputs, ct) =>
        {
            CheckIdentity(draft.Id, draft.Version);
            if (draft.Contributions is not { Length: > 0 and <= 64 }) throw new ArgumentException("Add at least one contribution.");
            var (contract, folder) = ValidateSelection(draft.Selection);
            if (contract.Hosts.Any(host => !BaseImages().Any(b => !b.Archived && b.Reference == host.Image &&
                    b.Platforms.Contains(draft.Selection.Platform))))
                throw new ArgumentException("A selected image is unavailable. Review the hosts and connect again.");
            var scans = await ScanHostsAsync(contract, folder, draft.Selection, ct);
            var profile = Path.Combine(inputs, "profile");
            Directory.CreateDirectory(profile);
            var author = new ApplicationAuthor(draft, contract, profile);
            foreach (var scan in scans)
                await author.StageHostAsync(scan, folder, ct);
            ValidateSelection(draft.Selection);
            var selection = author.WriteDeclarations(scans);
            var source = OpenBundleSource(inputs);
            return (source, source.PlanBundle(selection, fromFolder: true));
        }, token);

    // Compile an editable design to the same Keelchart documents and SDK recipe that imports use.
    // Only IDs are selected by the browser. Bytes, hashes, destinations and settings come from
    // inspected packages and the worker's pinned host definition.
    private sealed class ApplicationAuthor(ApplicationDesign design, HostContract contract, string profile)
    {
        private readonly List<TargetRecipe> recipes = [];
        private readonly List<object> targets = [];
        private readonly List<object> hosts = [];
        private string Revision => contract.Source.Revision;
        private string HostId(string target) => design.Id + "/" + target;
        private string CatalogId => design.Id + ".features";
        private string PresetId => design.Id + "/baseline";

        private void Save(string file, object data) =>
            File.WriteAllText(Path.Combine(profile, file), JsonSerializer.Serialize(data, ProfileJson) + "\n");

        internal async Task StageHostAsync(HostScan scan, string folder, CancellationToken token)
        {
            var host = scan.Host;
            var id = host.Id;
            var context = Path.Combine(profile, id);
            var packageFeed = $"archives/{id}/{host.PackageSource}";
            var inventory = id + "/" + host.PackageSource[..host.PackageSource.LastIndexOf('/')] + "/nuplane.lock.json";
            var stock = host.Pins.Where(p => !p.Optional).ToArray();
            Directory.CreateDirectory(Path.Combine(profile, packageFeed));
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(profile, inventory))!);
            foreach (var file in Directory.EnumerateFiles(Path.Combine(folder, id)))
                await DistributionFiles.CopyAsync(file, Path.Combine(context, Path.GetFileName(file)), token);
            foreach (var pin in host.Pins)
                await DistributionFiles.CopyAsync(scan.Archives[pin.Id], Path.Combine(profile, packageFeed, pin.Selection.FileName), token);
            foreach (var asset in host.Assets.Where(a => stock.Any(p => p.Id == a.PackageId)))
            {
                var destination = Path.Combine(context, ApplicationProfile.Relative(asset.Destination));
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                using var package = ZipFile.OpenRead(scan.Archives[asset.PackageId]);
                var entry = package.GetEntry(asset.Entry) ?? throw new ArgumentException($"Missing assembly in {asset.PackageId}.");
                entry.ExtractToFile(destination);
                if (await DistributionFiles.HashAsync(destination, token) != "sha256:" + asset.Sha256)
                    throw new ArgumentException($"Changed assembly in {asset.PackageId}.");
            }

            const string epoch = "1970-01-01T00:00:00Z";
            Save(inventory, new { schemaVersion = "2.0", generatedAt = epoch, packages = stock.Select(p =>
                new { p.Id, p.Version, feed = p.Source, hash = "sha512:" + p.Sha512, timestamp = epoch }) });
            var digest = await DistributionFiles.SnapshotAsync(context, Path.Combine(profile, ".snapshots", id), token);
            recipes.Add(new(id, design.Selection.Platform, host.Image, id, PackageFeed: packageFeed,
                PackageInventory: inventory, AllowPrerelease: true));
            targets.Add(new { id, host = HostId(id), design.Selection.Platform, baseImage = host.Image,
                contextSha256 = digest[7..], host.PackageSource, packages = stock.Select(p => p.Archive), scan.Enabled, scan.Disabled });
            var features = scan.Features.Select(f => new { f.Id, f.ManifestId, f.PackageId, f.Requires, f.PublicBooleanSettings }).Cast<object>().ToList();
            foreach (var name in scan.Enabled.Concat(scan.Disabled).Except(scan.Features.Select(f => f.Id)))
                features.Add(new { id = name, manifestId = (string?)null, packageId = (string?)null,
                    requires = Array.Empty<string>(), publicBooleanSettings = Array.Empty<string>() });
            hosts.Add(new { id = HostId(id), available = host.Pins.Where(p => p.Optional).Select(p => p.Archive), features });
        }

        private object Map(string contribution, MappedContribution mapping, HostScan[] scans)
        {
            var scan = scans.SingleOrDefault(h => h.Host.Id == mapping.Target)
                ?? throw new ArgumentException("Choose a host for each contribution.");
            if (mapping.Features is not { Length: > 0 and <= 128 } || mapping.Settings is null || mapping.Assets is null ||
                mapping.Features.Distinct().Count() != mapping.Features.Length ||
                mapping.Features.Except(scan.Features.Select(f => f.Id)).Any() || mapping.Features.Intersect(scan.Enabled).Any() ||
                mapping.Settings.DistinctBy(s => (s.Feature, s.Name)).Count() != mapping.Settings.Length ||
                mapping.Settings.Any(s => !s.Value || !scan.Enabled.Contains(s.Feature)) ||
                mapping.Settings.Any(s => !scan.Features.Any(f => f.Id == s.Feature && f.PublicBooleanSettings.Contains(s.Name))))
                throw new ArgumentException("Map each contribution to discovered features and public settings on its host.");
            var ids = scan.Features.Where(f => mapping.Features.Contains(f.Id)).Select(f => f.PackageId).ToHashSet();
            var packages = scan.Host.Pins.Where(p => p.Optional && ids.Contains(p.Id)).Select(p => p.Archive).ToArray();
            var expected = scan.Host.Assets.Where(a => packages.Any(p => p.Id == a.PackageId) &&
                (a.RequiredBy is null || mapping.Features.Contains(a.RequiredBy))).ToArray();
            var assets = expected.Where(a => mapping.Assets.Contains(a.Entry))
                .Select(a => new { a.PackageId, a.Entry, a.Destination, a.Sha256 }).ToArray();
            if (assets.Length != mapping.Assets.Length || mapping.Assets.Except(assets.Select(a => a.Entry)).Any() ||
                expected.Any(a => a.RequiredBy is not null && !mapping.Assets.Contains(a.Entry)))
                throw new ArgumentException("Include the required assemblies for the selected feature packages.");
            return new { contribution, target = mapping.Target, host = HostId(mapping.Target), packages,
                mapping.Features, mapping.Settings, assets };
        }

        internal BundleDraft WriteDeclarations(HostScan[] scans)
        {
            var capability = Label(design.Capability, "capability");
            var baseline = Label(design.Baseline, "baseline preset");
            var extended = Label(design.Extended, "extended preset");
            if (string.Equals(baseline, extended, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Give each preset a distinct name.");
            var labels = new Dictionary<string, BundleContributionLabel>();
            var rules = new List<object>();
            foreach (var entry in design.Contributions)
            {
                var name = Label(entry.Title, "contribution");
                if (labels.Values.Any(l => l.Title.Equals(name, StringComparison.OrdinalIgnoreCase)))
                    throw new ArgumentException("Give each contribution a distinct name.");
                var key = CatalogId + "/part-" + (labels.Count + 1);
                labels.Add(key, new(name, null));
                rules.Add(Map(key, entry, scans));
            }
            var capId = CatalogId + "/capability";
            var preset = design.Id + "-baseline";
            var extendedId = design.Id + "-extended";
            var app = new ApplicationProfile(preset, baseline, "", contract.Primary, design.Selection.Targets,
                "baseline", "extended", capability, design.Description, "", JsonSerializer.SerializeToNode(labels, ProfileJson)!.AsObject(),
                contract.Manifest, contract.RuntimeKind, contract.AssetDirectory, "local." + design.Id,
                design.Readiness ? contract.Readiness : null);
            Save("application.json", app);
            Save("recipe.json", new { schemaVersion = 1, contract.Source, targets = recipes });
            object Pin(string file, string id, string revision, object declaration)
            {
                Save(file + ".json", declaration);
                return new { id, revision, sha256 = Fingerprint(File.ReadAllBytes(Path.Combine(profile, file + ".json"))) };
            }
            var catalog = Pin("catalog", CatalogId, design.Version, new { id = CatalogId, revision = design.Version,
                capabilities = new[] { new { id = capId, title = capability, contributions = labels.Keys } },
                contributions = labels.Keys.Select(id => new { id, revision = design.Version, requires = Array.Empty<string>() }) });
            var basePin = Pin("preset", PresetId, Revision, new { id = PresetId, revision = Revision, targets });
            var inventory = Pin("inventory", design.Id + "/manifests", Revision, new { id = design.Id + "/manifests", revision = Revision, hosts });
            var mappings = Pin("mappings", design.Id + "/bindings", Revision, new { id = design.Id + "/bindings",
                revision = Revision, catalogId = CatalogId, catalogRevision = design.Version, presetId = PresetId, presetRevision = Revision, rules });
            void Intent(string key, string[] capabilities) => Save(key + ".json", new { schema = "keelchart/pilot-1", catalog,
                preset = basePin, mappings, inventory, capabilities, remove = Array.Empty<string>(), settings = Array.Empty<object>(), enable = Array.Empty<string>() });
            Intent(app.Baseline, []);
            Intent(app.Reference, [capId]);
            return new(null, design.Id, design.Name, design.Version, baseline, app.Description, app.Targets, capability,
                design.Description, "", labels, design.Readiness, [], [],
                [new(extendedId, design.Version, extended, design.Description, null, null, true)], [],
                [new(Label(design.BaselineTemplate, "template"), Preset: preset, Recommended: true),
                 new(Label(design.ExtendedTemplate, "template"), Preset: extendedId + "@" + design.Version)]);
        }
    }
}
