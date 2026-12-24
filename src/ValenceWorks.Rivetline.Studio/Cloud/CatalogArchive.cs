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
        var batches = Batches(entries, catalog);
        var sizes = await Task.WhenAll(batches.Select(async (batch, index) =>
        {
            if (index == 0) return await ExtractEntriesAsync(archive, batch, catalog, scope, token, requested, timings, packages);
            await using var reader = await OpenAsync(blob, version, bulk, token, timings);
            return await ExtractEntriesAsync(reader, batch, catalog, scope, token, requested, timings, packages);
        }));
        return sizes.Sum();
    }

    // Only the missing bytes determine how many independent blob readers to open.
    // Keep each reader's downloads contiguous in archive order for read-ahead.
    // Local work is a separate pass so one large cached object cannot put all
    // the downloads on the same reader. Extraction still verifies each source.
    internal static IReadOnlyList<CatalogContent.Entry>[] Batches(CatalogContent.Entry[] entries, string catalog)
    {
        const int mib = 1024 * 1024;
        if (entries.Length < 64 || entries.Sum(item => item.Length) < 16 * mib) return [entries];

        var groups = entries.ToLookup(item => item.Hash is not null && item.Paths.Length > 1 &&
            item.Paths.Any(name => File.Exists(Path.Combine(catalog, name))));
        var downloads = groups[false];
        var bytes = downloads.Sum(item => item.Length);
        if (bytes < 16 * mib) return [entries];

        // Limit read-ahead to 24 MiB even for the largest plans.
        var count = bytes >= 96 * mib ? 6 : 4;

        var batches = Enumerable.Range(0, count).Select(_ => new List<CatalogContent.Entry>()).ToArray();
        void Distribute(IEnumerable<CatalogContent.Entry> items, long total)
        {
            var width = Math.Max(1, (total + batches.Length - 1) / batches.Length);
            long offset = 0;
            foreach (var item in items)
            {
                // A large package straddling a boundary goes to the reader
                // responsible for most of its bytes.
                var bucket = Math.Min((offset + item.Length / 2) / width, batches.Length - 1);
                batches[bucket].Add(item);
                offset += item.Length;
            }
        }
        Distribute(downloads, bytes);
        // An oversized object can span multiple buckets. Never open a
        // separate ZIP reader just to copy a file already on disk.
        batches = batches.Where(batch => batch.Count != 0).ToArray();
        Distribute(groups[true], groups[true].Sum(item => item.Length));
        return batches;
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
            if (packages?.Capture(file, expected, token) != true && await CatalogContent.HashAsync(file, token) != expected)
                throw new InvalidDataException(message);
            packages?.Verified(file, expected);
        }

        long bytes = 0;
        foreach (var item in entries)
        {
            token.ThrowIfCancellationRequested();
            if (scope == CatalogScope.Metadata && item.Hash is not null) continue;
            // Another version in this exact snapshot may already have the object.
            // Check the source before copying. Each path gets an independent file.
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
                    packages?.Copied(existing, path);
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
