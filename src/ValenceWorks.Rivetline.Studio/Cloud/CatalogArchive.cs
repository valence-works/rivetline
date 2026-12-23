using System.IO.Compression;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;

namespace ValenceWorks.Rivetline.Studio.Cloud;

internal static class CatalogArchive
{
    // Studio writes a seekable ZIP with uncompressed entries. Read its directory at
    // the end, then fetch only the ranges needed for this read-only operation.
    internal static async Task<long> ExtractAsync(BlobClient blob, ETag version, string catalog, CatalogScope scope, CancellationToken token)
    {
        var options = new BlobOpenReadOptions(allowModifications: false)
        {
            Conditions = new BlobRequestConditions { IfMatch = version },
            BufferSize = scope == CatalogScope.Metadata ? 256 * 1024 : 4 * 1024 * 1024
        };
        await using var stream = await blob.OpenReadAsync(options, token);
        // ZipArchive enumerates its central directory synchronously. Prime the
        // tail asynchronously so typical directories fit in the SDK read buffer.
        stream.Seek(-Math.Min(stream.Length, 256 * 1024), SeekOrigin.End);
        await stream.ReadExactlyAsync(new byte[1], token);
        await using var archive = await ZipArchive.CreateAsync(stream, ZipArchiveMode.Read, false, null, token);
        var root = Path.GetFullPath(catalog) + Path.DirectorySeparatorChar;
        long bytes = 0;
        foreach (var entry in archive.Entries)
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
