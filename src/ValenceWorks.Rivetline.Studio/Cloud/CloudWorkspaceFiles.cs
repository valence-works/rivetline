using System.IO.Compression;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using ValenceWorks.Rivetline.Studio.Entitlements;

namespace ValenceWorks.Rivetline.Studio.Cloud;

// These POSTs stage inputs or change database records. Keep their temporary
// directory isolated and never upload it after committing the operation.
internal sealed record TransientCatalog;

internal sealed class CloudWorkspaceFiles(BlobServiceClient blobs, IConfiguration configuration, IStudioEntitlements entitlements) : IDisposable
{
    private readonly CatalogReadCache reads = new(TimeProvider.System);
    private readonly VerificationBudget verification = new();

    public void Dispose() => reads.Dispose();

    private BlobClient Catalog(Guid workspaceId) =>
        blobs.GetBlobContainerClient("workspaces").GetBlobClient($"catalog/{workspaceId:N}.zip");

    private string NewDirectory() => Path.Combine(Path.GetFullPath(CloudAuthentication.Required(configuration, "Cloud:WorkspaceRoot")),
        $"catalog-{Guid.NewGuid():N}");

    internal async Task<string> RewriteAsync(Guid workspaceId, bool compact, CancellationToken token)
    {
        var blob = Catalog(workspaceId);
        var original = (await blob.GetPropertiesAsync(cancellationToken: token)).Value;
        var directory = NewDirectory();
        var catalog = Directory.CreateDirectory(Path.Combine(directory, "catalog")).FullName;
        try
        {
            var (version, _, _) = await RestoreAsync(blob, Path.Combine(directory, "previous.zip"), catalog, CatalogScope.Complete, token);
            if (version != original.ETag) throw new IOException("Catalog changed before rewrite.");
            var report = await CatalogRewrite.VerifyAndReplaceAsync(blob, original, catalog, compact, entitlements, token);
            reads.Take(workspaceId)?.Delete();
            return report;
        }
        finally { DistributionFiles.TryCleanup(() => Directory.Delete(directory, recursive: true)); }
    }

    internal async Task RunAsync(Guid workspaceId, HttpContext context, Func<Task> endpoint)
    {
        var blob = Catalog(workspaceId);
        var token = context.RequestAborted;
        var policy = context.GetEndpoint()?.Metadata.GetMetadata<CatalogRead>();
        var read = policy is not null &&
            string.Equals(context.Request.Method, policy.Method, StringComparison.OrdinalIgnoreCase);
        var timings = context.Features.Get<ReviewTimings>();
        var scope = read ? policy!.Scope : CatalogScope.Complete;
        var cached = read ? reads.Take(workspaceId) : null;
        var directory = cached?.Directory ?? NewDirectory();
        var retained = false;
        try
        {
            if (cached is not null && (cached.Scope < scope || !await IsCurrentAsync(blob, cached, token)))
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
                var (version, bytes, restored) = await RestoreAsync(blob, Path.Combine(directory, "previous.zip"), catalog, scope, token);
                expected = version;
                if (read && version.HasValue)
                    cached = new CatalogSnapshot(directory, version.Value, bytes, restored)
                    {
                        Verified = restored == CatalogScope.Metadata ? new VerifiedPackages(verification) : null
                    };
            }
            timings?.SnapshotReady();
            context.Items[CloudWorkspaceAccess.CatalogKey] = catalog;
            // The workspace lock gives this request exclusive use of the snapshot.
            // A selectively populated directory remains metadata-only for other routes.
            CatalogPackages? packages = null;
            if (read && policy!.PlanPackages && cached is { Scope: CatalogScope.Metadata, Verified: { } verified })
            {
                packages = new CatalogPackages(blob, cached.Version, catalog, cached.Plans, verified, timings);
                context.Items[typeof(CatalogPackages)] = packages;
            }
            if (!read && HttpMethods.IsPost(context.Request.Method) && context.GetEndpoint()?.Metadata.GetMetadata<TransientCatalog>() is null)
            {
                context.Response.OnStarting(async () =>
                {
                    if (context.Response.StatusCode is < 200 or >= 300)
                        return;
                    var updated = Path.Combine(directory, "updated.zip");
                    var shared = await CatalogContent.WriteAsync(catalog, updated, token);
                    entitlements.RequireCatalogCapacity(new FileInfo(updated).Length + shared);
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
                reads.Return(workspaceId, cached with { Bytes = cached.Bytes + (packages?.AddedBytes ?? 0) });
                retained = true;
            }
        }
        finally
        {
            if (!retained)
            {
                if (cached is not null) cached.Delete();
                else DistributionFiles.TryCleanup(() => Directory.Delete(directory, recursive: true));
            }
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

    private static async Task<(ETag? Version, long Bytes, CatalogScope Scope)> RestoreAsync(
        BlobClient blob, string snapshot, string catalog, CatalogScope scope, CancellationToken token)
    {
        if (scope != CatalogScope.Complete)
        {
            BlobProperties info;
            try
            {
                info = (await blob.GetPropertiesAsync(cancellationToken: token)).Value;
            }
            catch (RequestFailedException error) when (error.ErrorCode == BlobErrorCode.BlobNotFound.ToString() && error.Status == 404)
            {
                return (null, 0, CatalogScope.Complete);
            }
            // Small workspaces cost less to read once and can serve every subsequent read.
            if (info.ContentLength > 4 * 1024 * 1024)
            {
                var size = await CatalogArchive.ExtractAsync(blob, info.ETag, catalog, scope, token);
                return (info.ETag, size, scope);
            }
        }

        Response<BlobDownloadStreamingResult> response;
        try
        {
            response = await blob.DownloadStreamingAsync(cancellationToken: token);
        }
        catch (RequestFailedException error) when (error.Status == StatusCodes.Status404NotFound &&
            error.ErrorCode == BlobErrorCode.BlobNotFound.ToString())
        {
            return (null, 0, CatalogScope.Complete);
        }
        await using var content = response.Value.Content;
        await using (var file = File.Create(snapshot))
            await content.CopyToAsync(file, token);
        long bytes;
        using (var zip = ZipFile.OpenRead(snapshot))
        {
            bytes = await CatalogArchive.RestoreAsync(zip, catalog, token);
        }
        File.Delete(snapshot);
        return (response.Value.Details.ETag, bytes, CatalogScope.Complete);
    }
}
