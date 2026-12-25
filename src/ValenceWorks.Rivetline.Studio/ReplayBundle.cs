using System.IO.Compression;

namespace ValenceWorks.Rivetline.Studio;

internal static class ReplayBundle
{
    internal static void Create(string path, string input, string lockPath, CompressionLevel compression, string? requirementsPath = null)
    {
        var recipe = DistributionFiles.ReadSnapshot<DistributionRecipe>(File.ReadAllBytes(Path.Combine(input, "recipe.json"))).Model;
        var feeds = recipe.Targets.Select(t => t.PackageFeed).OfType<string>().ToHashSet(StringComparer.Ordinal);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var entry in new DirectoryInfo(input).EnumerateFileSystemInfos("*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(input, entry.FullName).Replace(Path.DirectorySeparatorChar, '/');
            if (entry is DirectoryInfo directory)
            {
                // Git drops empty directories. Only mark offline feeds, never hashed build contexts.
                if (!directory.EnumerateFileSystemInfos().Any())
                    zip.CreateEntry(relative + (feeds.Contains(relative) ? "/.gitkeep" : "/"));
                continue;
            }
            var isBase = relative.StartsWith("base/", StringComparison.Ordinal) || relative.StartsWith("bases/", StringComparison.Ordinal);
            zip.CreateEntryFromFile(entry.FullName, relative, isBase ? CompressionLevel.NoCompression : compression);
        }
        if (requirementsPath is not null) zip.CreateEntryFromFile(requirementsPath, "application-requirements.json");
        zip.CreateEntryFromFile(lockPath, "distribution.lock.json");
    }
}
