using System.Collections.Concurrent;
using Azure;
using Azure.Storage.Blobs;

namespace ValenceWorks.Rivetline.Studio.Cloud;

// Created per read-only review under the workspace lock. Both versions can use
// this request's hashes. Never carry them over to another request or a build.
internal sealed class CatalogPackages(BlobClient blob, ETag version, string catalog, ReviewPlans plans, ReviewTimings? timings = null)
{
    internal ReviewPlans Plans => plans;
    private readonly ConcurrentDictionary<string, string> hashes = new(StringComparer.Ordinal);

    // Called by parallel readers after verifying the extracted file. A copy at
    // another path still needs its own check, even for the same content address.
    private static string Pin(string hex) => "sha512:" + Convert.ToBase64String(Convert.FromHexString(hex));

    internal bool AlreadyVerified(string path, string hex) =>
        hashes.TryGetValue(path, out var actual) && actual == Pin(hex);

    internal void Verified(string path, string hex) => hashes[path] = Pin(hex);

    internal string PackageHash(string path)
    {
        if (hashes.TryGetValue(path, out var hash))
        {
            timings?.ReusePin();
            return hash;
        }
        return hashes[path] = Workspace.HashPackage(path, timings);
    }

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
        AddedBytes += await CatalogArchive.ExtractAsync(blob, version, catalog, CatalogScope.Packages, token, requested, timings, this);
    }
}
