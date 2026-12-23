using System.IO.Compression;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using ValenceWorks.Rivetline.Studio.Entitlements;

namespace ValenceWorks.Rivetline.Studio.Cloud;

internal sealed class CloudWorkspaceFiles(BlobServiceClient blobs, IConfiguration configuration, IStudioEntitlements entitlements) : IDisposable
{
    private readonly CatalogReadCache reads = new(TimeProvider.System);

    public void Dispose() => reads.Dispose();

    internal async Task RunAsync(Guid workspaceId, HttpContext context, Func<Task> endpoint)
    {
        var blob = blobs.GetBlobContainerClient("workspaces").GetBlobClient($"catalog/{workspaceId:N}.zip");
        var token = context.RequestAborted;
        var read = context.GetEndpoint()?.Metadata.GetMetadata<CatalogRead>() is { } policy &&
            string.Equals(context.Request.Method, policy.Method, StringComparison.OrdinalIgnoreCase);
        var root = Path.GetFullPath(CloudAuthentication.Required(configuration, "Cloud:WorkspaceRoot"));
        string NewDirectory() => Path.Combine(root, $"catalog-{Guid.NewGuid():N}");
        var cached = read ? reads.Take(workspaceId) : null;
        var directory = cached?.Directory ?? NewDirectory();
        var retained = false;
        try
        {
            if (cached is not null && !await IsCurrentAsync(blob, cached, token))
            {
                cached.Delete();
                cached = null;
                directory = NewDirectory();
            }
            var catalog = Path.Combine(directory, "catalog");
            var expected = cached?.Version;
            if (cached is null)
            {
                Directory.CreateDirectory(catalog);
                var (version, bytes) = await RestoreAsync(blob, Path.Combine(directory, "previous.zip"), catalog, token);
                expected = version;
                if (read && version.HasValue)
                    cached = new CatalogSnapshot(directory, version.Value, bytes);
            }
            context.Items[CloudWorkspaceAccess.CatalogKey] = catalog;
            if (!read && HttpMethods.IsPost(context.Request.Method) && !context.Request.Path.Value!.EndsWith("/worker", StringComparison.OrdinalIgnoreCase))
            {
                context.Response.OnStarting(async () =>
                {
                    if (context.Response.StatusCode is < 200 or >= 300)
                        return;
                    var updated = Path.Combine(directory, "updated.zip");
                    ZipFile.CreateFromDirectory(catalog, updated, CompressionLevel.NoCompression, includeBaseDirectory: false);
                    entitlements.RequireCatalogCapacity(new FileInfo(updated).Length);
                    await using var stream = File.OpenRead(updated);
                    var conditions = expected is { } etag
                        ? new BlobRequestConditions { IfMatch = etag }
                        : new BlobRequestConditions { IfNoneMatch = ETag.All };
                    await blob.UploadAsync(stream, new BlobUploadOptions { Conditions = conditions }, token);
                    reads.Take(workspaceId)?.Delete();
                });
            }

            await endpoint();
            if (!context.Response.HasStarted)
                await context.Response.StartAsync(token);
            if (cached is not null && context.Response.StatusCode is >= 200 and < 300 && !token.IsCancellationRequested)
            {
                reads.Return(workspaceId, cached);
                retained = true;
            }
        }
        finally
        {
            if (!retained)
                DistributionFiles.TryCleanup(() => Directory.Delete(directory, recursive: true));
        }
    }

    private static async Task<bool> IsCurrentAsync(BlobClient blob, CatalogSnapshot cached, CancellationToken token)
    {
        if (!Directory.Exists(Path.Combine(cached.Directory, "catalog"))) return false;
        try
        {
            var properties = await blob.GetPropertiesAsync(cancellationToken: token);
            return properties.Value.ETag == cached.Version;
        }
        catch (RequestFailedException error) when (error.Status == StatusCodes.Status404NotFound)
        {
            return false;
        }
    }

    private static async Task<(ETag? Version, long Bytes)> RestoreAsync(BlobClient blob, string snapshot, string catalog, CancellationToken token)
    {
        Response<BlobDownloadStreamingResult> response;
        try
        {
            response = await blob.DownloadStreamingAsync(cancellationToken: token);
        }
        catch (RequestFailedException error) when (error.Status == StatusCodes.Status404NotFound &&
            error.ErrorCode == BlobErrorCode.BlobNotFound.ToString())
        {
            return (null, 0);
        }
        await using var content = response.Value.Content;
        await using (var file = File.Create(snapshot))
            await content.CopyToAsync(file, token);
        long bytes;
        using (var zip = ZipFile.OpenRead(snapshot))
        {
            zip.ExtractToDirectory(catalog);
            bytes = zip.Entries.Sum(entry => entry.Length);
        }
        File.Delete(snapshot);
        return (response.Value.Details.ETag, bytes);
    }
}
