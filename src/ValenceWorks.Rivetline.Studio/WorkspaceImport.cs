using System.Security.Cryptography;
using System.Text.Json;

namespace ValenceWorks.Rivetline.Studio;

internal sealed partial class Workspace
{
    private sealed record ImportWrite(string Input, string Destination);
    private sealed record Imported<T>(T Entry, bool Added, bool Copied);

    private WorkspaceImportResult CommitWorkspaceBackup(WorkspaceBackup backup, Dictionary<string, string> files, string staging)
    {
        var writes = new List<ImportWrite>();
        var archiveCount = 0;
        var archiveGroups = backup.Archives.ToLookup(item => (item.Kind, item.OwnerId));
        var sources = PackageSources().ToDictionary(item => item.Id);
        sources.Add(Guid.Empty, GetSource(Guid.Empty));
        var bases = BaseImages().ToDictionary(item => item.Id);
        var recipes = Editions().ToDictionary(item => item.Id);
        var reviews = ExistingReviews();

        var sourceMap = new Dictionary<Guid, Guid> { [Guid.Empty] = Guid.Empty };
        var baseMap = new Dictionary<Guid, Guid> { [Guid.Empty] = Guid.Empty };
        var reviewMap = new Dictionary<Guid, Guid>();
        var sourceCount = 0;
        var baseCount = 0;
        var recipeCount = 0;
        var copies = 0;

        // A previous pin can survive the last stock recipe being edited away.
        // Leave an established destination alone when no imported recipe uses stock.
        var usesStock = backup.Recipes.SelectMany(Images).Any(image => image.BaseId == Guid.Empty);
        if (usesStock || (backup.StockImage == PreviousBaseImage && !File.Exists(StockPinPath) && !HasStockRecipes))
        {
            if ((File.Exists(StockPinPath) || HasStockRecipes) && backup.StockImage != StockReference)
                throw new ArgumentException("The workspace stock image changed during import.");
            if (!File.Exists(StockPinPath)) PlanJson(StockPinPath, backup.StockImage);
        }
        if (backup.StockBaseArchived is { } stockArchived && !File.Exists(StockBaseVisibility))
            PlanJson(StockBaseVisibility, stockArchived);
        if (backup.SampleSourceArchived is { } sampleArchived && !File.Exists(SampleSourceVisibility))
            PlanJson(SampleSourceVisibility, sampleArchived);

        foreach (var original in backup.Sources)
        {
            var archives = archiveGroups[(BackupArchiveKind.Source, original.Id)];
            var imported = Place(original, sources, item => item.Id, item => item.Name,
                (item, id, name) => item with { Id = id, Name = name! },
                id => ArchivesMatch(archives, FeedDirectory(id)));
            var target = imported.Entry;
            sourceMap.Add(original.Id, target.Id);
            PlanArchives(archives, FeedDirectory(target.Id));
            if (imported.Added)
            {
                PlanJson(SourcePath(target.Id), target);
                sourceCount++;
                copies += imported.Copied ? 1 : 0;
            }
        }

        var hostDefinitionCount = 0;
        var hostDefinitions = SavedHosts().ToDictionary(item => item.Id);
        foreach (var original in backup.HostDefinitions ?? [])
        {
            var remapped = original with { Host = original.Host with { SourceId = sourceMap[original.Host.SourceId] } };
            var imported = Place(remapped, hostDefinitions, h => h.Id, h => h.Name,
                (h, id, name) => h with { Id = id, Name = name! });
            if (imported.Added)
            {
                PlanJson(SavedHostFile(imported.Entry.Id), imported.Entry);
                hostDefinitionCount++;
                copies += imported.Copied ? 1 : 0;
            }
        }

        foreach (var original in backup.Bases)
        {
            var imported = Place(original, bases, item => item.Id, item => item.Name,
                (item, id, name) => item with { Id = id, Name = name! });
            var target = imported.Entry;
            baseMap.Add(original.Id, target.Id);
            if (imported.Added)
            {
                PlanJson(BasePath(target.Id), target);
                baseCount++;
                copies += imported.Copied ? 1 : 0;
            }
        }

        if (CanManageTemplates && !File.Exists(TemplatePath) && backup.RecipeTemplates is { } templates)
        {
            ValidateTemplates(templates);
            var remapped = templates.Items.Select(item =>
                item.Key.StartsWith("base:", StringComparison.Ordinal) && Guid.TryParse(item.Key[5..], out var originalId)
                    && baseMap.TryGetValue(originalId, out var newId) ? item with { Key = "base:" + newId } : item).ToArray();
            var restored = templates with { Items = remapped };
            ValidateTemplates(restored);
            PlanJson(TemplatePath, restored);
        }

        foreach (var original in backup.Reviews)
        {
            var archives = archiveGroups[(BackupArchiveKind.Review, original.Id)];
            var remapped = original with
            {
                Request = original.Request with { BaseId = baseMap[original.Request.BaseId], SourceId = sourceMap[original.Request.SourceId] },
                Packages = original.Packages.Select(item => item with { SourceId = item.SourceId is { } source ? sourceMap[source] : null }).ToArray()
            };
            var imported = Place(remapped, reviews, item => item.Id, null, (item, id, _) => item with { Id = id },
                id => ArchivesMatch(archives, Path.Combine(ReviewDirectory(id), "feed")));
            var target = imported.Entry;
            reviewMap.Add(original.Id, target.Id);
            PlanArchives(archives, Path.Combine(ReviewDirectory(target.Id), "feed"));
            if (imported.Added)
                PlanJson(Path.Combine(ReviewDirectory(target.Id), "review.json"), target);
        }

        var incomingRules = backup.SourceRules.Select(rule => rule with { SourceId = sourceMap[rule.SourceId] })
            .OrderBy(rule => rule.Pattern, StringComparer.OrdinalIgnoreCase).ToArray();
        var keptRules = false;
        if (incomingRules.Length > 0)
        {
            if (!File.Exists(SourceRulesPath))
                PlanJson(SourceRulesPath, incomingRules);
            else
                keptRules = !incomingRules.SequenceEqual(SourceRules().OrderBy(rule => rule.Pattern, StringComparer.OrdinalIgnoreCase));
        }

        var pairs = ReadDirectory<RegisterHostPair>(RegisteredPairs).ToDictionary(pair => pair.Id);
        foreach (var registration in backup.HostPairs ?? [])
        {
            if (registration is null || registration.Fingerprint is not { Length: 64 } ||
                !registration.Fingerprint.All(char.IsAsciiHexDigitLower))
                throw new ArgumentException("The backup contains an invalid host pair fingerprint.");
            CheckPairId(registration.Id);
            if (pairs.TryAdd(registration.Id, registration))
                PlanJson(PairRegistration(registration.Id), registration);
            else if (pairs[registration.Id] != registration)
                throw new ArgumentException($"Host pair '{registration.Id}' is already registered with different inputs.");
        }

        var presetCount = 0;
        var catalog = MergePresets(backup.Presets ?? [], item =>
        {
            PlanJson(PresetPath(item), item);
            presetCount++;
        });
        var contributionCount = 0;
        var contributions = (backup.Contributions ?? []).Concat((backup.Capabilities ?? []).SelectMany(c => c.Definitions ?? [])).ToArray();
        foreach (var c in contributions)
            if (c?.Mapping?.ReviewId is { } id && (!reviewMap.TryGetValue(id, out var mapped) || mapped != id))
                throw new ArgumentException("A contribution package review is missing or conflicts with this workspace.");
        MergeContributions(contributions, item =>
        {
            PlanJson(ContributionPath(item), item);
            contributionCount++;
        });
        var mappingCount = 0;
        MergeMappings((backup.HostMappings ?? [])
            .Concat((backup.Presets ?? []).Select(p => p.HostMapping).OfType<LocalHostMapping>())
            .Concat(backup.Recipes.Select(r => r.Composition?.HostMapping).OfType<LocalHostMapping>()), item =>
        {
            PlanJson(MappingPath(item), item);
            mappingCount++;
        });
        var capabilityCount = 0;
        MergeCapabilities((backup.Capabilities ?? [])
            .Concat((backup.Presets ?? []).SelectMany(p => p.Capabilities ?? []))
            .Concat(backup.Recipes.SelectMany(r => r.Composition?.Capabilities ?? [])), item =>
        {
            PlanJson(CapabilityPath(item), item);
            capabilityCount++;
        });
        foreach (var original in backup.Recipes)
        {
            if (original.Composition?.LocalPreset is { } key) ResolvePreset(key, catalog);
            var remapped = original with
            {
                BaseId = baseMap[original.BaseId],
                SourceId = sourceMap[original.SourceId],
                DependencyReviewId = original.DependencyReviewId is { } review ? reviewMap[review] : null,
                Startup = RemapStartup(original.Startup, sourceMap),
                AdditionalImages = original.AdditionalImages?.Select(image => image with
                {
                    BaseId = baseMap[image.BaseId],
                    SourceId = sourceMap[image.SourceId],
                    DependencyReviewId = image.DependencyReviewId is { } approved ? reviewMap[approved] : null,
                    Startup = RemapStartup(image.Startup, sourceMap)
                }).ToArray()
            };
            var imported = Place(remapped, recipes, item => item.Id, item => item.Name,
                (item, id, name) => item with { Id = id, Name = name! });
            if (imported.Added)
            {
                PlanJson(EditionPath(imported.Entry.Id), imported.Entry);
                recipeCount++;
                copies += imported.Copied ? 1 : 0;
            }
        }

        PublishImport(staging, writes);
        var credentialsRequired = sourceMap.Values.Count(id => sources[id].Authenticated && !secrets.Exists(id));
        return new WorkspaceImportResult(baseCount, sourceCount, recipeCount, archiveCount, copies, credentialsRequired, keptRules, presetCount, capabilityCount, mappingCount, contributionCount, hostDefinitionCount);

        void PlanJson<T>(string destination, T value)
        {
            var path = Path.Combine(staging, $"{Guid.NewGuid():N}.json");
            Write(path, value);
            PlanFile(path, destination);
        }

        void PlanArchives(IEnumerable<BackupArchive> archives, string directory)
        {
            foreach (var archive in archives)
            {
                var destination = Path.Combine(directory, archive.Package.FileName);
                if (File.Exists(destination))
                    continue;
                PlanFile(files[archive.EntryPath], destination);
                archiveCount++;
            }
        }

        void PlanFile(string path, string destination) => writes.Add(new ImportWrite(
            Path.GetRelativePath(staging, path), Path.GetRelativePath(root, destination)));
    }

    private Dictionary<Guid, DependencyReview> ExistingReviews()
    {
        var directory = Path.Combine(root, "dependency-reviews");
        return Directory.Exists(directory)
            ? Directory.EnumerateDirectories(directory).Select(path => Path.Combine(path, "review.json"))
                .Where(path => Guid.TryParseExact(Path.GetFileName(Path.GetDirectoryName(path)), "N", out _) && File.Exists(path))
                .Select(Read<DependencyReview>).ToDictionary(review => review.Id)
            : [];
    }

    private static StartupProfile? RemapStartup(StartupProfile? startup, Dictionary<Guid, Guid> sources)
    {
        if (startup is null)
            return null;
        var ids = startup.Feeds.ToDictionary(feed => feed.Id, feed => feed.Connected ? sources[feed.Id] : feed.Id);
        if (ids.Values.Distinct().Count() != ids.Count)
            throw new ArgumentException("Two imported startup feeds would have the same ID.");
        return new StartupProfile(startup.Feeds.Select(feed => feed with { Id = ids[feed.Id] }).ToArray(),
            startup.Packages.Select(package => package with { SourceId = ids[package.SourceId] }).ToArray());
    }

    private static bool ArchivesMatch(IEnumerable<BackupArchive> archives, string directory) => archives.All(archive =>
    {
        var path = Path.Combine(directory, archive.Package.FileName);
        return !File.Exists(path) || HashPackage(path) == archive.Hash;
    });

    private static Imported<T> Place<T>(T original, Dictionary<Guid, T> existing, Func<T, Guid> key,
        Func<T, string>? name, Func<T, Guid, string?, T> rewrite, Func<Guid, bool>? compatibleArchives = null)
    {
        var id = key(original);
        var originalName = name?.Invoke(original);
        if (existing.TryGetValue(id, out var current) && SameBackupRecord(current, original) &&
            (compatibleArchives?.Invoke(id) ?? true))
            return new Imported<T>(current, Added: false, Copied: false);

        var names = name is null ? null : existing.Values.Select(name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!existing.ContainsKey(id) && (names is null || !names.Contains(originalName!)) &&
            (compatibleArchives?.Invoke(id) ?? true))
        {
            existing.Add(id, original);
            return new Imported<T>(original, Added: true, Copied: false);
        }

        // Stable copy IDs make repeated imports of the same backup safe, even after a collision.
        var fingerprint = JsonSerializer.SerializeToUtf8Bytes(original, Json);
        for (var copy = 1; ; copy++)
        {
            var salt = System.Text.Encoding.UTF8.GetBytes($"{typeof(T).Name}:{copy}:");
            var digest = SHA256.HashData([.. salt, .. fingerprint]);
            var copyId = new Guid(digest.AsSpan(0, 16));
            if (existing.TryGetValue(copyId, out var match))
            {
                if (SameBackupRecord(match, rewrite(original, copyId, name?.Invoke(match))) &&
                    (compatibleArchives?.Invoke(copyId) ?? true))
                    return new Imported<T>(match, Added: false, Copied: false);
                continue;
            }
            if (compatibleArchives?.Invoke(copyId) == false)
                continue;

            var target = rewrite(original, copyId, names is null ? null : ImportedName(originalName!, names));
            existing.Add(copyId, target);
            return new Imported<T>(target, Added: true, Copied: true);
        }
    }

    private static bool SameBackupRecord<T>(T first, T second) =>
        JsonSerializer.SerializeToUtf8Bytes(first, Json).AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(second, Json));

    private static string ImportedName(string name, HashSet<string> names)
    {
        for (var index = 1; ; index++)
        {
            var suffix = index == 1 ? " (imported)" : $" (imported {index})";
            var candidate = name[..Math.Min(name.Length, 60 - suffix.Length)].TrimEnd() + suffix;
            if (!names.Contains(candidate))
                return candidate;
        }
    }

    private void PublishImport(string staging, List<ImportWrite> writes)
    {
        if (writes.Count == 0)
            return;
        var journal = ImportJournalPath(staging);
        Write(journal, writes);
        try
        {
            foreach (var write in writes)
            {
                var destination = Path.Combine(root, write.Destination);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Move(Path.Combine(staging, write.Input), destination);
            }
            File.Delete(journal);
        }
        catch
        {
            DistributionFiles.TryCleanup(() => RevertImport(staging, writes));
            throw;
        }
    }

    private void RecoverWorkspaceImports()
    {
        if (!Directory.Exists(ImportRoot))
            return;
        foreach (var staging in Directory.EnumerateDirectories(ImportRoot)
                     .Where(path => Guid.TryParseExact(Path.GetFileName(path), "N", out _)))
        {
            var journal = ImportJournalPath(staging);
            if (File.Exists(journal))
                RevertImport(staging, Read<ImportWrite[]>(journal));
            DistributionFiles.TryCleanup(() => Directory.Delete(staging, recursive: true));
        }
    }

    private void RevertImport(string staging, IReadOnlyList<ImportWrite> writes)
    {
        // A missing staged file means this transaction moved it into its final path.
        foreach (var write in writes.Reverse())
        {
            if (!File.Exists(ResolveImportPath(staging, write.Input)))
                File.Delete(ResolveImportPath(root, write.Destination));
        }
        File.Delete(ImportJournalPath(staging));
    }

    private static string ImportJournalPath(string staging) => Path.Combine(staging, "journal.json");

    private static string ResolveImportPath(string directory, string relative)
    {
        var path = Path.GetFullPath(relative, directory);
        if (!path.StartsWith(Path.TrimEndingDirectorySeparator(directory) + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new InvalidDataException("A workspace import journal contains an invalid path.");
        return path;
    }
}
