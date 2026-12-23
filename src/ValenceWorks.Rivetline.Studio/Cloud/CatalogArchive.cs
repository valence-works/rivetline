using System.IO.Compression;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;

namespace ValenceWorks.Rivetline.Studio.Cloud;

internal static class CatalogArchive
{
    // Studio writes a seekable ZIP with uncompressed entries. Read its directory at
    // the end, then fetch only the ranges needed for this read-only operation.
    internal static async Task<long> ExtractAsync(BlobClient blob, ETag version, string catalog, CatalogScope scope, CancellationToken token,
        IReadOnlySet<string>? requested = null)
    {
        // Avoid megabytes of read-ahead for metadata, but allow a single
        // large package to stream without a round trip every 256 KiB.
        const int bulk = 4 * 1024 * 1024;
        var bufferSize = scope == CatalogScope.Metadata ? 256 * 1024 : requested is { Count: < 16 } ? 1024 * 1024 : bulk;
        await using var archive = await OpenAsync(blob, version, bufferSize, token);
        if (requested is null)
            return await ExtractEntriesAsync(archive.Entries, catalog, scope, token);

        var entries = archive.Entries.Where(e => requested.Contains(e.FullName)).ToArray();
        var bytes = entries.Sum(e => e.Length);
        if (entries.Length < 64 || bytes < 16 * 1024 * 1024)
            return await ExtractEntriesAsync(entries, catalog, scope, token);

        // Keep adjacent entries together for read-ahead. Split by bytes, since a
        // handful of large packages can dominate the transfer. Each of at most
        // four readers owns its ZIP stream and uses the same workspace version.
        var batchSize = (bytes + 3) / 4;
        long offset = 0;
        var batches = entries.GroupBy(entry =>
        {
            var batch = offset / batchSize;
            offset += entry.Length;
            return Math.Min(batch, 3);
        });
        var sizes = await Task.WhenAll(batches.Select(async batch =>
        {
            if (batch.Key == 0) return await ExtractEntriesAsync(batch, catalog, scope, token);
            await using var reader = await OpenAsync(blob, version, bulk, token);
            return await ExtractEntriesAsync(batch.Select(e => reader.GetEntry(e.FullName)!), catalog, scope, token);
        }));
        return sizes.Sum();
    }

    private static async Task<ZipArchive> OpenAsync(BlobClient blob, ETag version, int bufferSize, CancellationToken token)
    {
        var options = new BlobOpenReadOptions(allowModifications: false)
        {
            Conditions = new BlobRequestConditions { IfMatch = version },
            BufferSize = bufferSize
        };
        var stream = await blob.OpenReadAsync(options, token);
        try
        {
            // Prime the tail so the synchronous directory lookup normally fits in memory.
            stream.Seek(-Math.Min(stream.Length, 256 * 1024), SeekOrigin.End);
            await stream.ReadExactlyAsync(new byte[1], token);
            return await ZipArchive.CreateAsync(stream, ZipArchiveMode.Read, leaveOpen: false, null, token);
        }
        catch
        {
            await stream.DisposeAsync();
            throw;
        }
    }

    private static async Task<long> ExtractEntriesAsync(IEnumerable<ZipArchiveEntry> entries, string catalog, CatalogScope scope, CancellationToken token)
    {
        var root = Path.GetFullPath(catalog) + Path.DirectorySeparatorChar;
        long bytes = 0;
        foreach (var entry in entries)
        {
            token.ThrowIfCancellationRequested();
            var path = Path.GetFullPath(entry.FullName, root);
            if (!path.StartsWith(root, StringComparison.Ordinal))
                throw new InvalidDataException("Invalid workspace archive path.");
            if (Path.EndsInDirectorySeparator(path))
            {
                if (entry.Length != 0) throw new InvalidDataException("Invalid workspace directory.");
                Directory.CreateDirectory(path);
                continue;
            }
            if (Skip(entry.FullName, scope)) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await entry.ExtractToFileAsync(path, overwrite: false, token);
            bytes += entry.Length;
        }
        return bytes;
    }

    private static bool Skip(string name, CatalogScope scope)
    {
        var parts = name.Split('/');
        if (parts is not ["applications", var id, "application", ..] || !Guid.TryParseExact(id, "N", out _))
            return false;
        return parts is [_, _, _, "bundle.zip"] ||
            scope == CatalogScope.Metadata && parts is [_, _, _, "profile", "archives", ..] &&
            name.EndsWith(".nupkg", StringComparison.OrdinalIgnoreCase);
    }
}
