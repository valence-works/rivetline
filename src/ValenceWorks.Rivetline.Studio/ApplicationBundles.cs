using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ValenceWorks.Rivetline.Studio;

internal sealed record BundleConfirmation(Guid Review, string Sha256,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? Previous = null);
internal sealed record ApplicationFile(string Path, string Sha256, int Mode);
internal sealed record ApplicationBundle(string Schema, string Id, string Version, string Name, string PlannerRevision,
    HostTemplate[] Templates, SavePreset[] Presets, ApplicationFile[] Files,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] BundleLibrary? Library = null);
internal sealed record BundleLibrary(LocalContribution[] Contributions, LocalCapability[] Capabilities, LocalHostMapping[] Mappings);
internal sealed record ApplicationTarget(string Name, string Platform, string BaseImage, bool Embedded, int Packages);
internal sealed record ApplicationVariant(string Name, string? Revision, ApplicationTarget[] Targets, string? Repository = null);
internal sealed record ApplicationSummary(string Id, string Version, string Name, string Sha256, string PlannerRevision,
    string[] Templates, string[] Presets, string Capability, string[] Contributions, ApplicationVariant[] Variants,
    string[]? AdditionalCapabilities = null, string[]? HostMappings = null, CatalogIssue[]? CatalogIssues = null);
internal sealed record InstalledBundle(ApplicationSummary Summary, HostTemplate[] Templates, LocalPreset[] Presets)
{
    internal string PlannerRevision => Summary.PlannerRevision;
}

internal sealed partial class Workspace
{
    private sealed record ActiveApplication(string ProfileRoot, string PairRoot, ApplicationProfile? Profile, InstalledBundle? Bundle);
    private sealed record PendingApplication(BundleConfirmation Confirmation, ApplicationProfile Profile, InstalledBundle Bundle);

    private readonly SemaphoreSlim applicationGate = new(1, 1);
    private volatile PendingApplication? pendingApplication;
    private string ApplicationDirectory => Path.Combine(applicationRoot, "application");
    private string ReviewDirectoryPath => Path.Combine(applicationRoot, ".application-review");
    private static string PlannerRoot(IConfiguration config) => Path.GetFullPath(
        (config.GetValue("Cloud:Enabled", false) ? config["Cloud:PlannerRoot"] ?? config["Cloud:ApplicationProfile"] : config["RIVETLINE_KEELCHART"]) ?? "/keelchart");
    private string? PlannerRevision => File.Exists(Path.Combine(planner, "cli", "keelchart.dll")) && File.Exists(Path.Combine(planner, "revision"))
        ? File.ReadAllText(Path.Combine(planner, "revision")).Trim() : null;

    private static ActiveApplication LoadApplication(IConfiguration config)
    {
        var mount = PlannerRoot(config);
        var pairs = Path.GetFullPath(config["RIVETLINE_COMPOSITION_PAIRS"] ?? "/composition-pairs");
        if (config.GetValue("Cloud:Enabled", false))
        {
            // The executable always comes from the operator mount. A saved version supplies data only.
            if (config["Cloud:ApplicationKey"] is { } key && key != "foundation")
            {
                if (key is "generic" or "draft") return new(mount, pairs, null, null);
                var installed = Path.Combine(ApplicationRoot(config), "application");
                var record = Path.Combine(installed, "installed.json");
                if (!File.Exists(record)) throw new ArgumentException("Choose an available application in this workspace.");
                var directory = Path.Combine(installed, "profile");
                return new(directory, Path.Combine(installed, "pairs"), ApplicationProfile.Load(directory), Read<InstalledBundle>(record));
            }
            var operatorRoot = config["Cloud:ApplicationProfile"] ?? mount;
            var hosted = config["Cloud:ApplicationProfile"] is { Length: > 0 } ? ApplicationProfile.Load(operatorRoot) : null;
            return new(operatorRoot, pairs, hosted, null);
        }
        var profile = ApplicationProfile.Load(mount);
        var folder = Path.Combine(Path.GetFullPath(config["RIVETLINE_WORKSPACE"] ?? "/workspace"), "application");
        var receipt = Path.Combine(folder, "installed.json");
        if (profile is not null || !File.Exists(receipt)) return new(mount, pairs, profile, null);
        var data = Path.Combine(folder, "profile");
        return new(data, Path.Combine(folder, "pairs"), ApplicationProfile.Load(data), Read<InstalledBundle>(receipt));
    }

    internal object BundleStatus() => new
    {
        pending = pendingApplication is { } review ? new { review.Confirmation, review.Bundle.Summary } : null,
        installed = active.Bundle?.Summary, mounted = application is not null && active.Bundle is null,
        ready = PilotReady, plannerRevision = PlannerRevision, hostTemplates = templatePolicy.Items is not null
    };

    private void CheckInstall(string? revision = null)
    {
        if (application is not null || Directory.Exists(ApplicationDirectory))
            throw new ArgumentException("This worker already has an application. Use a separate generic workspace to install another.");
        if (PlannerRevision is not { Length: > 0 } plannerRevision || revision is not null && plannerRevision != revision)
            throw new ArgumentException("This bundle requires a matching Keelchart planner. Ask the worker operator to mount the reviewed revision.");
        if (Definitions().Length != 0 || ReadDirectory<RegisterHostPair>(RegisteredPairs).Any() ||
            Editions().Any(e => e.Composition is not null) || LocalCapabilities().Length != 0 || LocalMappings().Length != 0 || Contributions().Length != 0)
            throw new ArgumentException("This workspace already contains application definitions. Install into a clean workspace first, then restore its backup.");
    }

    // One staged review per local worker. Only the exact preview can be activated, by a single directory rename.
    internal async Task<object> ReviewApplicationAsync(Stream body, CancellationToken token, Guid? from = null)
    {
        await applicationGate.WaitAsync(token);
        var stage = ReviewDirectoryPath;
        try
        {
            lock (edits) CheckInstall();
            if (pendingApplication is not null)
                throw new ArgumentException("Another bundle is awaiting confirmation. Reopen Application to install or discard it.");
            if (Directory.Exists(stage)) Directory.Delete(stage, true);
            Directory.CreateDirectory(stage);
            var upload = Path.Combine(stage, "upload.zip");
            await using (var file = File.Create(upload))
                await body.CopyToAsync(file, token);
            var digest = await DistributionFiles.HashAsync(upload, token);
            var manifest = await ExtractApplicationAsync(upload, stage, token);
            if (cloudLibrary)
            {
                ValidateCloudBundle(stage, manifest);
                File.Move(upload, Path.Combine(stage, "bundle.zip"));
            }
            else File.Delete(upload);

            var candidate = OpenBundleSource(stage);
            var bundle = await candidate.ValidateApplicationAsync(manifest, digest, token);
            // The versioned defaults live in the receipt. Subsequent user-defined presets stay in the workspace.
            if (Directory.Exists(candidate.PresetFolder)) Directory.Delete(candidate.PresetFolder, true);
            Write(Path.Combine(stage, "installed.json"), bundle);
            var confirmation = new BundleConfirmation(Guid.NewGuid(), digest, PreviousCatalog(manifest, from));
            token.ThrowIfCancellationRequested();
            if (cloudLibrary) Write(Path.Combine(stage, "confirmation.json"), confirmation);
            pendingApplication = new(confirmation, candidate.App, bundle);
            return new { confirmation, bundle.Summary };
        }
        catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException or
            JsonException or InvalidOperationException or NullReferenceException or KeyNotFoundException or FormatException or NotSupportedException)
        {
            throw new ArgumentException("The application ZIP is incomplete or invalid. Check its manifest, declarations, host inputs and available disk space.", error);
        }
        finally
        {
            if (pendingApplication is null) DistributionFiles.TryCleanup(() => Directory.Delete(stage, true));
            applicationGate.Release();
        }
    }

    private Workspace OpenBundleSource(string stage)
    {
        // Validate against an isolated workspace. The planner path is always supplied by the operator.
        var profileRoot = Path.Combine(stage, "profile");
        var profile = ApplicationProfile.Load(profileRoot) ?? throw new InvalidDataException();
        if (profile.Targets.Count is < 1 or > 16 || profile.Targets.Values.Any(string.IsNullOrWhiteSpace) ||
            string.IsNullOrWhiteSpace(profile.Name) || string.IsNullOrWhiteSpace(profile.Capability) ||
            string.IsNullOrWhiteSpace(profile.Manifest) || profile.Labels is null)
            throw new ArgumentException("Choose a complete application profile with named targets and package conventions.");
        return new Workspace(new ConfigurationManager
        {
            ["RIVETLINE_WORKSPACE"] = stage, ["RIVETLINE_KEELCHART"] = planner, ["RIVETLINE_SAMPLE"] = sample
        }, secrets, remote)
        {
            active = new(profileRoot, Path.Combine(stage, "pairs"), profile, null)
        };
    }

    internal async Task<object> FinishApplicationAsync(BundleConfirmation request, bool install, CancellationToken token)
    {
        await applicationGate.WaitAsync(token);
        try
        {
            if (pendingApplication is not { } review || request != review.Confirmation)
                throw new ArgumentException("This review is no longer current. Review the application ZIP again.");
            if (install)
            {
                lock (edits)
                {
                    CheckInstall(review.Bundle.PlannerRevision);
                    if (cloudLibrary)
                    {
                        token.ThrowIfCancellationRequested();
                        InstallCloudVersion(review);
                        pendingApplication = null;
                        return new { installed = true, key = review.Confirmation.Review };
                    }
                    var next = new ActiveApplication(Path.Combine(ApplicationDirectory, "profile"),
                        Path.Combine(ApplicationDirectory, "pairs"), review.Profile, review.Bundle);
                    token.ThrowIfCancellationRequested();
                    try { Directory.Move(ReviewDirectoryPath, ApplicationDirectory); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        throw new ArgumentException("Could not install this application. Check the workspace storage and try again.", error);
                    }
                    active = next;
                }
            }
            else DistributionFiles.TryCleanup(() => Directory.Delete(ReviewDirectoryPath, true));
            pendingApplication = null;
            return new { installed = install };
        }
        finally { applicationGate.Release(); }
    }

    private static readonly JsonSerializerOptions BundleJson = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    private async Task<ApplicationBundle> ExtractApplicationAsync(string path, string stage, CancellationToken token)
    {
        using var zip = ZipFile.OpenRead(path);
        if (zip.Entries.Count is < 2 or > 10000 || zip.GetEntry("bundle.json") is not { } manifest || manifest.Length > 4 * 1024 * 1024)
            throw new ArgumentException("Choose a Rivetline application ZIP containing bundle.json.");
        using var buffer = new MemoryStream();
        await CopyBackupEntryAsync(manifest, buffer, token);
        var bundle = JsonSerializer.Deserialize<ApplicationBundle>(buffer.ToArray(), BundleJson);
        if (bundle is not { Schema: "rivetline/application-1", Files.Length: > 0, Templates.Length: > 0 and <= 100,
            Presets.Length: <= 32, PlannerRevision.Length: > 0 } || bundle.Files.Length + 1 != zip.Entries.Count)
            throw new ArgumentException("The application manifest is incomplete or uses an unsupported format.");
        CheckIdentity(bundle.Id, bundle.Version);
        TemplateChoice.ValidateText(bundle.Name, null);
        if (string.IsNullOrWhiteSpace(bundle.Name)) throw new InvalidDataException();
        RecipeTemplatePolicy.ValidateItems(bundle.Templates);
        if (PlannerRevision != bundle.PlannerRevision)
            throw new ArgumentException("This bundle requires a matching Keelchart planner. Ask the worker operator to mount the reviewed revision.");

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var remaining = (cloudLibrary ? MaxCloudBundleBytes : MaxBackupBytes) - manifest.Length;
        var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
        foreach (var entry in zip.Entries)
            if (!entries.TryAdd(entry.FullName, entry))
                throw new ArgumentException("The ZIP contains duplicate file names.");
        foreach (var file in bundle.Files)
        {
            token.ThrowIfCancellationRequested();
            var name = ApplicationProfile.Relative(file.Path);
            var parts = name.Split('/');
            if (parts.Length is < 2 or > 32 || parts[0] is not ("profile" or "pairs") ||
                parts.Any(s => s.StartsWith('.') || s.Any(char.IsControl) || s.Equals("cli", StringComparison.OrdinalIgnoreCase)) ||
                !names.Add(name) || !entries.Remove(name, out var entry) || entry.Length > remaining ||
                ((entry.ExternalAttributes >> 16) & 0xf000) is not (0 or 0x8000) ||
                file.Mode is not (384 or 420 or 493))
                throw new ArgumentException(cloudLibrary ? "Use unique, regular application files within the 256 MiB limit." :
                    "Use unique, regular application files under profile/ or pairs/ within the 2 GiB limit.");
            if (parts[0] == "pairs")
            {
                if (parts.Length < 3) throw new InvalidDataException();
                CheckPairId(parts[1]);
            }
            if (parts.Length == (parts[0] == "pairs" ? 3 : 2) && entry.Length > MaxManifestBytes)
                throw new ArgumentException("A profile declaration exceeds 32 MiB.");
            remaining -= entry.Length;
            var target = Path.Combine(stage, name);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            await using (var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write))
                await CopyBackupEntryAsync(entry, output, token);
            if (await DistributionFiles.HashAsync(target, token) != "sha256:" + file.Sha256)
                throw new ArgumentException("An application file failed its SHA-256 check. Get a fresh copy from the publisher.");
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(target, (UnixFileMode)file.Mode);
        }
        return bundle;
    }

    private IEnumerable<T> ApplicationDefinitions<T>(string folder) =>
        ReadDirectory<T>(folder).Concat(active.Bundle is null ? [] :
            ReadDirectory<T>(Path.Combine(ApplicationDirectory, Path.GetFileName(folder))));

    private async Task<InstalledBundle> ValidateApplicationAsync(ApplicationBundle manifest, string digest, CancellationToken token)
    {
        _ = Presentation();
        var variants = new List<ApplicationVariant>();
        await ValidateVariantAsync(null);
        var pairs = HostPairs();
        if (pairs.Length > 16) throw new ArgumentException("Include up to 16 host pairs.");
        foreach (var pair in pairs)
        {
            await RegisterPairAsync(new(pair.Id, pair.Fingerprint), token);
            await ValidateVariantAsync(pair);
        }
        if (manifest.Library is { } library)
        {
            if (library is not { Contributions.Length: <= 256, Capabilities.Length: <= 128, Mappings.Length: <= 64 })
                throw new ArgumentException("The application library is missing definitions or exceeds the supported size.");
            // Requirements are exported before their consumers. Re-plan every declaration in isolation.
            foreach (var contribution in library.Contributions)
            {
                if (contribution?.Mapping is not { ReviewId: null, GraphSha256: null })
                    throw new ArgumentException("Only contributions mapped to packaged host inputs can travel with a bundle.");
                await ContributionAsync(contribution, true, token, installingBundle: true);
            }
            foreach (var capability in library.Capabilities) await PreviewCapabilityAsync(capability, token, save: true);
            foreach (var mapping in library.Mappings) await PreviewMappingAsync(mapping, token, save: true);
        }
        foreach (var preset in manifest.Presets)
            await SavePresetAsync(preset, token);
        var sources = TemplateSources().ToDictionary(s => s.Key);
        var templates = manifest.Templates.Select(t =>
        {
            if (t.BaseImage is not null || !sources.TryGetValue(t.Key, out var source) || !source.Available)
                throw new ArgumentException("Each application template must refer to an included preset or host pair.");
            return t.Name ?? source.Name;
        }).ToArray();
        var contributions = PilotDocument("catalog")["contributions"]!.AsArray().Select(c =>
        {
            var id = (string)c!["id"]!;
            return (string?)App.Labels[id]?["title"] ?? id;
        }).ToArray();
        var issues = new[] { App.Primary }.Concat(App.AdditionalTargets?.Keys.AsEnumerable() ?? [])
            .SelectMany(id => Discovery(null, id).Issues).ToArray();
        var summary = new ApplicationSummary(manifest.Id, manifest.Version, manifest.Name, digest, manifest.PlannerRevision,
            templates, [App.Name, .. manifest.Presets.Select(p => p.Name)], App.Capability,
            [.. contributions, .. Contributions().Select(c => c.Title)], variants.ToArray(),
            LocalCapabilities().Select(c => c.Title).ToArray(), LocalMappings().Select(m => m.Name).ToArray(), issues);
        return new(summary, manifest.Templates, Definitions());

        async Task ValidateVariantAsync(HostPair? pair)
        {
            var folder = CompositionDirectory(pair?.Id);
            var recipe = DistributionFiles.ReadSnapshot<DistributionRecipe>(File.ReadAllBytes(Path.Combine(folder, "recipe.json"))).Model;
            var baseline = await ReviewCompositionAsync(new(App.Preset, false, HostPair: pair?.Id), token);
            // Pair registration already verifies the reference composition.
            if (pair is null) await ReviewCompositionAsync(new(App.Preset, true), token);
            var targets = new List<ApplicationTarget>();
            foreach (var target in recipe.Targets)
            {
                if (target.BaseLayout is { } layout)
                    await OciImages.VerifyBaseAsync(Path.Combine(folder, layout), target.BaseImage.Split('@').Last(), target.Platform, token);
                var planned = baseline.Plan["targets"]!.AsArray().Single(t => (string?)t!["id"] == target.Name)!;
                targets.Add(new(App.Targets[target.Name], target.Platform, target.BaseImage, target.BaseLayout is not null,
                    planned["packages"]!.AsArray().Count));
            }
            variants.Add(new(pair?.Name ?? App.Name, recipe.Source?.Revision, targets.ToArray(), recipe.Source?.Repository));
        }
    }
}
