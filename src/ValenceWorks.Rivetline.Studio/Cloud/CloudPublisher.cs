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
        if (build is not { Status: BuildStatus.Verified, Receipt.Targets.Count: > 0, Archived: false })
            throw new ArgumentException("Choose a verified Preview build outside Trash.");
        // A running publisher can finish between this read and the update. Never replace a push
        // we saw in flight, even if it releases the claim before we get to the database.
        if (build.Push?.Active == true)
            throw new ArgumentException("Wait for the current push to finish.");
        var push = Workspace.ValidatePush(store.Registry(input.RegistryId), input,
            build.Receipt.Targets.Select(t => t.Name), PushStatus.Queued);
        if (build.Push is { Status: PushStatus.Failed or PushStatus.Interrupted } previous)
            CloudPublication.ProtectConfirmedImages(push, previous);
        // During rollout the previous publisher claims only Queued work and cannot safely
        // handle a pair or a retry that must preserve an existing tag.
        if (push.Images.Length > 1 || push.Images.Any(i => i.PreviousDigest is not null))
            push = push with { Status = PushStatus.Waiting };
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

    internal async Task RunNextAsync(CancellationToken token)
    {
        await using var claim = data.CreateCommand("""
            WITH candidate AS (
                SELECT workspace_id, id, publish_since < now() - interval '25 minutes' AS expired
                FROM rivetline.builds
                WHERE publish_owner IS NOT NULL AND (document #>> '{push,status}' IN ('Queued', 'Waiting')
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
        var publication = new CloudPublication(push);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(20));
        var ct = timeout.Token;
        try
        {
            if (!CloudConnections.Enabled(services.GetRequiredService<IConfiguration>(), message.Workspace))
                throw new InvalidDataException();
            if (expired) throw new OperationCanceledException("Expired publication");
            if (build is not { Status: BuildStatus.Verified, Receipt.Targets.Count: > 0, Archived: false } ||
                (await accounts.FindAsync(owner, message.Workspace, ct))?.Role != CloudAccounts.Owner)
                throw new InvalidDataException();
            var store = new CloudConnections(message.Workspace, data, services);
            var entry = store.Registry(push.Registry.Id);
            if (entry != push.Registry) throw new InvalidDataException();
            var config = RegistryClient.Config(entry, store.Secrets("registry").Read(entry.Id));
            await publication.PublishAsync(build.Receipt.Targets,
                (key, path) => jobs.Blob(message.Workspace, message.Build, key).DownloadToAsync(path, ct),
                (reference, path) => RegistryClient.Run(config, ct, "image", "import", reference, path),
                reference => RegistryClient.Run(config, ct, "manifest", "head", reference, "--require-digest"),
                progress => SaveAsync(progress, finished: false, ct), ct);
            push = push with { Status = PushStatus.Pushed };
        }
        catch (Exception error)
        {
            logger.LogWarning("Could not confirm publication for {Build} ({Type}).", message.Build, error.GetType().Name);
            push = push with { Status = error is OperationCanceledException ? PushStatus.Interrupted : PushStatus.Failed,
                Message = expired ? "Publication was interrupted. Check remote tags before retrying." : publication.Failure };
        }
        await SaveAsync(push, finished: true, CancellationToken.None);

        // Only the current claim can checkpoint a digest or release the workspace for another push.
        async Task SaveAsync(ImagePush progress, bool finished, CancellationToken cancellation)
        {
            await using var save = data.CreateCommand("""
                UPDATE rivetline.builds SET
                    publish_owner = CASE WHEN $6 THEN NULL ELSE publish_owner END,
                    publish_since = CASE WHEN $6 THEN NULL ELSE publish_since END,
                    document = jsonb_set(document, '{push}', $3::jsonb)
                WHERE workspace_id = $1 AND id = $2 AND publish_since = $4 AND publish_owner = $5
                """);
            save.Parameters.AddWithValue(message.Workspace);
            save.Parameters.AddWithValue(message.Build);
            save.Parameters.AddWithValue(JsonSerializer.Serialize(progress, CloudBuildJobs.Json));
            save.Parameters.AddWithValue(started);
            save.Parameters.AddWithValue(owner);
            save.Parameters.AddWithValue(finished);
            if (await save.ExecuteNonQueryAsync(cancellation) != 1 && !finished)
                throw new InvalidOperationException("The publication claim expired.");
        }
    }
}
