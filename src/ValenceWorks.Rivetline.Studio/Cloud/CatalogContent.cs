using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace ValenceWorks.Rivetline.Studio.Cloud;

// One self-contained ZIP per workspace and ETag. Only installed package archives
// participate. Publisher bundles, drafts and separate feed reviews stay verbatim.
internal static class CatalogContent
{
    private const string Prefix = ".rivetline/";
    private const string Index = Prefix + "packages-v1.json";
    private const string Objects = Prefix + "sha512/";
    private const int IndexLimit = 16 * 1024 * 1024;
    private sealed record ObjectPaths(string Hash, string[] Paths);

    internal static bool IsPackage(string name) =>
        name.Split('/') is ["applications", var id, "application", "profile", "archives", _, ..] &&
        Guid.TryParseExact(id, "N", out _) && name.EndsWith(".nupkg", StringComparison.OrdinalIgnoreCase);

    internal static async Task<string> HashAsync(string file, CancellationToken token)
    {
        await using var stream = File.OpenRead(file);
        return Convert.ToHexStringLower(await SHA512.HashDataAsync(stream, token));
    }

    // Return the bytes omitted by sharing, so quota checks still bound extraction.
    internal static async Task<long> WriteAsync(string catalog, string destination, CancellationToken token)
    {
        var packages = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        long shared = 0;
        using var zip = ZipFile.Open(destination, ZipArchiveMode.Create);
        foreach (var file in Directory.EnumerateFileSystemEntries(catalog, "*", SearchOption.AllDirectories))
        {
            token.ThrowIfCancellationRequested();
            var name = Path.GetRelativePath(catalog, file).Replace(Path.DirectorySeparatorChar, '/');
            if (name == ".rivetline" || name.StartsWith(Prefix, StringComparison.Ordinal))
                throw new InvalidDataException("Reserved catalog directory.");
            if (Directory.Exists(file))
            {
                if (!Directory.EnumerateFileSystemEntries(file).Any()) zip.CreateEntry(name + "/");
            }
            else if (IsPackage(name))
            {
                var hash = await HashAsync(file, token);
                if (!packages.TryGetValue(hash, out var paths)) packages.Add(hash, paths = []);
                else shared += new FileInfo(file).Length;
                paths.Add(name);
            }
            else await zip.CreateEntryFromFileAsync(file, name, CompressionLevel.NoCompression, token);
        }
        if (packages.Count == 0) return 0;

        // Put shared bytes together, then group version-specific bytes by application
        // so an upgrade can skip the shared region without reading through it.
        var index = packages.Select(p => new ObjectPaths(p.Key, p.Value.ToArray()))
            .OrderByDescending(p => p.Paths.Length > 1).ThenBy(p => p.Paths[0], StringComparer.Ordinal).ToArray();
        foreach (var item in index)
            await zip.CreateEntryFromFileAsync(Path.Combine(catalog, item.Paths[0]), Objects + item.Hash, CompressionLevel.NoCompression, token);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(index);
        if (bytes.Length > IndexLimit) throw new InvalidDataException("The catalog package index is too large.");
        await using var output = await zip.CreateEntry(Index, CompressionLevel.NoCompression).OpenAsync(token);
        await output.WriteAsync(bytes, token);
        return shared;
    }

    internal sealed record Entry(string Name, long Length, string[] Paths, string? Hash = null);

    internal static async Task<Entry[]> ReadAsync(ZipArchive zip, CancellationToken token)
    {
        var result = new List<Entry>();
        var objects = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in zip.Entries)
        {
            var name = entry.FullName;
            if (!names.Add(name)) throw InvalidIndex();
            if (name.StartsWith(Objects, StringComparison.Ordinal)) objects.Add(name, entry);
            else if (name == Index) continue;
            else if (name.StartsWith(Prefix, StringComparison.Ordinal)) throw InvalidIndex();
            else result.Add(new(name, entry.Length, [name]));
        }
        if (zip.GetEntry(Index) is not { } marker)
        {
            if (objects.Count != 0) throw InvalidIndex();
            return result.ToArray(); // Original path-based catalog.
        }
        if (marker.Length > IndexLimit || result.Any(e => IsPackage(e.Name))) throw InvalidIndex();
        await using var source = await marker.OpenAsync(token);
        ObjectPaths[]? index;
        try { index = await JsonSerializer.DeserializeAsync<ObjectPaths[]>(source, cancellationToken: token); }
        catch (JsonException) { throw InvalidIndex(); }
        if (index is not { Length: > 0 }) throw InvalidIndex();
        foreach (var item in index)
        {
            if (item?.Hash is not { Length: 128 } || !item.Hash.All(char.IsAsciiHexDigitLower) ||
                item.Paths is not { Length: > 0 } || !objects.Remove(Objects + item.Hash, out var entry)) throw InvalidIndex();
            foreach (var path in item.Paths)
                if (path is null || !IsPackage(path) || path.Contains('\\') || path.Split('/').Any(s => s is "" or "." or "..") ||
                    !names.Add(path)) throw InvalidIndex();
            result.Add(new(entry.FullName, entry.Length, item.Paths, item.Hash));
        }
        if (objects.Count != 0) throw InvalidIndex();
        // Reject unbounded fan-out before creating any files, even for partial reads.
        var remaining = Entitlements.PreviewEntitlements.CatalogLimit;
        foreach (var entry in result)
        {
            if (entry.Length > remaining / entry.Paths.Length) throw InvalidIndex();
            remaining -= entry.Length * entry.Paths.Length;
        }
        return result.ToArray();
    }

    private static InvalidDataException InvalidIndex() => new("Invalid catalog package index.");
}
