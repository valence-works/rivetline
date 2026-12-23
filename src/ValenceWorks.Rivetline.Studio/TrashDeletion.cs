using System.Security.Cryptography;
using System.Text.Json;

namespace ValenceWorks.Rivetline.Studio;

internal sealed record PlanTrashDeletion(bool All, TrashItem[]? Items = null);
internal sealed record ConfirmTrashDeletion(bool All, TrashItem[]? Items, string Fingerprint);
internal sealed record TrashDeletionEntry(TrashItem Item, string Name, string[] Details, string? BlockedBy = null);
internal sealed record TrashDeletionPreview(string Fingerprint, TrashDeletionEntry[] Entries);
internal sealed record TrashDeletionResult(TrashItem[] Deleted, bool CleanupPending);
internal sealed class TrashChangedException() : ArgumentException("Trash changed after you opened the confirmation. Close it and review the current items before deleting.");

internal sealed partial class Workspace
{
    private sealed record PurgeMove(string Path, bool Directory, bool Replace = false);
    private sealed record PurgeJournal(PurgeMove[] Moves, Guid[] Credentials);
    private sealed record PurgePlan(TrashDeletionPreview Preview, PurgeJournal Journal,
        Dictionary<string, PackageSourceEntry> Replacements);

    private string PurgeRoot => Path.Combine(root, ".trash-purge");

    internal TrashDeletionPreview PreviewTrashDeletion(PlanTrashDeletion request)
    {
        lock (edits)
            return PlanDeletion(request).Preview;
    }

    internal TrashDeletionResult DeleteTrash(ConfirmTrashDeletion request)
    {
        lock (edits)
        {
            RecoverTrashDeletes();
            var plan = PlanDeletion(new PlanTrashDeletion(request.All, request.Items));
            if (plan.Preview.Fingerprint != request.Fingerprint)
                throw new TrashChangedException();
            var deleted = plan.Preview.Entries.Where(entry => entry.BlockedBy is null).Select(entry => entry.Item).ToArray();
            if (deleted.Length == 0)
                throw new ArgumentException("There are no items ready for permanent deletion.");
            if (deleted.Any(item => item.Kind == TrashItemKind.Recipe)) PinStockHost();
            var directory = Directory.CreateDirectory(Path.Combine(PurgeRoot, Guid.NewGuid().ToString("N"))).FullName;
            var pending = Path.Combine(directory, "pending.json");
            try
            {
                for (var index = 0; index < plan.Journal.Moves.Length; index++)
                {
                    if (plan.Journal.Moves[index] is { Replace: true } move)
                        Write(Path.Combine(directory, index + ".new"), plan.Replacements[move.Path]);
                }
                Write(pending, plan.Journal);
                foreach (var id in plan.Journal.Credentials)
                    LocalTrashSecrets().StageTrashDelete(id, Path.GetFileName(directory));
                for (var index = 0; index < plan.Journal.Moves.Length; index++)
                {
                    var move = plan.Journal.Moves[index];
                    var path = ResolveImportPath(root, move.Path);
                    var saved = Path.Combine(directory, index + ".old");
                    if (move.Directory)
                        Directory.Move(path, saved);
                    else
                        File.Move(path, saved);
                    if (move.Replace)
                        File.Move(Path.Combine(directory, index + ".new"), path);
                }
                File.Move(pending, Path.Combine(directory, "committed.json"));
            }
            catch
            {
                if (File.Exists(pending))
                    RollBackTrashDelete(directory, plan.Journal);
                else
                    Directory.Delete(directory, recursive: true);
                throw;
            }
            return new TrashDeletionResult(deleted, !FinishTrashDelete(directory, plan.Journal));
        }
    }

    private PurgePlan PlanDeletion(PlanTrashDeletion request)
    {
        if (!request.All && (request.Items is not { Length: > 0 } || request.Items.Any(item => item is null)))
            throw new ArgumentException("Select items in Trash to delete.");
        var recipes = Editions();
        var sources = PackageSources();
        var builds = Builds();
        var active = builds.Where(build => build.Status is BuildStatus.Queued or BuildStatus.Running).ToArray();
        var rules = SourceRules();
        var entries = new List<TrashDeletionEntry>();
        var moves = new List<PurgeMove>();
        var credentials = new List<Guid>();
        var replacements = new Dictionary<string, PackageSourceEntry>();
        var selected = (request.Items ?? []).ToHashSet();
        bool Includes(TrashItem item) => request.All || selected.Contains(item);
        var removedRecipes = new List<Edition>();

        foreach (var recipe in recipes.Where(recipe => recipe.Archived))
        {
            var item = new TrashItem(TrashItemKind.Recipe, recipe.Id);
            if (!Includes(item))
                continue;
            var blocked = active.Any(build => build.Edition.Id == recipe.Id) ? "A build for this recipe is queued or running." : null;
            entries.Add(new TrashDeletionEntry(item, recipe.Name, ["Recipe and its settings"], blocked));
            if (blocked is null)
            {
                removedRecipes.Add(recipe);
                AddMove(EditionPath(recipe.Id));
            }
        }

        var survivors = recipes.Except(removedRecipes).ToArray();
        var retainedInputs = survivors.Concat(active.Select(build => build.Edition)).ToArray();
        var survivingReviews = retainedInputs.SelectMany(Images).Select(image => image.DependencyReviewId)
            .Concat(Contributions().Select(c => c.Mapping?.ReviewId)).OfType<Guid>().Distinct()
            .ToDictionary(id => id, GetDependencyReview);
        foreach (var review in removedRecipes.SelectMany(recipe =>
                     Images(recipe).Select(image => new { recipe.Id, image.DependencyReviewId })).Where(image => image.DependencyReviewId.HasValue)
                     .GroupBy(recipe => recipe.DependencyReviewId!.Value).Where(group => !survivingReviews.ContainsKey(group.Key)))
        {
            AddMove(ReviewDirectory(review.Key), directory: true);
            var owner = entries.FindIndex(entry => entry.Item.Id == review.First().Id);
            entries[owner] = entries[owner] with { Details = [.. entries[owner].Details, "Unshared dependency review and its package copies"] };
        }

        foreach (var image in BaseImages().Where(image => image.Archived))
        {
            var item = new TrashItem(TrashItemKind.BaseImage, image.Id);
            if (!Includes(item))
                continue;
            var blocked = image.BuiltIn ? "This base image is supplied by Studio." :
                ReferenceBlock(retainedInputs, edition => edition.BaseId == image.Id);
            entries.Add(new TrashDeletionEntry(item, image.Name, ["Base image registration"], blocked));
            if (blocked is null)
                AddMove(BasePath(image.Id));
        }

        var retainedHosts = new List<SavedHost>();
        foreach (var host in SavedHosts())
        {
            var item = new TrashItem(TrashItemKind.HostDefinition, host.Id);
            if (features?.ApplicationBundles == true && host.Archived && Includes(item))
            {
                entries.Add(new TrashDeletionEntry(item, host.Name, ["Host settings and package choices. Installed applications stay unchanged."]));
                AddMove(SavedHostFile(host.Id));
            }
            else retainedHosts.Add(host);
        }

        foreach (var source in sources)
        {
            var item = new TrashItem(TrashItemKind.PackageSource, source.Id);
            var removeSource = false;
            if (source.Archived && Includes(item))
            {
                var matchingRules = rules.Where(rule => rule.SourceId == source.Id).Select(rule => rule.Pattern).ToArray();
                var blocked = retainedHosts.FirstOrDefault(h => h.Host.SourceId == source.Id) is { } dependent
                    ? $"Used by host definition {dependent.Name}." : matchingRules.Length > 0 ? "Used by dependency rules for " + string.Join(", ", matchingRules) + "." :
                    ReferenceBlock(retainedInputs, edition => edition.SourceId == source.Id ||
                        edition.Startup?.Feeds.Any(feed => feed.Connected && feed.Id == source.Id) == true ||
                        edition.DependencyReviewId is { } id && survivingReviews[id].Packages.Any(package => package.SourceId == source.Id));
                var details = new List<string> { "Package source registration" };
                var savedCredentials = secrets.Exists(source.Id);
                if (savedCredentials)
                    details.Add("Saved feed credentials");
                var feedDirectory = FeedDirectory(source.Id);
                if (Directory.Exists(feedDirectory))
                    details.AddRange(Directory.EnumerateFiles(feedDirectory, "*.nupkg").Select(Path.GetFileName)
                        .Order(StringComparer.Ordinal).Select(file => "Studio package archive " + file));
                entries.Add(new TrashDeletionEntry(item, source.Name, details.ToArray(), blocked));
                if (blocked is null)
                {
                    removeSource = true;
                    AddMove(SourcePath(source.Id));
                    AddMove(feedDirectory, directory: true);
                    if (savedCredentials)
                        credentials.Add(source.Id);
                }
            }

            var removedPackages = new List<PackageSelection>();
            foreach (var package in source.DeletedPackages ?? [])
            {
                var version = new TrashItem(TrashItemKind.PackageVersion, source.Id, package);
                if (!Includes(version))
                    continue;
                var dependent = retainedHosts.FirstOrDefault(h => h.Host.SourceId == source.Id &&
                    h.Host.Packages.Any(pin => SamePackage(pin, package)));
                var blocked = dependent is not null ? $"Used by host definition {dependent.Name}." :
                    ReferenceBlock(retainedInputs, edition => edition.SourceId == source.Id &&
                    (edition.Packages ?? [SamplePackage]).Any(pin => SamePackage(pin, package)));
                entries.Add(new TrashDeletionEntry(version, $"{package.Id} {package.Version} · {source.Name}",
                    [removeSource ? "Included with the package source" : "Uploaded package archive"], blocked));
                if (!removeSource && blocked is null)
                {
                    AddMove(Path.Combine(FeedDirectory(source.Id), package.FileName));
                    removedPackages.Add(package);
                }
            }
            if (removedPackages.Count > 0)
            {
                var remaining = source.DeletedPackages!.Except(removedPackages).ToArray();
                var path = AddMove(SourcePath(source.Id), replace: true);
                replacements.Add(path, source with { DeletedPackages = remaining.Length == 0 ? null : remaining });
            }
        }

        foreach (var build in builds.Where(build => build.Archived))
        {
            var item = new TrashItem(TrashItemKind.Build, build.Id);
            if (!Includes(item))
                continue;
            var isActive = build.Status is BuildStatus.Queued or BuildStatus.Running || build.RuntimeValidation?.Active == true || build.Push?.Active == true;
            entries.Add(new TrashDeletionEntry(item, $"{build.Edition.Name} · {build.CreatedAt:u}",
                ["Build record and any stored inputs, image archives, locks, receipts, and CI bundles"],
                build.Push?.Active == true ? "A registry push is pending." :
                build.RuntimeValidation?.Active == true ? "Runtime validation is in progress." :
                    isActive ? "This build is queued or running." : null));
            if (!isActive)
            {
                AddMove(BuildPath(build.Id));
                AddMove(BuildDirectory(build.Id), directory: true);
            }
        }

        if (!request.All && selected.Count != entries.Count)
            throw new TrashChangedException();
        var journal = new PurgeJournal(moves.ToArray(), credentials.ToArray());
        var fingerprint = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { entries, journal, replacements }, Json)));
        return new PurgePlan(new TrashDeletionPreview(fingerprint, entries.ToArray()), journal, replacements);

        string AddMove(string path, bool directory = false, bool replace = false)
        {
            var relative = Path.GetRelativePath(root, path);
            if (directory ? Directory.Exists(path) : File.Exists(path))
                moves.Add(new PurgeMove(relative, directory, replace));
            return relative;
        }
    }

    private static string? ReferenceBlock(IEnumerable<Edition> inputs, Func<ManualImage, bool> references)
    {
        var names = inputs.Where(recipe => Images(recipe).Any(references)).Select(edition => edition.Name).Distinct().Order(StringComparer.Ordinal).ToArray();
        return names.Length == 0 ? null : "Used by recipes or builds for " + string.Join(", ", names) + ".";
    }

    private void RecoverTrashDeletes()
    {
        if (!Directory.Exists(PurgeRoot))
            return;
        foreach (var directory in Directory.EnumerateDirectories(PurgeRoot)
                     .Where(path => Guid.TryParseExact(Path.GetFileName(path), "N", out _)))
        {
            var committed = Path.Combine(directory, "committed.json");
            var pending = Path.Combine(directory, "pending.json");
            if (File.Exists(committed))
                FinishTrashDelete(directory, Read<PurgeJournal>(committed));
            else if (File.Exists(pending))
                RollBackTrashDelete(directory, Read<PurgeJournal>(pending));
            else
                Directory.Delete(directory, recursive: true);
        }
    }

    private void RollBackTrashDelete(string directory, PurgeJournal journal)
    {
        for (var index = journal.Moves.Length - 1; index >= 0; index--)
        {
            var move = journal.Moves[index];
            var saved = Path.Combine(directory, index + ".old");
            var path = ResolveImportPath(root, move.Path);
            if (move.Directory && Directory.Exists(saved))
                Directory.Move(saved, path);
            else if (File.Exists(saved))
                File.Move(saved, path, overwrite: move.Replace);
        }
        foreach (var id in journal.Credentials)
            LocalTrashSecrets().FinishTrashDelete(id, Path.GetFileName(directory), committed: false);
        Directory.Delete(directory, recursive: true);
    }

    private bool FinishTrashDelete(string directory, PurgeJournal journal)
    {
        try
        {
            foreach (var id in journal.Credentials)
                LocalTrashSecrets().FinishTrashDelete(id, Path.GetFileName(directory), committed: true);
            for (var index = 0; index < journal.Moves.Length; index++)
            {
                var saved = Path.Combine(directory, index + ".old");
                if (journal.Moves[index].Directory && Directory.Exists(saved))
                    Directory.Delete(saved, recursive: true);
                else
                    File.Delete(saved);
            }
            File.Delete(Path.Combine(directory, "committed.json"));
            Directory.Delete(directory);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private FeedSecrets LocalTrashSecrets() => secrets is FeedSecrets local
        ? local
        : throw new InvalidOperationException("Permanent deletion is available only in the local worker.");
}
