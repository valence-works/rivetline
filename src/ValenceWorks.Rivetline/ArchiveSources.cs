using System.Text.RegularExpressions;

namespace ValenceWorks.Rivetline;

// Curated archives are final inputs. Never run NuGet resolution or substitute a different version.
internal static partial class PackageInputs
{
    private sealed record Inventory(IReadOnlyList<Row> Packages, string? SchemaVersion);
    private sealed record Row(string Id, string Version, string? Hash, string? Sha512);
    private sealed record CachePin(string Version, string Sha256);

    private static async Task<PackageArchive[]> PrepareSourcesAsync(TargetRecipe target, TargetLock? locked,
        string root, string workspace, string destination, CancellationToken token)
    {
        var selected = new List<PackageArchive>();
        var paths = new List<string>();
        foreach (var source in target.PackageSources!)
        {
            if (source is null) throw InvalidSource();
            if (source.NuGetCache is not null)
            {
                if (source.Directory != null || source.Image != null || source.Inventory != null || source.Include != null)
                    throw InvalidSource();
                var cache = Environment.GetEnvironmentVariable("NUGET_PACKAGES") ??
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");
                var pins = await DistributionFiles.ReadAsync<Dictionary<string, CachePin>>(Path.GetFullPath(source.NuGetCache, root), token);
                if (pins.Count == 0) throw InvalidSource();
                foreach (var (id, pin) in pins)
                {
                    if (pin is null) throw InvalidSource();
                    ValidateId(id, target);
                    var version = ExactVersion(pin.Version, target).ToNormalizedString();
                    var file = Path.Combine(cache, id.ToLowerInvariant(), version.ToLowerInvariant(), ArchiveName(id, version));
                    if (await DistributionFiles.HashAsync(file, token) != "sha256:" + pin.Sha256)
                        throw new BuildInputException(DistributionFailureCategory.Integrity, $"Cached package hash differs for '{id}'.");
                    var identity = ReadIdentity(file);
                    if (!StringComparer.OrdinalIgnoreCase.Equals(id, identity.Id)) throw InvalidSource();
                    selected.Add(new PackageArchive(identity.Id, version, await FileHashAsync(file, token)));
                    paths.Add(file);
                }
                continue;
            }

            if (string.IsNullOrWhiteSpace(source.Directory)) throw InvalidSource();
            string folder;
            string? inventory;
            if (source.Image is not null)
            {
                var stage = Directory.CreateDirectory(Path.Combine(workspace, $"source-{paths.Count}")).FullName;
                folder = Directory.CreateDirectory(Path.Combine(stage, "archives")).FullName;
                inventory = Path.Combine(stage, "inventory.json");
                await ReadImageAsync(source, target.Platform, stage, token);
            }
            else
            {
                folder = Path.GetFullPath(source.Directory, root);
                inventory = source.Inventory == null ? null : Path.GetFullPath(source.Inventory, root);
            }
            var files = Directory.GetFiles(folder, "*.nupkg");
            IReadOnlyList<Row> rows;
            if (inventory != null)
            {
                var document = await DistributionFiles.ReadAsync<Inventory>(inventory, token, lenient: true);
                if (source.Image != null && document.SchemaVersion != "2.0") throw InvalidSource();
                rows = document.Packages;
                if (rows is null || rows.Any(row => row is null || (row.Hash is null) == (row.Sha512 is null)))
                    throw InvalidSource();
            }
            else
            {
                var local = new List<Row>();
                foreach (var file in files)
                {
                    var (id, version) = ReadIdentity(file);
                    local.Add(new Row(id, version, await FileHashAsync(file, token), null));
                }
                rows = local;
            }

            var include = source.Include?.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var count = selected.Count;
            foreach (var row in rows)
            {
                if (include != null && !include.Contains(row.Id)) continue;
                ValidateId(row.Id, target);
                var version = ExactVersion(row.Version, target).ToNormalizedString();
                var hash = row.Hash is { } value ? (value.StartsWith("sha512:", StringComparison.Ordinal) ? value[7..] : value)
                    : Convert.ToBase64String(Convert.FromHexString(row.Sha512!));
                selected.Add(new PackageArchive(row.Id, version, hash));
                var name = ArchiveName(row.Id, version);
                var matches = files.Where(f => Path.GetFileName(f).Equals(name, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (matches.Length != 1)
                    throw new BuildInputException(DistributionFailureCategory.Integrity, $"Expected exactly one archive for '{row.Id} {version}'.");
                paths.Add(matches[0]);
            }
            if (selected.Count == count || (include != null && (include.Count != source.Include!.Length ||
                !include.SetEquals(selected.Skip(count).Select(p => p.Id)))))
                throw InvalidSource();
        }

        var packages = Normalize(selected, target);
        if (locked != null && !packages.SequenceEqual(locked.Packages))
            throw new BuildInputException(DistributionFailureCategory.Integrity, "The selected archives differ from the distribution lock.");
        await CopyLockedAsync(packages, paths, destination, target, token);
        return packages;
    }

    private static async Task ReadImageAsync(ArchiveSource source, string platform, string stage, CancellationToken token)
    {
        if (!PinnedImage().IsMatch(source.Image!) || source.Inventory is null)
            throw InvalidSource();
        var directory = AssemblyContext.Absolute(source.Directory!);
        var inventory = AssemblyContext.Absolute(source.Inventory);
        var container = await Command.RunAsync("docker", ["create", "--platform", platform, source.Image!], stage, token, true);
        if (!Regex.IsMatch(container, @"\A[0-9a-f]{64}\z")) throw InvalidSource();
        try
        {
            await Command.RunAsync("docker", ["cp", $"{container}:{inventory}", "inventory.json"], stage, token);
            await Command.RunAsync("docker", ["cp", $"{container}:{directory}/.", "archives"], stage, token);
            if (File.GetAttributes(Path.Combine(stage, "inventory.json")).HasFlag(FileAttributes.ReparsePoint))
                throw InvalidSource();
        }
        finally
        {
            await Command.RunAsync("docker", ["rm", "-v", container], stage, CancellationToken.None);
        }
    }

    private static BuildInputException InvalidSource() => new(DistributionFailureCategory.InvalidInput,
        "Expected an unambiguous archive source, a pinned image and inventory, or a cache pin file. Check included package IDs.");

    [GeneratedRegex(@"\A[a-z0-9][a-z0-9._:/-]*@sha256:[0-9a-f]{64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex PinnedImage();
}
