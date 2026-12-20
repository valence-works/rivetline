using System.Text.Json;
using Npgsql;

namespace ValenceWorks.Rivetline.Studio.Cloud;

internal sealed partial class CloudBuildJobs
{
    internal async Task<StudioBuild> QueuePublishAsync(CloudConnections store, Guid id, PushRequest input,
        Guid account, CancellationToken token)
    {
        var workspace = store.WorkspaceId;
        var build = await GetAsync(new(workspace, id), token);
        if (build is not { Status: BuildStatus.Verified, Receipt.Targets.Count: 1, Archived: false })
            throw new ArgumentException("Choose a verified Preview image outside Trash.");
        var push = Workspace.ValidatePush(store.Registry(input.RegistryId), input,
            build.Receipt.Targets.Select(t => t.Name), PushStatus.Queued);
        // All manual requests for this workspace serialize on the connection lock.
        await using var command = data.CreateCommand("""
            UPDATE rivetline.builds SET publish_owner = $3, publish_since = now(),
                document = jsonb_set(document, '{push}', $4::jsonb)
            WHERE workspace_id = $1 AND id = $2 AND state = 'Verified' AND NOT document @> '{"archived":true}'
                AND EXISTS (SELECT 1 FROM rivetline.memberships WHERE workspace_id = $1 AND account_id = $3 AND role = 'Owner')
                AND NOT EXISTS (SELECT 1 FROM rivetline.builds WHERE workspace_id = $1 AND publish_owner IS NOT NULL)
            """);
        command.Parameters.AddWithValue(workspace);
        command.Parameters.AddWithValue(id);
        command.Parameters.AddWithValue(account);
        command.Parameters.AddWithValue(JsonSerializer.Serialize(push, Json));
        if (await command.ExecuteNonQueryAsync(token) != 1)
            throw new ArgumentException("Check workspace ownership, build availability and pending pushes.");
        return build with { Push = push };
    }
}

// The persisted build document is also the queue. Only a queued operation may be claimed.
// Never retry a potentially completed remote write after an unclean shutdown.
internal sealed class CloudPublisher(NpgsqlDataSource data, CloudBuildJobs jobs, CloudAccounts accounts,
    IServiceProvider services, ILogger<CloudPublisher> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(4));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try { await RunNextAsync(stoppingToken); }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning("Registry dispatch unavailable ({Type}).", error.GetType().Name);
            }
        }
    }

    internal static async Task<ImagePush> ConfirmAsync(ImagePush push, TargetBuildReceipt target, string path,
        Func<Task<string>> transfer, CancellationToken token)
    {
        var image = push.Images.Single();
        if (image.Target != target.Name || await DistributionFiles.HashAsync(path, token) != target.ArchiveSha256)
            throw new InvalidDataException();
        var digest = await transfer();
        if (digest != target.ImageManifestDigest) throw new InvalidDataException();
        return push with { Status = PushStatus.Pushed, Images = [image with { Digest = digest }] };
    }

    internal async Task RunNextAsync(CancellationToken token)
    {
        await using var claim = data.CreateCommand("""
            WITH candidate AS (
                SELECT workspace_id, id, publish_since < now() - interval '25 minutes' AS expired
                FROM rivetline.builds
                WHERE publish_owner IS NOT NULL AND (document #>> '{push,status}' = 'Queued'
                    OR publish_since < now() - interval '25 minutes')
                ORDER BY publish_since LIMIT 1 FOR UPDATE SKIP LOCKED
            )
            UPDATE rivetline.builds b SET
                document = jsonb_set(document, '{push,status}', '"Running"'),
                publish_since = now()
            FROM candidate c WHERE b.workspace_id = c.workspace_id AND b.id = c.id
            RETURNING b.workspace_id, b.id, b.publish_owner, b.document, b.publish_since, c.expired
            """);
        CloudBuildMessage message;
        Guid owner;
        StudioBuild build;
        DateTime started;
        bool expired;
        await using (var reader = await claim.ExecuteReaderAsync(token))
        {
            if (!await reader.ReadAsync(token)) return;
            message = new(reader.GetGuid(0), reader.GetGuid(1));
            owner = reader.GetGuid(2);
            build = JsonSerializer.Deserialize<StudioBuild>(reader.GetString(3), CloudBuildJobs.Json)!;
            started = reader.GetDateTime(4);
            expired = reader.GetBoolean(5);
        }
        var push = build.Push!;
        var path = Path.Combine(Path.GetTempPath(), $"publish-{Guid.NewGuid():N}.oci.tar");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(20));
        var ct = timeout.Token;
        try
        {
            if (!CloudConnections.Enabled(services.GetRequiredService<IConfiguration>(), message.Workspace))
                throw new InvalidDataException();
            if (expired) throw new OperationCanceledException("Expired publication");
            if (build is not { Status: BuildStatus.Verified, Receipt.Targets.Count: 1, Archived: false } ||
                (await accounts.FindAsync(owner, message.Workspace, ct))?.Role != CloudAccounts.Owner)
                throw new InvalidDataException();
            var store = new CloudConnections(message.Workspace, data, services);
            var entry = store.Registry(push.Registry.Id);
            if (entry != push.Registry) throw new InvalidDataException();
            var target = build.Receipt.Targets.Single();
            var image = push.Images.Single();
            await jobs.Blob(message.Workspace, message.Build, "oci").DownloadToAsync(path, ct);
            push = await ConfirmAsync(push, target, path, async () =>
            {
                var config = RegistryClient.Config(entry, store.Secrets("registry").Read(entry.Id));
                await RegistryClient.Run(config, ct, "image", "import", image.Reference, path);
                return await RegistryClient.Run(config, ct, "manifest", "head", image.Reference, "--require-digest");
            }, ct);
        }
        catch (Exception error)
        {
            logger.LogWarning("Could not confirm publication for {Build} ({Type}).", message.Build, error.GetType().Name);
            push = push with { Status = error is OperationCanceledException ? PushStatus.Interrupted : PushStatus.Failed,
                Message = "Publication could not be verified. Check the remote tag and connection before retrying." };
        }
        finally { DistributionFiles.TryCleanup(() => File.Delete(path)); }
        await using var finish = data.CreateCommand("""
            UPDATE rivetline.builds SET publish_owner = NULL, publish_since = NULL,
                document = jsonb_set(document, '{push}', $3::jsonb)
            WHERE workspace_id = $1 AND id = $2 AND publish_since = $4
            """);
        finish.Parameters.AddWithValue(message.Workspace);
        finish.Parameters.AddWithValue(message.Build);
        finish.Parameters.AddWithValue(JsonSerializer.Serialize(push, CloudBuildJobs.Json));
        finish.Parameters.AddWithValue(started);
        await finish.ExecuteNonQueryAsync(CancellationToken.None);
    }
}
