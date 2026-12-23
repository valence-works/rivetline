using System.IO.Compression;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using ValenceWorks.Rivetline.Studio.Entitlements;

namespace ValenceWorks.Rivetline.Studio.Cloud;

// Operator-only, one workspace per invocation. Never start the web server or workers.
internal static class CatalogRewrite
{
    internal static async Task<int> RunAsync(string[] args)
    {
        if (args is not [var id, "compact" or "expand"] || !Guid.TryParseExact(id, "D", out var workspace) || workspace == Guid.Empty)
        {
            Console.Error.WriteLine("Usage: rewrite-cloud-catalog <workspace-guid> compact|expand");
            return 2;
        }
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
            var builder = WebApplication.CreateBuilder();
            if (!builder.Configuration.GetValue<bool>("Cloud:Enabled")) throw new InvalidOperationException();
            await using var app = Hosting.StudioHosting.Build(builder);
            var files = app.Services.GetRequiredService<CloudWorkspaceFiles>();
            await app.Services.GetRequiredService<CloudWorkspaceLock>().RunAsync(workspace, async () =>
            {
                var report = await files.RewriteAsync(workspace, args[1] == "compact", timeout.Token);
                Console.WriteLine(report);
            }, timeout.Token);
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"Catalog rewrite failed ({error.GetType().Name}). Check the current blob version before retrying.");
            return 1;
        }
    }

    internal static async Task<string> VerifyAndReplaceAsync(BlobClient blob, BlobProperties original, string catalog,
        bool compact, IStudioEntitlements entitlements, CancellationToken token)
    {
        var path = Path.Combine(Path.GetDirectoryName(catalog)!, "replacement.zip");
        long shared = 0;
        if (compact)
            shared = await CatalogContent.WriteAsync(catalog, path, token);
        else
            await ZipFile.CreateFromDirectoryAsync(catalog, path, CompressionLevel.NoCompression, false, token);
        var size = new FileInfo(path).Length;
        if (compact && size >= original.ContentLength)
            return $"Skipped compact. Stored bytes={original.ContentLength}.";
        entitlements.RequireCatalogCapacity(size + shared);

        var before = await InventoryAsync(catalog, token);
        Directory.Delete(catalog, recursive: true);
        Directory.CreateDirectory(catalog);
        using (var zip = ZipFile.OpenRead(path))
            await CatalogArchive.RestoreAsync(zip, catalog, token);
        if (!before.SequenceEqual(await InventoryAsync(catalog, token)))
            throw new InvalidDataException("Rewritten catalog did not round-trip.");

        await using var source = File.OpenRead(path);
        await blob.UploadAsync(source, new BlobUploadOptions { Conditions = new() { IfMatch = original.ETag } }, token);
        return $"Verified {before.Count} paths. Stored bytes before={original.ContentLength} after={size} shared={shared}.";
    }

    private static async Task<SortedDictionary<string, string>> InventoryAsync(string catalog, CancellationToken token)
    {
        var result = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var path in Directory.EnumerateFileSystemEntries(catalog, "*", SearchOption.AllDirectories))
        {
            token.ThrowIfCancellationRequested();
            var file = !Directory.Exists(path);
            var mode = file && !OperatingSystem.IsWindows() ? File.GetUnixFileMode(path) : 0;
            result.Add(Path.GetRelativePath(catalog, path), file ? $"{mode}:{await CatalogContent.HashAsync(path, token)}" : "directory");
        }
        return result;
    }
}
