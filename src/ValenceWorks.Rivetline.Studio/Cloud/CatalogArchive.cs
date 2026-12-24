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
        IReadOnlySet<string>? requested = null, ReviewTimings? timings = null, CatalogPackages? packages = null)
    {
        // Avoid megabytes of read-ahead for metadata, but allow a single
        // large package to stream without a round trip every 256 KiB.
        const int bulk = 4 * 1024 * 1024;
        var bufferSize = scope == CatalogScope.Metadata ? 256 * 1024 : requested is { Count: < 16 } ? 1024 * 1024 : bulk;
        await using var archive = await OpenAsync(blob, version, bufferSize, token, timings);
        CatalogContent.Entry[] all;
        using (timings?.Open.Start())
            all = await CatalogContent.ReadAsync(archive, token);
        if (requested is null)
            return await ExtractEntriesAsync(archive, all, catalog, scope, token);

        var entries = all.Where(e => e.Paths.Any(requested.Contains)).ToArray();
        var bytes = entries.Sum(e => e.Length);
        if (entries.Length < 64 || bytes < 16 * 1024 * 1024)
            return await ExtractEntriesAsync(archive, entries, catalog, scope, token, requested, timings, packages);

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
            if (batch.Key == 0) return await ExtractEntriesAsync(archive, batch, catalog, scope, token, requested, timings, packages);
            await using var reader = await OpenAsync(blob, version, bulk, token, timings);
            return await ExtractEntriesAsync(reader, batch, catalog, scope, token, requested, timings, packages);
        }));
        return sizes.Sum();
    }

    private static async Task<ZipArchive> OpenAsync(BlobClient blob, ETag version, int bufferSize, CancellationToken token, ReviewTimings? timings)
    {
        using var measure = timings?.Open.Start();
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

    internal static async Task<long> RestoreAsync(ZipArchive archive, string catalog, CancellationToken token) =>
        await ExtractEntriesAsync(archive, await CatalogContent.ReadAsync(archive, token), catalog, CatalogScope.Complete, token);

    private static async Task<long> ExtractEntriesAsync(ZipArchive archive, IEnumerable<CatalogContent.Entry> entries,
        string catalog, CatalogScope scope, CancellationToken token, IReadOnlySet<string>? requested = null, ReviewTimings? timings = null, CatalogPackages? packages = null)
    {
        var root = Path.GetFullPath(catalog) + Path.DirectorySeparatorChar;
        string Destination(string name)
        {
            var path = Path.GetFullPath(name, root);
            return path.StartsWith(root, StringComparison.Ordinal) ? path : throw new InvalidDataException("Invalid workspace archive path.");
        }

        async Task VerifyAsync(string file, string expected, string message)
        {
            if (packages?.AlreadyVerified(file, expected) == true)
            {
                timings?.ReuseContentHash();
                return;
            }
            using var measure = timings?.ContentHash.Start();
            if (await CatalogContent.HashAsync(file, token) != expected)
                throw new InvalidDataException(message);
            packages?.Verified(file, expected);
        }

        long bytes = 0;
        foreach (var item in entries)
        {
            token.ThrowIfCancellationRequested();
            if (scope == CatalogScope.Metadata && item.Hash is not null) continue;
            // Another version in this exact snapshot may already have the object.
            // Verify the source once per request. Each path gets an independent file.
            var existing = requested is not null && item.Hash is not null && item.Paths.Length > 1
                ? item.Paths.Select(Destination).FirstOrDefault(File.Exists) : null;
            if (existing is not null)
                await VerifyAsync(existing, item.Hash!, "Cached package content changed.");
            for (var i = 0; i < item.Paths.Length; i++)
            {
                var name = item.Paths[i];
                if (requested is not null && !requested.Contains(name)) continue;
                var path = Destination(name);
                if (Path.EndsInDirectorySeparator(path))
                {
                    if (item.Length != 0) throw new InvalidDataException("Invalid workspace directory.");
                    Directory.CreateDirectory(path);
                    continue;
                }
                if (scope != CatalogScope.Complete && Skip(name, scope)) continue;
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                if (existing is null)
                {
                    using (timings?.Extract.Start())
                        await archive.GetEntry(item.Name)!.ExtractToFileAsync(path, overwrite: false, token);
                    if (item.Hash is not null)
                        await VerifyAsync(path, item.Hash, "Catalog package content changed.");
                    existing = path;
                }
                else
                {
                    using var measure = timings?.Copy.Start();
                    File.Copy(existing, path);
                }
                if (item.Modes is { } modes && !OperatingSystem.IsWindows())
                    File.SetUnixFileMode(path, (UnixFileMode)modes[i]);
                bytes += item.Length;
            }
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
