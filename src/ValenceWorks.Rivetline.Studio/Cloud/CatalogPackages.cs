using Azure;
using Azure.Storage.Blobs;

namespace ValenceWorks.Rivetline.Studio.Cloud;

// Per request, shared by the two installed versions in an upgrade. Only the files
// survive in the ETag-checked cache. Never retain a plan or its approval.
internal sealed class CatalogPackages(BlobClient blob, ETag version, string catalog, ReviewTimings? timings = null)
{
    internal long AddedBytes { get; private set; }

    internal async Task EnsureAsync(string profile, IEnumerable<(string Feed, PackageArchive Package)> packages, CancellationToken token)
    {
        var requested = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (feed, package) in packages)
        {
            token.ThrowIfCancellationRequested();
            var name = new PackageSelection(package.Id, package.Version).FileName;
            if (Path.GetFileName(name) != name) throw new ArgumentException("Invalid package identity.");
            var path = Path.Combine(profile, feed, name);
            if (!File.Exists(path))
                requested.Add(Path.GetRelativePath(catalog, path).Replace('\\', '/'));
        }
        // Packages from separate dependency reviews live outside the installed
        // profile. The existing resolver still checks those if no staged file exists.
        if (requested.Count == 0) return;
        using var measure = timings?.Fetch.Start();
        AddedBytes += await CatalogArchive.ExtractAsync(blob, version, catalog, CatalogScope.Packages, token, requested, timings);
    }
}
