using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml;
using ValenceWorks.Rivetline.Studio.Hosting;

namespace ValenceWorks.Rivetline.Studio;

internal sealed record EditionInput(string Name, string Platform, bool HelloEnabled,
    Guid? BaseId = null, Guid? SourceId = null, IReadOnlyList<PackageSelection>? Packages = null, string? ShellsJson = null,
    Guid? DependencyReviewId = null, StartupInput? Startup = null, Composition? Composition = null);
internal sealed record EditionName(string Name);
internal sealed record Edition(Guid Id, string Name, string Platform, bool HelloEnabled,
    Guid BaseId = default, Guid SourceId = default, IReadOnlyList<PackageSelection>? Packages = null,
    string? ShellsJson = null, bool Archived = false, Guid? DependencyReviewId = null, StartupProfile? Startup = null, Composition? Composition = null);
internal enum BuildStatus { Queued, Running, Verified, Failed, Interrupted }
internal sealed partial record StudioBuild(Guid Id, Edition Edition, DateTimeOffset CreatedAt, BuildStatus Status,
    DistributionBuildPhase? Phase = null, string? Target = null, DistributionBuildReceipt? Receipt = null,
    DistributionBuildFailure? Failure = null, bool Archived = false, RuntimeValidation? RuntimeValidation = null, ImagePush? Push = null,
    IReadOnlyList<BuildLine>? Output = null);
internal sealed record Download(string Path, string ContentType, string Name);

internal sealed partial class Workspace(IConfiguration config, IFeedSecrets secrets, RemoteNuGet remote, RegistrySecrets? registrySecrets = null,
    WorkerFeatures? features = null, RecipeTemplatePolicy? recipeTemplates = null, bool canManageTemplates = true, bool connectionOwner = false)
{
    internal const string BaseImage = "ghcr.io/valence-works/cshells-host@sha256:8cd8e94028f5a67e62213ead22135ed3d2fedb2023b29a4292b588508ca14724";
    internal const string PackageId = "Nuplane.ImageBuilder.Examples.Hello";
    internal const string PackageVersion = "0.1.0-preview.2";
    private static string[] Platforms => ["linux/amd64", "linux/arm64"];
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = V1Names.Instance, WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };
    private readonly string root = Path.GetFullPath(config["RIVETLINE_WORKSPACE"] ?? "/workspace");
    private readonly string sample = Path.GetFullPath(config["RIVETLINE_SAMPLE"] ?? "/sample");
    private readonly object edits = new();

    internal object Settings => new
    {
        predictiveWorkers = hostedWorkspace && config.GetValue<bool>("Cloud:PredictiveWorkers"),
        application = Presentation(),
        approvedImages = hostedWorkspace ? approvedImages : null,
        approvedFeeds = hostedWorkspace ? approvedFeedEndpoints : null,
        applicationBundles = features?.ApplicationBundles == true,
        templates = TemplateSettings(),
        cloudConnections = hostedWorkspace,
        gitRecipes = hostedWorkspace ? connectionOwner && config.GetValue<bool>("Cloud:GitSync") : features?.GitSync == true,
        registryPublishing = hostedWorkspace ? connectionOwner && config.GetValue<bool>("Cloud:RegistryPublishing") : features?.RegistryPublishing == true,
        runtimeValidation = features?.RuntimeValidation == true,
        baseImage = BaseImage,
        baseVersion = "0.1.0-preview.3",
        platforms = Platforms,
        defaultPlatform = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? Platforms[1] : Platforms[0],
        permanentTrash = config.GetValue("RIVETLINE_STUDIO_WORKER", false),
        sampleSource = GetSource(Guid.Empty),
        package = new { id = PackageId, version = PackageVersion, source = "Bundled Hello sample" }
    };

    internal IReadOnlyList<Edition> Editions() =>
        ReadDirectory<Edition>(Path.Combine(root, "editions")).OrderBy(edition => edition.Name, StringComparer.OrdinalIgnoreCase).ToArray();

    internal Edition Create(EditionInput input) => Save(Guid.NewGuid(), input, creating: true);

    internal Edition Save(Guid id, EditionInput input) => Save(id, input, creating: false);

    internal Edition Duplicate(Guid id, string name)
    {
        var original = GetEdition(id);
        if (original.Archived)
            throw new ArgumentException("Restore this recipe before creating a variant.");
        if (original.Composition is { } intent)
            return Create(new EditionInput(name, original.Platform, false, Composition: intent with { Approval = null }));
        return Create(new EditionInput(name, original.Platform, original.HelloEnabled,
            original.BaseId, original.SourceId, original.Packages, original.ShellsJson, original.DependencyReviewId,
            original.Startup is { } startup ? new StartupInput(true, startup.Feeds.Select(feed =>
                new StartupFeedInput(feed.Id, feed.CredentialVariable, feed.Connected ? null : feed.Name,
                    feed.Connected ? null : feed.ServiceIndex)).ToArray(), startup.Packages) : null));
    }

    internal Edition GetEdition(Guid id) => Read<Edition>(EditionPath(id));

    internal Edition ArchiveEdition(Guid id, bool archived)
    {
        lock (edits)
        {
            var edition = GetEdition(id) with { Archived = archived };
            Write(EditionPath(id), edition);
            return edition;
        }
    }

    internal IReadOnlyList<StudioBuild> Builds() => AllBuilds().OrderByDescending(build => build.CreatedAt).ToArray();

    internal IReadOnlyList<StudioBuild> Builds(Guid edition)
    {
        GetEdition(edition);
        return AllBuilds().Where(build => build.Edition.Id == edition).OrderByDescending(build => build.CreatedAt).ToArray();
    }

    internal StudioBuild Build(Guid id)
    {
        // A shared workspace mount can briefly hide a record during a progress update.
        lock (edits) return Read<StudioBuild>(BuildPath(id));
    }

    internal async Task<StudioBuild> QueueBuildAsync(Guid edition, string? approval, CancellationToken token, PushRequest? push = null)
    {
        var recipe = GetEdition(edition);
        if (recipe.Archived)
            throw new ArgumentException("Restore this recipe before starting a build.");
        var build = new StudioBuild(Guid.NewGuid(), recipe, DateTimeOffset.UtcNow, BuildStatus.Queued);
        IEnumerable<string> targets = [TargetName(recipe.Name)];
        try
        {
            if (recipe.Composition is null && approval is not null)
                throw new ArgumentException("This recipe does not use a composition review.");
            if (recipe.Composition is { } intent)
            {
                var actual = await StageApprovedCompositionAsync(build, approval, token);
                targets = actual.Contexts.Keys;
            }
            lock (edits)
            {
                token.ThrowIfCancellationRequested();
                if (JsonSerializer.Serialize(recipe, Json) != JsonSerializer.Serialize(GetEdition(edition), Json))
                    throw new ArgumentException("The recipe changed. Reopen it before starting a build.");
                if (push is not null) build = build with { Push = PreparePush(push, targets, PushStatus.Waiting) };
                Save(build);
                return build;
            }
        }
        catch
        {
            DistributionFiles.TryCleanup(() => Directory.Delete(BuildDirectory(build.Id), true));
            throw;
        }
    }

    internal void Save(StudioBuild build)
    {
        lock (edits)
        {
            var path = BuildPath(build.Id);
            // Progress updates use a snapshot from the queue. Preserve the current Trash state.
            var archived = File.Exists(path) && Read<StudioBuild>(path).Archived;
            if (build.Push?.Status == PushStatus.Waiting && build.Status is BuildStatus.Failed or BuildStatus.Interrupted)
                build = build with { Push = build.Push with { Status = PushStatus.Skipped, Message = "Build did not complete." } };
            Write(path, build with { Archived = archived });
        }
    }

    internal StudioBuild ArchiveBuild(Guid id, bool archived)
    {
        lock (edits)
        {
            var build = Build(id) with { Archived = archived };
            if (archived && build.Push?.Active == true)
                throw new ArgumentException("Wait for the pending registry push to finish.");
            Write(BuildPath(id), build);
            return build;
        }
    }

    internal static Guid[] TrashIds(TrashBatchInput input) => input.Ids is { Length: > 0 }
        ? input.Ids.Distinct().ToArray()
        : throw new ArgumentException("Select at least one item to move to Trash.");

    internal static TrashBatchResult MoveToTrash(TrashBatchInput input, Action<Guid> archive)
    {
        var (moved, notMoved) = ApplyTrashBatch(TrashIds(input), id =>
        {
            archive(id);
            return true;
        });
        return new TrashBatchResult(moved, notMoved);
    }

    internal async Task<RestoreTrashResult> RestoreTrashAsync(RestoreTrashInput input, CancellationToken token,
        Func<Guid[], CancellationToken, Task<HashSet<Guid>>>? restoreHostedBuilds = null)
    {
        if (input.Items is not { Length: > 0 } || input.Items.Any(item => item is null))
            throw new ArgumentException("Select at least one item to restore from Trash.");

        var items = input.Items.Distinct().ToArray();
        HashSet<Guid>? hostedRestored = null;
        if (restoreHostedBuilds is not null)
        {
            var ids = items.Where(item => item.Kind == TrashItemKind.Build).Select(item => item.Id).ToArray();
            hostedRestored = ids.Length == 0 ? [] : await restoreHostedBuilds(ids, token);
        }

        var (restored, notRestored) = ApplyTrashBatch(items, item =>
        {
            switch (item.Kind)
            {
                case TrashItemKind.Recipe:
                    ArchiveEdition(item.Id, false);
                    break;
                case TrashItemKind.HostDefinition when features?.ApplicationBundles == true:
                    ArchiveDefinition(item.Id, false);
                    break;
                case TrashItemKind.BaseImage:
                    ArchiveBase(item.Id, false);
                    break;
                case TrashItemKind.PackageSource when item.Id != Guid.Empty:
                    ArchiveSource(item.Id, false);
                    break;
                case TrashItemKind.Build:
                    if (hostedRestored is not null)
                        return hostedRestored.Contains(item.Id);
                    ArchiveBuild(item.Id, false);
                    break;
                case TrashItemKind.PackageVersion when item.Package is not null:
                    ArchivePackage(item.Id, new PackageArchiveInput(item.Package, false));
                    break;
                default:
                    return false;
            }
            return true;
        });
        return new RestoreTrashResult(restored, notRestored);
    }

    private static (List<T> Succeeded, List<T> Failed) ApplyTrashBatch<T>(IEnumerable<T> items, Func<T, bool> apply)
    {
        var succeeded = new List<T>();
        var failed = new List<T>();
        foreach (var item in items)
        {
            bool applied;
            try
            {
                applied = apply(item);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or JsonException or XmlException)
            {
                applied = false;
            }
            (applied ? succeeded : failed).Add(item);
        }
        return (succeeded, failed);
    }

    // A worker can restart with fewer features. Settle unfinished work even when its
    // original service is disabled, without replaying a push or starting a new check.
    internal async Task RecoverAsync()
    {
        RecoverTrashDeletes();
        RecoverWorkspaceImports();
        // Confirmations are deliberately valid only for the lifetime of the reviewing worker.
        if (Directory.Exists(ReviewDirectoryPath)) DistributionFiles.TryCleanup(() => Directory.Delete(ReviewDirectoryPath, true));
        if (Directory.Exists(ExportDirectory)) DistributionFiles.TryCleanup(() => Directory.Delete(ExportDirectory, true));
        foreach (var original in AllBuilds())
        {
            var build = original;
            if (build.Status is BuildStatus.Queued or BuildStatus.Running)
            {
                var receipt = Path.Combine(Output(build.Id), "build-receipt.json");
                build = File.Exists(receipt)
                    ? build.Record(BuildStep.Verified) with { Status = BuildStatus.Verified, Phase = DistributionBuildPhase.Completion, Target = null, Receipt = Read<DistributionBuildReceipt>(receipt) }
                    : build.Record(BuildStep.Interrupted) with { Status = BuildStatus.Interrupted };
            }
            if (build.Push is { Active: true } push && !(push.Status == PushStatus.Waiting && build.Status == BuildStatus.Interrupted))
                build = build with { Push = push with { Status = PushStatus.Interrupted,
                    Message = "Worker restarted. Check the registry before pushing again." } };
            if (build.RuntimeValidation is { Active: true } check)
                build = build with { RuntimeValidation = await RuntimeValidator.InterruptAsync(check) };
            if (build != original) Save(build);
        }
    }

    private async Task<CompositionReview> StageApprovedCompositionAsync(StudioBuild build, string? approval, CancellationToken token)
    {
        var intent = build.Edition.Composition!;
        if (approval is null || intent.Approval != approval)
            throw new ArgumentException("Review and approve this composition before building.");
        var actual = await ReviewCompositionAsync(intent, token, Input(build.Id));
        if (actual.Digest != approval)
            throw new ArgumentException("The composition changed. Review it again before building.");
        return actual;
    }

    internal async Task<string> PrepareAsync(StudioBuild build, IProgress<DistributionBuildProgress> progress, CancellationToken token)
    {
        var edition = build.Edition;
        var input = Input(build.Id);
        if (edition.Composition is not null)
            return Path.Combine(input, "recipe.json");
        var context = Directory.CreateDirectory(Path.Combine(input, "context")).FullName;
        var feed = Directory.CreateDirectory(Path.Combine(input, "feed")).FullName;
        File.Copy(Path.Combine(sample, "Dockerfile"), Path.Combine(context, "Dockerfile"));
        var image = GetBase(edition.BaseId);
        string? baseLayout = null;
        var packages = new List<object>();
        if (edition.DependencyReviewId is { } reviewId)
        {
            var review = GetDependencyReview(reviewId);
            foreach (var package in review.Packages)
            {
                token.ThrowIfCancellationRequested();
                File.Copy(Path.Combine(ReviewDirectory(reviewId), "feed", package.FileName), Path.Combine(feed, package.FileName));
                packages.Add(new { package.Id, package.Version, hash = package.Sha512 });
            }
            Write(Path.Combine(context, "dependency-resolution.json"), review);
        }
        else
        {
            var source = GetSource(edition.SourceId);
            foreach (var package in edition.Packages ?? [SamplePackage])
            {
                var archive = Path.Combine(feed, package.FileName);
                File.Copy(await AcquirePackageAsync(source, package, token), archive);
                packages.Add(new { package.Id, package.Version, hash = HashPackage(archive) });
            }
        }
        Write(Path.Combine(input, "inventory.json"), new
        {
            schemaVersion = "2.0",
            packages
        });
        File.WriteAllText(Path.Combine(context, "shells.json"), edition.ShellsJson ?? HelloShells(edition.HelloEnabled));
        if (edition.Startup is { } startup)
            StageStartup(context, startup);
        if (edition.DependencyReviewId is not null || edition.Startup is not null)
        {
            baseLayout = "base";
            progress.Report(new DistributionBuildProgress(DistributionBuildPhase.BaseResolution, TargetName(edition.Name)));
            await CaptureBaseAsync(image.Reference, input, token);
        }
        var recipe = Path.Combine(input, "recipe.json");
        Write(recipe, new
        {
            schemaVersion = 1,
            application = new { id = edition.Id.ToString("D") },
            targets = new[]
            {
                new
                {
                    name = TargetName(edition.Name), platform = edition.Platform, baseImage = image.Reference, context = "context", baseLayout,
                    packageInventory = "inventory.json", packageFeed = "feed", allowPrerelease = true
                }
            }
        });
        return recipe;
    }

    private static async Task CaptureBaseAsync(string reference, string input, CancellationToken token)
    {
        try
        {
            // Preserve a multi-platform index and its original digest for strict replay.
            await Command.RunAsync("regctl", ["image", "copy", reference, "ocidir://base:pinned"], input, token);
        }
        catch (CommandFailure failure)
        {
            throw new DistributionBuildException(new DistributionBuildFailure(DistributionBuildPhase.BaseResolution, null,
                DistributionFailureCategory.Integrity, "Could not copy the pinned base image for offline replay. Check registry access and platform availability.",
                failure.ExitCode));
        }
    }

    internal string Output(Guid id) => Path.Combine(BuildDirectory(id), "output");

    internal Download? Download(Guid id, string kind)
    {
        var build = Build(id);
        if (build.Archived || build.Status != BuildStatus.Verified || build.Receipt is null)
            return null;
        var output = Output(id);
        var targets = build.Receipt.Targets;
        var target = targets.Count == 1 && kind == "oci" ? targets[0] :
            targets.FirstOrDefault(t => kind == "oci-" + t.Name);
        if (target is not null)
        {
            var archive = Path.GetFileName(target.Archive);
            return new(Path.Combine(output, archive), "application/x-tar", archive);
        }
        return kind switch
        {
            "receipt" => new(Path.Combine(output, "build-receipt.json"), "application/json", "build-receipt.json"),
            "lock" => new(Path.Combine(output, "distribution.lock.json"), "application/json", "distribution.lock.json"),
            "bundle" => new(Export(id), "application/zip", $"{TargetName(build.Edition.Name)}-replay.zip"),
            _ => null
        };
    }

    private static string TargetName(string name)
    {
        var parts = new string(name.ToLowerInvariant().Select(character => char.IsAsciiLetterOrDigit(character) ? character : '-').ToArray())
            .Split('-', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 0 ? "recipe" : string.Join('-', parts);
    }

    private Edition Save(Guid id, EditionInput input, bool creating)
    {
        var name = Label(input.Name, "recipe");
        lock (edits)
        {
            var current = creating ? null : GetEdition(id);
            if (current?.Archived == true)
                throw new ArgumentException("Restore this recipe before editing it.");
            if (Editions().Any(edition => edition.Id != id && edition.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException("A recipe with that name already exists.");
            if (!creating && (current?.Composition is null) != (input.Composition is null))
                throw new ArgumentException("Create a new recipe to change between preset and manual authoring.");
            if (input.Composition is { } intent)
            {
                ValidateComposition(intent);
                CheckReference(intent);
                if (input.Platform != CompositionPlatform(intent.HostPair) || input.HelloEnabled || input.BaseId is not null ||
                    input.SourceId is not null || input.Packages is not null || input.ShellsJson is not null ||
                    input.Startup is not null || input.DependencyReviewId is not null)
                    throw new ArgumentException("Use only preset composition inputs for this preset.");
                var composed = new Edition(id, name, input.Platform, false, Composition: intent);
                Write(EditionPath(id), composed);
                return composed;
            }
            var image = GetBase(input.BaseId ?? current?.BaseId ?? Guid.Empty);
            var source = GetSource(input.SourceId ?? current?.SourceId ?? Guid.Empty);
            if (!image.Platforms.Contains(input.Platform) || image.Archived && current?.BaseId != image.Id)
                throw new ArgumentException("Choose an available base image that supports the target platform.");
            if (source.Archived && current?.SourceId != source.Id)
                throw new ArgumentException("Choose an active package source.");
            var requested = input.Packages ?? (source.BuiltIn ? [SamplePackage] : []);
            ValidatePackageSelection(requested);
            var existing = current?.SourceId == source.Id ? current.Packages ?? (source.BuiltIn ? [SamplePackage] : []) : [];
            if (source.Archived && requested.Any(package => !existing.Any(candidate => SamePackage(candidate, package))))
                throw new ArgumentException("Restore this package source before selecting more packages from it.");
            if (source.Kind == FeedKind.Offline)
            {
                var available = Packages(source.Id);
                if (requested.Any(package => !available.Any(candidate => SamePackage(candidate, package))
                    && !(PackageInTrash(source, package) && existing.Any(candidate => SamePackage(candidate, package)))))
                    throw new ArgumentException("Choose package versions available in this upload source. Restore deleted versions to use them in new recipes.");
            }
            var shells = input.ShellsJson?.Trim();
            if (!string.IsNullOrEmpty(shells))
            {
                using var document = JsonDocument.Parse(shells);
                if (document.RootElement.ValueKind != JsonValueKind.Object)
                    throw new ArgumentException("Shell settings must be a JSON object.");
            }
            var saved = new Edition(id, name, input.Platform, input.HelloEnabled, image.Id, source.Id, requested,
                string.IsNullOrEmpty(shells) ? null : shells, current?.Archived ?? false, input.DependencyReviewId ?? current?.DependencyReviewId);
            var review = saved.DependencyReviewId is { } reviewId ? GetDependencyReview(reviewId) : null;
            if (review is not null && !ReviewMatches(review, image.Id, source.Id, input.Platform, requested))
                throw new ArgumentException("Review the dependencies again after changing the selected packages, source, base image, or platform.");
            if (review is not null)
                foreach (var reviewSource in review.Packages.Select(package => package.SourceId).Distinct())
                    GetSource(reviewSource);
            var startup = input.Startup is null ? current?.Startup : ResolveStartup(input.Startup, current?.Startup);
            if (startup is not null)
                ValidateStartup(image, startup, review?.Packages.Select(package => package.Id) ?? requested.Select(package => package.Id));
            saved = saved with { Startup = startup };
            Write(EditionPath(id), saved);
            return saved;
        }
    }

    private static string HelloShells(bool enabled) => JsonSerializer.Serialize(new
    {
        CShells = new
        {
            Shells = new Dictionary<string, object>
            {
                ["default"] = new { Configuration = new { WebRouting = new { Path = "demo" } }, Features = new { Hello = enabled } }
            }
        }
    }, new JsonSerializerOptions { WriteIndented = true });

    private string Export(Guid id)
    {
        var destination = Path.Combine(BuildDirectory(id), "replay.zip");
        if (File.Exists(destination))
            return destination;
        var temporary = destination + "." + Guid.NewGuid().ToString("N");
        try
        {
            using (var zip = ZipFile.Open(temporary, ZipArchiveMode.Create))
            {
                var input = Input(id);
                foreach (var file in Directory.EnumerateFiles(input, "*", SearchOption.AllDirectories))
                {
                    var relative = Path.GetRelativePath(input, file);
                    zip.CreateEntryFromFile(file, relative, relative.StartsWith("base/", StringComparison.Ordinal) || relative.StartsWith("bases/", StringComparison.Ordinal)
                        ? CompressionLevel.NoCompression : CompressionLevel.Fastest);
                }
                zip.CreateEntryFromFile(Path.Combine(Output(id), "distribution.lock.json"), "distribution.lock.json");
            }
            try
            {
                File.Move(temporary, destination);
            }
            catch (IOException) when (File.Exists(destination))
            {
                // Another download published the same immutable bundle.
            }
            return destination;
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private IEnumerable<StudioBuild> AllBuilds()
    {
        lock (edits) return ReadDirectory<StudioBuild>(Path.Combine(root, "builds")).ToArray();
    }
    private string EditionPath(Guid id) => Path.Combine(root, "editions", $"{id:N}.json");
    private string BuildPath(Guid id) => Path.Combine(root, "builds", $"{id:N}.json");
    private string BuildDirectory(Guid id) => Path.Combine(root, "builds", $"{id:N}");
    private string Input(Guid id) => Path.Combine(BuildDirectory(id), "input");

    internal static IEnumerable<T> ReadDirectory<T>(string directory) =>
        Directory.Exists(directory) ? Directory.EnumerateFiles(directory, "*.json").Select(Read<T>) : [];

    internal static T Read<T>(string path)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException();
        return JsonSerializer.Deserialize<T>(File.ReadAllText(path), Json) ?? throw new JsonException("Invalid workspace record.");
    }

    internal static void Write<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(value, Json));
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
