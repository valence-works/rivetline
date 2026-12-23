using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ValenceWorks.Rivetline.Studio;

internal sealed record ApplicationDesign(HostSelection Selection, string Id, string Name, string Version,
    string Baseline, string Extended, string Capability, string Description, MappedContribution[] Contributions,
    string BaselineTemplate, string ExtendedTemplate, bool Readiness,
    Dictionary<string, string[]>? Enabled = null, string[]? OtherCapabilities = null, DesignedPreset[]? OtherPresets = null,
    Guid? GitRepositoryId = null);
internal sealed record DesignedPreset(string Name, int[] Capabilities);
internal sealed record MappedContribution(string Title, string Target, string[] Features, FeatureSetting[] Settings, string[] Assets, int Group = 0);

internal sealed partial class Workspace
{
    internal async Task<object> ReviewExportAsync(Guid id, CancellationToken token, Guid? from = null)
    {
        FileStream input;
        lock (edits)
        {
            if (preparedApplication?.Id != id) throw new ArgumentException("Review the current export first.");
            input = File.Open(preparedApplication.Path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        }
        await using (input) return await ReviewApplicationAsync(input, token, from);
    }

    internal Task<object> CreateApplicationAsync(ApplicationDesign draft, CancellationToken token, GitRecipes? git = null) =>
        PrepareExportAsync(async (inputs, ct) =>
        {
            CheckIdentity(draft.Id, draft.Version);
            if (draft.Id.Length > 50) throw new ArgumentException("Choose an application ID up to 50 characters.");
            if (draft.Contributions is not { Length: > 0 and <= 64 }) throw new ArgumentException("Add at least one contribution.");
            HostContract contract;
            HostScan[] scans;
            string? folder = null;
            if (draft.Selection?.Custom is not null)
            {
                var inspected = InspectDesign(draft.Selection, ct);
                if (inspected.Revision != draft.Selection.Revision || draft.Enabled is null ||
                    !draft.Enabled.Keys.ToHashSet().SetEquals(draft.Selection.Targets.Keys) ||
                    draft.Enabled.Values.Any(features => features is null))
                    throw new ArgumentException("The selected hosts or packages changed. Discover their features again.");
                contract = inspected.Contract;
                scans = inspected.Scans.Select(scan => WithBaseline(scan, draft.Enabled[scan.Host.Id])).ToArray();
            }
            else
            {
                if (draft.Selection is null) throw new ArgumentException("Select the application hosts.");
                (contract, folder) = ValidateSelection(draft.Selection);
                scans = await ScanHostsAsync(contract, folder, draft.Selection, ct);
            }
            if (contract.Hosts.Any(host => !BaseImages().Any(b => !b.Archived && b.Reference == host.Image &&
                    b.Platforms.Contains(draft.Selection.Platform))))
                throw new ArgumentException("A selected image is unavailable. Review the hosts and connect again.");
            if (draft.GitRepositoryId is { } link)
            {
                if (git is null) throw new ArgumentException("Git sync is disabled. Continue without a repository.");
                contract = contract with { Source = await git.ResolveSourceAsync(link, ct) };
            }
            var profile = Path.Combine(inputs, "profile");
            Directory.CreateDirectory(profile);
            var author = new ApplicationAuthor(draft, contract, profile);
            foreach (var scan in scans)
                await author.StageHostAsync(scan, folder, ct);
            if (folder is not null) ValidateSelection(draft.Selection);
            var selection = author.WriteDeclarations(scans);
            var source = OpenBundleSource(inputs);
            var plan = source.PlanBundle(selection, fromFolder: true);
            return (source, author.IncludeChoices(plan, source.PilotPin()));
        }, token);

    // Compile an editable design to the same Keelchart documents and SDK recipe that imports use.
    // Only IDs are selected by the browser. Bytes, hashes, destinations and settings come from
    // inspected packages and the worker's pinned host definition.
    private static string HostDockerfile(string directory, string packages, string desired, string shell) => $"""
        FROM rivetline-base
        COPY --from=rivetline-packages / /{directory}/{packages}/
        COPY {directory}/nuplane.lock.json {directory}/{desired} /{directory}/
        COPY shells.json /{shell}/shells.json

        """;

    private sealed class ApplicationAuthor(ApplicationDesign design, HostContract contract, string profile)
    {
        private readonly List<TargetRecipe> recipes = [];
        private readonly List<object> targets = [];
        private readonly List<object> hosts = [];
        private string Revision => design.Version;
        private string HostId(string target) => design.Id + "/" + target;
        private string CatalogId => design.Id + ".features";
        private string PresetId => design.Id + "/baseline";

        private void Save(string file, object data) =>
            File.WriteAllText(Path.Combine(profile, file), JsonSerializer.Serialize(data, ProfileJson) + "\n");

        internal async Task StageHostAsync(HostScan scan, string? folder, CancellationToken token)
        {
            var host = scan.Host;
            var id = host.Id;
            var context = Path.Combine(profile, id);
            var packageFeed = $"archives/{id}/{host.PackageSource}";
            var inventory = id + "/" + host.PackageSource[..host.PackageSource.LastIndexOf('/')] + "/nuplane.lock.json";
            var stock = host.Pins.Where(p => !p.Optional).ToArray();
            Directory.CreateDirectory(Path.Combine(profile, packageFeed));
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(profile, inventory))!);
            if (folder is null)
                GenerateContext(design.Selection.Custom!.Hosts.Single(h => h.Id == id), scan, stock, context);
            else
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
                new { p.Id, p.Version, feed = host.Options?.FeedName ?? p.Source, hash = "sha512:" + p.Sha512, timestamp = epoch }) });
            var digest = await DistributionFiles.SnapshotAsync(context, Path.Combine(profile, ".snapshots", id), token);
            recipes.Add(new(id, design.Selection.Platform, host.Image, id, PackageFeed: packageFeed,
                PackageInventory: inventory, AllowPrerelease: true));
            targets.Add(new { id, host = HostId(id), design.Selection.Platform, baseImage = host.Image,
                contextSha256 = digest[7..], host.PackageSource, packages = stock.Select(p => p.Archive), scan.Enabled, scan.Disabled });
            var features = scan.Features.Select(f => new { f.Id, f.ManifestId, f.PackageId, f.Requires, f.PublicBooleanSettings }).Cast<object>().ToList();
            foreach (var name in scan.Enabled.Concat(scan.Disabled).Concat(scan.Provided ?? []).Distinct().Except(scan.Features.Select(f => f.Id)))
                features.Add(new { id = name, manifestId = (string?)null, packageId = (string?)null,
                    requires = Array.Empty<string>(), publicBooleanSettings = Array.Empty<string>() });
            hosts.Add(new { id = HostId(id), available = host.Pins.Where(p => p.Optional).Select(p => p.Archive), features });
        }


        // A custom host implements the CShells / Nuplane directory convention. Only validated
        // directory segments enter COPY instructions. No scripts or build steps come from the form.
        private void GenerateContext(DesignedHost host, HostScan scan, HostPin[] stock, string context)
        {
            var flags = scan.Enabled.ToDictionary(name => name, _ => new object());
            Save(host.Id + "/shells.json", new JsonObject
            {
                ["CShells"] = new JsonObject { ["Shells"] = new JsonObject
                {
                    [host.Options.Shell] = new JsonObject { ["Name"] = host.Options.Shell, ["Features"] = JsonSerializer.SerializeToNode(flags) }
                } }
            });
            Save($"{host.Id}/{host.ProfileDirectory}/{host.Options.DesiredFile}", new
            {
                schemaVersion = "1.0", generatedAtUtc = "1970-01-01T00:00:00Z",
                packages = stock.Select(p => new { p.Id, p.Version, sourceHint = host.Options.FeedName })
            });
            File.WriteAllText(Path.Combine(context, "Dockerfile"), HostDockerfile(host.ProfileDirectory,
                host.PackageFolder, host.Options.DesiredFile, host.ShellDirectory));
        }

        private string[] PartIds(int group) => design.Contributions.Select((entry, index) => (entry, index))
            .Where(item => item.entry.Group == group).Select(item => CatalogId + "/part-" + (item.index + 1)).ToArray();

        internal BundlePlan IncludeChoices(BundlePlan plan, string pin)
        {
            var caps = (design.OtherCapabilities ?? []).Select((name, i) =>
                new LocalCapability($"{design.Id}-cap-{i + 1}", design.Version, Label(name, "capability"), PartIds(i + 1), pin)).ToArray();
            var presets = plan.Manifest.Presets.ToList();
            var templates = plan.Manifest.Templates.ToList();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { plan.Profile.Name, presets.Single().Name };
            if (design.OtherPresets is { Length: > 31 }) throw new ArgumentException("Choose up to 31 additional presets.");
            foreach (var item in design.OtherPresets ?? [])
            {
                if (item?.Capabilities is not { Length: > 0 } selected || selected.Distinct().Count() != selected.Length ||
                    selected.Any(i => i < 0 || i > caps.Length) || !names.Add(Label(item.Name, "preset")))
                    throw new ArgumentException("Give each preset a distinct name and choose its capabilities.");
                var id = $"{design.Id}-preset-{presets.Count}";
                var choices = selected.Where(i => i > 0).Select(i => caps[i - 1]).ToArray();
                var name = Label(item.Name, "preset");
                presets.Add(new(id, design.Version, name, null,
                    new(plan.Profile.Preset, selected.Contains(0), Capabilities: choices.Length > 0 ? choices : null)));
                templates.Add(new(name, Preset: id + "@" + design.Version));
            }
            return plan with { Manifest = plan.Manifest with { Templates = templates.ToArray(), Presets = presets.ToArray(),
                Library = caps.Length > 0 ? new([], caps, []) : null } };
        }

        private object Map(string contribution, MappedContribution mapping, HostScan[] scans)
        {
            var scan = scans.SingleOrDefault(h => h.Host.Id == mapping.Target)
                ?? throw new ArgumentException("Choose a host for each contribution.");
            if (mapping.Features is not { Length: > 0 and <= 128 } || mapping.Settings is null || mapping.Assets is null ||
                mapping.Features.Distinct().Count() != mapping.Features.Length ||
                mapping.Features.Except(scan.Features.Select(f => f.Id)).Except(scan.Provided ?? []).Any() || mapping.Features.Intersect(scan.Enabled).Any() ||
                mapping.Settings.DistinctBy(s => (s.Feature, s.Name)).Count() != mapping.Settings.Length ||
                mapping.Settings.Any(s => !s.Value || !scan.Enabled.Contains(s.Feature)) ||
                mapping.Settings.Any(s => !scan.Features.Any(f => f.Id == s.Feature && f.PublicBooleanSettings.Contains(s.Name))))
                throw new ArgumentException("Map each contribution to discovered features and public settings on its host.");
            var required = FeatureDependencies.FromScan(scan).RequiredFeatures(mapping.Features);
            var ids = RequiredPins(scan, mapping.Features);
            var packages = scan.Host.Pins.Where(p => p.Optional && ids.Contains(p.Id)).Select(p => p.Archive).ToArray();
            var expected = scan.Host.Assets.Where(a => packages.Any(p => p.Id == a.PackageId) &&
                (a.RequiredBy is null || required.Contains(a.RequiredBy))).ToArray();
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
            var groups = design.OtherCapabilities ?? [];
            if (groups.Length > 31 || groups.Select(name => Label(name, "capability")).Append(capability)
                    .Distinct(StringComparer.OrdinalIgnoreCase).Count() != groups.Length + 1 ||
                design.Contributions.Any(c => c is null) ||
                !design.Contributions.Select(c => c.Group).ToHashSet().SetEquals(Enumerable.Range(0, groups.Length + 1)))
                throw new ArgumentException("Choose a distinct name and at least one mapping for each capability.");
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
            var additional = contract.Hosts.Where(h => h.Id != contract.Primary && h.Options is not null)
                .ToDictionary(h => h.Id, h => h.Options!);
            var app = new ApplicationProfile(preset, baseline, "", contract.Primary, design.Selection.Targets,
                "baseline", "extended", capability, design.Description, "", JsonSerializer.SerializeToNode(labels, ProfileJson)!.AsObject(),
                contract.Manifest, contract.RuntimeKind, contract.AssetDirectory, "local." + design.Id,
                design.Readiness ? contract.Readiness : null, additional.Count == 0 ? null : additional,
                contract.Hosts.Single(h => h.Id == contract.Primary).Options,
                design.Selection.Custom is null ? null : scans.ToDictionary(scan => HostId(scan.Host.Id),
                    scan => PackageEdges(scan.Host.Pins)));
            Save("application.json", app);
            Save("recipe.json", new DistributionRecipe(1, contract.Source, recipes, new(design.Id, design.Version)));
            object Pin(string file, string id, string revision, object declaration)
            {
                Save(file + ".json", declaration);
                return new { id, revision, sha256 = Fingerprint(File.ReadAllBytes(Path.Combine(profile, file + ".json"))) };
            }
            var catalog = Pin("catalog", CatalogId, design.Version, new { id = CatalogId, revision = design.Version,
                capabilities = new[] { new { id = capId, title = capability, contributions = PartIds(0) } },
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
