using System.IO.Compression;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using ValenceWorks.Rivetline.Studio.Entitlements;

namespace ValenceWorks.Rivetline.Studio.Cloud;

internal sealed class CloudWorkspaceFiles(BlobServiceClient blobs, IConfiguration configuration, IStudioEntitlements entitlements)
{
    internal async Task RunAsync(Guid workspaceId, HttpContext context, Func<Task> endpoint)
    {
        var blob = blobs.GetBlobContainerClient("workspaces").GetBlobClient($"catalog/{workspaceId:N}.zip");
        var root = Path.GetFullPath(CloudAuthentication.Required(configuration, "Cloud:WorkspaceRoot"));
        Directory.CreateDirectory(root);
        var directory = Directory.CreateDirectory(Path.Combine(root, $"catalog-{Guid.NewGuid():N}")).FullName;
        try
        {
            var catalog = Path.Combine(directory, "catalog");
            Directory.CreateDirectory(catalog);
            var snapshot = Path.Combine(directory, "previous.zip");
            var token = context.RequestAborted;
            var expected = await RestoreAsync(blob, snapshot, catalog, token);
            context.Items[CloudWorkspaceAccess.CatalogKey] = catalog;
            if (HttpMethods.IsPost(context.Request.Method) && !context.Request.Path.Value!.EndsWith("/worker", StringComparison.OrdinalIgnoreCase))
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
                });
            }

            await endpoint();
            if (!context.Response.HasStarted)
                await context.Response.StartAsync(token);
        }
        finally
        {
            DistributionFiles.TryCleanup(() => Directory.Delete(directory, recursive: true));
        }
    }

    private static async Task<ETag?> RestoreAsync(BlobClient blob, string snapshot, string catalog, CancellationToken token)
    {
        Response<BlobDownloadStreamingResult> response;
        try
        {
            response = await blob.DownloadStreamingAsync(cancellationToken: token);
        }
        catch (RequestFailedException error) when (error.Status == StatusCodes.Status404NotFound &&
            error.ErrorCode == BlobErrorCode.BlobNotFound.ToString())
        {
            return null;
        }
        await using var content = response.Value.Content;
        await using (var file = File.Create(snapshot))
            await content.CopyToAsync(file, token);
        ZipFile.ExtractToDirectory(snapshot, catalog);
        return response.Value.Details.ETag;
    }
}
