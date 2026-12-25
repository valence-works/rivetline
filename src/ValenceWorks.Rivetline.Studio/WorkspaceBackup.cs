using System.IO.Compression;
using System.Text.Json;
using System.Xml;

namespace ValenceWorks.Rivetline.Studio;

internal sealed record WorkspaceBackup(int SchemaVersion, string StockImage, PackageSelection Sample,
    BaseImageEntry[] Bases, PackageSourceEntry[] Sources, Edition[] Recipes, SourceRule[] SourceRules,
    DependencyReview[] Reviews, BackupArchive[] Archives, bool? StockBaseArchived = null, bool? SampleSourceArchived = null,
    LocalPreset[]? Presets = null, LocalCapability[]? Capabilities = null, LocalHostMapping[]? HostMappings = null, LocalContribution[]? Contributions = null,
    RegisterHostPair[]? HostPairs = null, TemplatePreferences? RecipeTemplates = null, SavedHost[]? HostDefinitions = null);
internal enum BackupArchiveKind { Source, Review }
internal sealed record BackupArchive(BackupArchiveKind Kind, Guid OwnerId, PackageSelection Package, string Hash)
{
    internal string EntryPath => $"{(Kind == BackupArchiveKind.Source ? "sources" : "reviews")}/{OwnerId:N}/{Package.FileName}";
}
internal sealed record WorkspaceImportResult(int Bases, int Sources, int Recipes, int Archives, int Copies, int CredentialsRequired,
    bool KeptSourceRules, int Presets, int Capabilities, int HostMappings, int Contributions, int HostDefinitions);

internal sealed partial class Workspace
{
    internal const long MaxBackupBytes = 2L * 1024 * 1024 * 1024;
    private const int MaxManifestBytes = 32 * 1024 * 1024;
    private const string BackupManifest = "workspace.json";
    private string ImportRoot => Path.Combine(root, ".workspace-imports");

    internal FileStream ExportWorkspace(CancellationToken token)
    {
        var path = Path.Combine(Path.GetTempPath(), $"rivetline-workspace-{Guid.NewGuid():N}.zip");
        var stream = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536,
            FileOptions.DeleteOnClose | FileOptions.Asynchronous);
        try
        {
            // Records and committed archives are immutable for the duration of this snapshot.
            lock (edits)
            {
                var sources = PackageSources().ToArray();
                var bases = BaseImages().Where(image => !image.BuiltIn).ToArray();
                var recipes = Editions().ToArray();
                var reviews = recipes.SelectMany(Images).Select(image => image.DependencyReviewId).Concat(Contributions().Select(c => c.Mapping?.ReviewId)).OfType<Guid>().Distinct()
                    .Select(GetDependencyReview).ToArray();
                using var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true);
                var archives = new List<BackupArchive>();
                long bytes = 0;
                foreach (var source in sources)
                {
                    var directory = FeedDirectory(source.Id);
                    if (!Directory.Exists(directory))
                        continue;
                    foreach (var file in Directory.EnumerateFiles(directory, "*.nupkg").Order(StringComparer.Ordinal))
                        AddArchive(BackupArchiveKind.Source, source.Id, ReadPackage(file), file);
                }
                foreach (var review in reviews)
                {
                    foreach (var package in review.Packages)
                    {
                        var selection = new PackageSelection(package.Id, package.Version);
                        AddArchive(BackupArchiveKind.Review, review.Id, selection,
                            Path.Combine(ReviewDirectory(review.Id), "feed", package.FileName), "sha512:" + package.Sha512);
                    }
                }

                // Older readers would silently discard extra images (v1) or build unresolved drafts (v1/v2).
                var version = recipes.Any(recipe => recipe.IsDraft) ? 3 : recipes.Any(recipe => recipe.ImageName is not null) ? 2 : 1;
                var manifest = new WorkspaceBackup(version, StockReference, SamplePackage, bases, sources, recipes, SourceRules().ToArray(), reviews,
                    archives.ToArray(), GetBase(Guid.Empty).Archived, GetSource(Guid.Empty).Archived, Definitions(), LocalCapabilities(), LocalMappings(), Contributions(), ReadDirectory<RegisterHostPair>(RegisteredPairs).ToArray(),
                    CanManageTemplates ? Preferences() : null, SavedHosts());
                var document = JsonSerializer.SerializeToUtf8Bytes(manifest, Json);
                if (document.Length > MaxManifestBytes || bytes > MaxBackupBytes - document.Length)
                    throw new ArgumentException("This workspace exceeds the 2 GiB backup limit.");
                using var output = zip.CreateEntry(BackupManifest, CompressionLevel.Fastest).Open();
                output.Write(document);

                void AddArchive(BackupArchiveKind kind, Guid id, PackageSelection package, string file, string? approvedHash = null)
                {
                    token.ThrowIfCancellationRequested();
                    var info = new FileInfo(file);
                    if (info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                        throw new ArgumentException("A workspace package archive is a symbolic link.");
                    if (info.Length > MaxBackupBytes - bytes)
                        throw new ArgumentException("This workspace exceeds the 2 GiB backup limit.");
                    bytes += info.Length;
                    var hash = HashPackage(file);
                    if (approvedHash is not null && hash != approvedHash)
                        throw new ArgumentException($"The approved archive for '{package.Id} {package.Version}' has changed.");
                    var archive = new BackupArchive(kind, id, package, hash);
                    zip.CreateEntryFromFile(file, archive.EntryPath, CompressionLevel.NoCompression);
                    archives.Add(archive);
                }
            }

            if (stream.Length > MaxBackupBytes)
                throw new ArgumentException("This workspace exceeds the 2 GiB backup limit.");
            stream.Position = 0;
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    internal async Task<WorkspaceImportResult> ImportWorkspaceAsync(Stream body, CancellationToken token)
    {
        var staging = Directory.CreateDirectory(Path.Combine(ImportRoot, Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var upload = Path.Combine(staging, "backup.zip");
            await using (var file = File.Create(upload))
                await body.CopyToAsync(file, token);

            WorkspaceBackup backup;
            var files = new Dictionary<string, string>(StringComparer.Ordinal);
            using (var zip = ZipFile.OpenRead(upload))
            {
                var entries = zip.Entries.ToDictionary(entry => entry.FullName, StringComparer.OrdinalIgnoreCase);
                if (!entries.TryGetValue(BackupManifest, out var document) || document.Length > MaxManifestBytes)
                    throw new ArgumentException("Choose a Rivetline workspace backup with a valid workspace.json.");
                using var manifest = new MemoryStream();
                await CopyBackupEntryAsync(document, manifest, token);
                manifest.Position = 0;
                backup = await JsonSerializer.DeserializeAsync<WorkspaceBackup>(manifest, Json, token)
                    ?? throw new ArgumentException("The backup manifest is empty.");
                ValidateBackup(backup);

                var bytes = document.Length;
                Directory.CreateDirectory(Path.Combine(staging, "archives"));
                foreach (var archive in backup.Archives)
                {
                    token.ThrowIfCancellationRequested();
                    if (!entries.Remove(archive.EntryPath, out var entry) || entry.Length > MaxBackupBytes - bytes)
                        throw new ArgumentException("The backup has a missing archive or exceeds the 2 GiB backup limit.");
                    bytes += entry.Length;

                    var path = Path.Combine(staging, "archives", Guid.NewGuid().ToString("N"));
                    await using (var output = File.Create(path))
                        await CopyBackupEntryAsync(entry, output, token);
                    if (new FileInfo(path).Length != entry.Length || HashPackage(path) != archive.Hash ||
                        !SamePackage(ReadPackage(path), archive.Package))
                        throw new ArgumentException($"The backup archive for '{archive.Package.Id} {archive.Package.Version}' failed verification.");
                    files.Add(archive.EntryPath, path);
                }
                if (entries.Count != 1)
                    throw new ArgumentException("The backup contains unexpected files.");
            }

            lock (edits)
            {
                token.ThrowIfCancellationRequested();
                return CommitWorkspaceBackup(backup, files, staging);
            }
        }
        catch (Exception error) when (error is InvalidDataException or XmlException)
        {
            throw new ArgumentException("Choose a valid Rivetline workspace backup. The archive or one of its packages could not be read.");
        }
        finally
        {
            // Leave an unfinished transaction journal for worker recovery if rollback could not finish.
            if (!File.Exists(ImportJournalPath(staging)))
                DistributionFiles.TryCleanup(() => Directory.Delete(staging, recursive: true));
        }
    }

    private static async Task CopyBackupEntryAsync(ZipArchiveEntry entry, Stream destination, CancellationToken token)
    {
        await using var source = entry.Open();
        var buffer = new byte[81920];
        long remaining = entry.Length;
        int read;
        while ((read = await source.ReadAsync(buffer, token)) != 0)
        {
            if (read > remaining)
                throw new InvalidDataException("A backup entry exceeded its declared length.");
            remaining -= read;
            await destination.WriteAsync(buffer.AsMemory(0, read), token);
        }
        if (remaining != 0)
            throw new InvalidDataException("A backup entry did not match its declared length.");
    }

    private void ValidateBackup(WorkspaceBackup backup)
    {
        if (backup.SchemaVersion is not (1 or 2 or 3))
            throw new ArgumentException("This Studio version does not support the backup format.");
        if (backup.Bases is null || backup.Sources is null || backup.Recipes is null || backup.SourceRules is null ||
            backup.Reviews is null || backup.Archives is null || backup.StockImage is null || !IsExactPackage(backup.Sample))
            throw new ArgumentException("The workspace backup is missing required data.");

        if (cloudLibrary)
        {
            if (backup.HostPairs is { Length: > 0 })
                throw new ArgumentException("Local host pairs cannot be restored in Cloud.");
            if (!CanAuthor && (backup.Presets is { Length: > 0 } || backup.Capabilities is { Length: > 0 } ||
                backup.Contributions is { Length: > 0 } || backup.HostMappings is { Length: > 0 } ||
                backup.Recipes.Any(r => r?.Composition is { HostMapping: not null } or { Capabilities.Length: > 0 })))
                throw new ArgumentException("Ask a workspace owner to import application definitions.");
        }

        var bases = BackupRecords(backup.Bases, entry => entry.Id, entry => entry.Name, "base image");
        var sources = BackupRecords(backup.Sources, entry => entry.Id, entry => entry.Name, "package source");
        if (backup.HostDefinitions is { Length: > 0 } definitions)
        {
            if (!CanAuthor)
                throw new ArgumentException("Host definition management is required to restore these definitions.");
            foreach (var saved in BackupRecords(definitions, h => h.Id, h => h.Name, "host definition").Values)
                CheckSavedHost(saved, sources.Keys);
        }
        BackupRecords(backup.Recipes, entry => entry.Id, entry => entry.Name, "recipe");
        var reviews = BackupRecords(backup.Reviews, review => review.Id, null, "dependency review");

        foreach (var image in bases.Values)
        {
            if (cloudLibrary) CheckHostedBase(image.Reference);
            if (image.BuiltIn || image.Reference is not { Length: <= 512 } || !RepositoryDigest.IsMatch(image.Reference) ||
                image.Platforms is not { Length: > 0 } || image.Platforms.Any(platform => !Platforms.Contains(platform)))
                throw new ArgumentException("The backup contains an invalid base image or platform.");
        }
        foreach (var source in sources.Values)
            ValidateBackupSource(source);

        var usesStock = backup.Recipes.SelectMany(Images).Any(image => image.BaseId == Guid.Empty);
        if ((usesStock && (backup.StockImage is not (BaseImage or PreviousBaseImage) ||
            (File.Exists(StockPinPath) || HasStockRecipes) && backup.StockImage != StockReference)) ||
            (!SamePackage(backup.Sample, SamplePackage) && backup.Recipes.SelectMany(Images).Any(recipe => recipe.SourceId == Guid.Empty)))
            throw new ArgumentException("The backup uses a different built-in base or sample package. Import it with the matching Studio version.");
        bases.Add(Guid.Empty, StockBase with { Reference = backup.StockImage });
        sources.Add(Guid.Empty, SampleSource);

        if (backup.SourceRules.Length > 100 || backup.SourceRules.Any(rule => rule is null || rule.Pattern is null || !ValidPattern(rule.Pattern)
                || !sources.ContainsKey(rule.SourceId)) ||
            backup.SourceRules.Select(rule => rule.Pattern).Distinct(StringComparer.OrdinalIgnoreCase).Count() != backup.SourceRules.Length)
            throw new ArgumentException("The backup contains invalid package source rules.");

        var archives = new Dictionary<string, BackupArchive>(StringComparer.Ordinal);
        foreach (var file in backup.Archives)
        {
            if (file is null || !IsExactPackage(file.Package) || !CanonicalHash(file.Hash) ||
                (file.Kind == BackupArchiveKind.Review ? !reviews.ContainsKey(file.OwnerId) :
                file.Kind != BackupArchiveKind.Source || file.OwnerId == Guid.Empty || !sources.ContainsKey(file.OwnerId)) ||
                !archives.TryAdd(file.EntryPath, file))
                throw new ArgumentException("The backup contains an invalid or duplicate package archive.");
        }

        foreach (var review in reviews.Values)
            ValidateBackupReview(review, sources, bases, archives);

        foreach (var source in backup.Sources)
        {
            if (source.DeletedPackages is not { } deleted)
                continue;
            if (source.Kind != FeedKind.Offline || deleted.Any(package => !IsExactPackage(package)) ||
                deleted.Select(package => package.FileName).Distinct().Count() != deleted.Count ||
                deleted.Any(package => !archives.ContainsKey(new BackupArchive(BackupArchiveKind.Source, source.Id, package, "").EntryPath)))
                throw new ArgumentException("The backup contains invalid deleted package versions.");
        }

        foreach (var recipe in backup.Recipes)
        {
            if (recipe.Composition is { } intent)
            {
                ValidateComposition(intent);
                if ((intent.HostPair is null ? recipe.Platform != PrimaryRecipe.Platform : !Platforms.Contains(recipe.Platform)) || recipe.BaseId != Guid.Empty || recipe.SourceId != Guid.Empty ||
                    recipe.HelloEnabled || recipe.Packages is not null || recipe.DependencyReviewId is not null || recipe.IsDraft ||
                    recipe.ShellsJson is not null || recipe.Startup is not null || recipe.ImageName is not null || recipe.AdditionalImages is not null)
                    throw new ArgumentException("Invalid application recipe in backup.");
                continue;
            }
            if (backup.SchemaVersion < 3 && recipe.IsDraft)
                throw new ArgumentException("Recipe drafts require workspace backup version 3.");
            if (recipe.AdditionalImages is not null && recipe.ImageName is null ||
                backup.SchemaVersion == 1 && recipe.ImageName is not null)
                throw new ArgumentException("Invalid named images in the workspace backup.");
            foreach (var target in Images(recipe))
            {
                if (!bases.TryGetValue(target.BaseId, out var image) || !image.Platforms.Contains(target.Platform) ||
                    !sources.TryGetValue(target.SourceId, out var source))
                    throw new ArgumentException($"Recipe '{recipe.Name}' refers to an unavailable base image, platform, or package source.");
                var requested = target.Packages ?? (source.BuiltIn ? [SamplePackage] : []);
                ValidatePackageSelection(requested);
                if (target.ShellsJson is not null)
                {
                    using var document = JsonDocument.Parse(target.ShellsJson);
                    if (document.RootElement.ValueKind != JsonValueKind.Object)
                        throw new ArgumentException($"Recipe '{recipe.Name}' has invalid shell settings.");
                }

                ValidatePendingResolution(target.PendingTargetFramework, target.DependencyReviewId);
                var baked = requested.Select(package => package.Id);
                if (target.DependencyReviewId is { } reviewId)
                {
                    if (!reviews.TryGetValue(reviewId, out var review) ||
                        !ReviewMatches(review, target.BaseId, target.SourceId, target.Platform, requested))
                        throw new ArgumentException($"Recipe '{recipe.Name}' is missing its approved dependency review.");
                    baked = review.Packages.Select(package => package.Id);
                }
                else if (source.Kind == FeedKind.Offline && !source.BuiltIn && requested.Any(package =>
                    !archives.ContainsKey(new BackupArchive(BackupArchiveKind.Source, source.Id, package, "").EntryPath)))
                    throw new ArgumentException($"Recipe '{recipe.Name}' is missing a package from its upload source.");

                if (target.Startup is { } startup)
                {
                    ValidateBackupStartup(startup, sources);
                    ValidateStartup(image, startup, baked, restoring: true);
                }
            }
        }
    }

    private static Dictionary<Guid, T> BackupRecords<T>(IEnumerable<T> records, Func<T, Guid> id, Func<T, string>? name, string subject)
        where T : class
    {
        var result = new Dictionary<Guid, T>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var record in records)
        {
            if (record is null || id(record) == Guid.Empty || !result.TryAdd(id(record), record) ||
                name is not null && (name(record) != Label(name(record), subject) || !names.Add(name(record))))
                throw new ArgumentException($"The backup contains an invalid or duplicate {subject}.");
        }
        return result;
    }

    private void ValidateBackupSource(PackageSourceEntry source)
    {
        if (source.BuiltIn)
            throw new ArgumentException("A backup cannot replace a built-in package source.");
        switch (source.Kind)
        {
            case FeedKind.NuGet:
                if (ValidateRemote(source.Location, source.Protocol, null) != source.Location ||
                    source.Authenticated && !source.Location!.StartsWith("https://", StringComparison.Ordinal))
                    throw new ArgumentException("The backup contains an invalid NuGet source.");
                break;
            case FeedKind.Offline when source.Location is null && !source.Authenticated:
                break;
            case FeedKind.Folder when !source.Authenticated:
                ValidateFolderLocation(source.Location);
                break;
            default:
                throw new ArgumentException("The backup contains an invalid package source.");
        }
    }

    private static void ValidateBackupReview(DependencyReview review, IReadOnlyDictionary<Guid, PackageSourceEntry> sources,
        IReadOnlyDictionary<Guid, BaseImageEntry> bases, IReadOnlyDictionary<string, BackupArchive> archives)
    {
        if (review.Request is not { } request || !sources.ContainsKey(request.SourceId) ||
            !bases.TryGetValue(request.BaseId, out var image) || !image.Platforms.Contains(request.Platform) ||
            review.Packages is not { Count: > 0 } || review.NuGetLock.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("The backup contains an invalid dependency review.");

        ValidatePackageSelection(request.Packages);
        if (review.Packages.Any(item => item is null ||
            (item.SourceId is { } source ? !sources.ContainsKey(source) : !request.ForApplication) || item.Dependencies is null))
            throw new ArgumentException("A dependency review refers to an unavailable source.");
        ValidatePackageSelection(review.Packages.Select(item => new PackageSelection(item.Id, item.Version)).ToArray());
        var direct = review.Packages.Where(package => package.Direct).ToArray();
        if (direct.Length != request.Packages.Count || direct.Any(package => package.SourceId != request.SourceId ||
            !request.Packages.Any(root => SamePackage(root, new PackageSelection(package.Id, package.Version)))))
            throw new ArgumentException("A dependency review has a different set of direct packages.");

        foreach (var package in review.Packages)
        {
            var expected = new BackupArchive(BackupArchiveKind.Review, review.Id, new PackageSelection(package.Id, package.Version),
                "sha512:" + package.Sha512);
            if (!archives.TryGetValue(expected.EntryPath, out var file) || file.Hash != expected.Hash)
                throw new ArgumentException($"An approved dependency review is missing a verified archive for '{package.Id}'.");
        }
    }

    private static void ValidateBackupStartup(StartupProfile startup, IReadOnlyDictionary<Guid, PackageSourceEntry> sources)
    {
        if (startup.Feeds is not { Count: > 0 } || startup.Feeds.Any(feed => feed is null || feed.Id == Guid.Empty) ||
            startup.Feeds.Select(feed => feed.Id).Distinct().Count() != startup.Feeds.Count ||
            startup.Feeds.Select(feed => feed.ServiceIndex).Distinct(StringComparer.Ordinal).Count() != startup.Feeds.Count)
            throw new ArgumentException("The backup contains invalid startup feeds.");

        foreach (var feed in startup.Feeds)
        {
            Label(feed.Name, "runtime feed");
            if (ValidateRemote(feed.ServiceIndex, 3, null) != feed.ServiceIndex ||
                !feed.ServiceIndex.StartsWith("https://", StringComparison.Ordinal) ||
                feed.CredentialVariable is not null && !CredentialVariable.IsMatch(feed.CredentialVariable) ||
                feed.Connected && (!sources.TryGetValue(feed.Id, out var source) || source.Kind != FeedKind.NuGet ||
                    source.Protocol != 3 || source.Location != feed.ServiceIndex))
                throw new ArgumentException("The backup contains an invalid startup feed or credential reference.");
        }

        if (startup.Packages is null || startup.Packages.Any(package => package is null ||
            !startup.Feeds.Any(feed => feed.Id == package.SourceId)))
            throw new ArgumentException("The backup contains a startup package with an unavailable feed.");
        ValidatePackageSelection(startup.Packages.Select(item => new PackageSelection(item.Id, item.Version)).ToArray());
    }

    private static bool CanonicalHash(string? value)
    {
        Span<byte> digest = stackalloc byte[64];
        return value is { Length: 95 } && value.StartsWith("sha512:", StringComparison.Ordinal)
            && Convert.TryFromBase64Chars(value.AsSpan(7), digest, out var count) && count == digest.Length
            && Convert.ToBase64String(digest) == value[7..];
    }
}
