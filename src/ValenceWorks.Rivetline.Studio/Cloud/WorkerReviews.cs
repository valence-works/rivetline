using Npgsql;

namespace ValenceWorks.Rivetline.Studio.Cloud;

internal sealed record WorkerReview(string State, DateTimeOffset? ExpiresAt = null);

internal sealed partial class CloudBuildJobs
{
    // Batch owns the five-minute deadline even if Studio is offline. Leave a minute
    // for the dispatcher to extend the job before its first (and only) task.
    private const string Available = """
        workspace_id = $1 AND edition_id = $2 AND image = $3 AND claimed_by IS NULL AND NOT cancelled
        AND created_at > clock_timestamp() - interval '4 minutes'
        """;

    private string WorkerKey => $"{configuration["Cloud:WorkerGalleryImage"]}|{configuration["Cloud:WorkerImageBlob"]}";

    internal async Task<WorkerReview> PrepareWorkerAsync(Guid workspaceId, Workspace workspace, Guid editionId,
        AzureBatchBuildRunner runner, CancellationToken token)
    {
        workspace.HostedBuildEdition(editionId);
        await using var connection = await data.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await RequireCapacityAsync(transaction, workspaceId, token);
        // Preview has one pool. Never speculate ahead of queued work or extend
        // a reservation by opening the same page in multiple tabs.
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT pg_try_advisory_xact_lock(1280197411)";
        if (await command.ExecuteScalarAsync(token) is not true) return new("OnDemand");
        command.CommandText = "DELETE FROM rivetline.worker_reviews WHERE created_at < now() - interval '1 day'";
        await command.ExecuteNonQueryAsync(token);
        command.CommandText = $"""
            SELECT created_at FROM rivetline.worker_reviews WHERE {Available}
            """;
        Bind(command, workspaceId, editionId);
        if (await command.ExecuteScalarAsync(token) is DateTime existing)
            return new("Preparing", existing.AddMinutes(4));

        var id = Guid.NewGuid();
        command.CommandText = """
            INSERT INTO rivetline.worker_reviews (workspace_id, edition_id, image, id)
            SELECT $1, $2, $3, $4 WHERE
                NOT EXISTS (SELECT FROM rivetline.builds WHERE state IN ('Queued', 'Running'))
                AND NOT EXISTS (SELECT FROM rivetline.worker_reviews WHERE
                    (claimed_by IS NULL AND NOT cancelled AND created_at > now() - interval '5 minutes')
                    OR (workspace_id = $1 AND created_at > now() - interval '10 minutes'))
            RETURNING created_at
            """;
        command.Parameters.AddWithValue(id);
        if (await command.ExecuteScalarAsync(token) is not DateTime issued) return new("OnDemand");
        // Persist the rate limit before contacting Azure. A lost response must
        // never allow repeated speculative allocations.
        await transaction.CommitAsync(token);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            if (await runner.HasPoolAsync(timeout.Token))
                throw new HttpRequestException("Batch is still releasing the previous worker.");
            await runner.PrepareAsync(id, timeout.Token);
            return new("Preparing", issued.AddMinutes(4));
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or Azure.Identity.AuthenticationFailedException)
        {
            await using var cancel = data.CreateCommand("UPDATE rivetline.worker_reviews SET cancelled = true WHERE id = $1");
            cancel.Parameters.AddWithValue(id);
            await cancel.ExecuteNonQueryAsync(CancellationToken.None);
            return new("OnDemand");
        }
    }

    internal async Task<WorkerReview> ReviewStatusAsync(Guid workspaceId, Guid editionId, AzureBatchBuildRunner runner,
        CancellationToken token)
    {
        await using var command = data.CreateCommand($"SELECT id, created_at FROM rivetline.worker_reviews WHERE {Available}");
        Bind(command, workspaceId, editionId);
        await using var reader = await command.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token)) return new("OnDemand");
        var id = reader.GetGuid(0);
        var expires = reader.GetDateTime(1).AddMinutes(4);
        await reader.CloseAsync();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            return new(await runner.IsReadyAsync(id, timeout.Token) ? "Ready" : "Preparing", expires);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            return new("Preparing", expires);
        }
    }

    private void Bind(NpgsqlCommand command, Guid workspaceId, Guid editionId)
    {
        command.Parameters.AddWithValue(workspaceId);
        command.Parameters.AddWithValue(editionId);
        command.Parameters.AddWithValue(WorkerKey);
    }

    private async Task ClaimReviewAsync(NpgsqlTransaction transaction, Guid workspace, Guid edition, Guid build, CancellationToken token)
    {
        if (!configuration.GetValue<bool>("Cloud:PredictiveWorkers")) return;
        await using var command = transaction.Connection!.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"UPDATE rivetline.worker_reviews SET claimed_by = $4 WHERE {Available}";
        Bind(command, workspace, edition);
        command.Parameters.AddWithValue(build);
        await command.ExecuteNonQueryAsync(token);
    }

    // A real build takes priority over an idle review on this single-pool account.
    // Atomic cancellation and claim use the same row, so a claimed job is never retired here.
    internal async Task RetireIdleReviewAsync(AzureBatchBuildRunner runner, CancellationToken token)
    {
        if (!configuration.GetValue<bool>("Cloud:PredictiveWorkers")) return;
        await using var retire = data.CreateCommand("""
            UPDATE rivetline.worker_reviews SET cancelled = true
            WHERE claimed_by IS NULL AND NOT cancelled AND created_at > now() - interval '5 minutes'
            RETURNING id
            """);
        if (await retire.ExecuteScalarAsync(token) is Guid id)
            await runner.ReleaseAsync(id);
    }

    internal async Task<Guid?> ReservationAsync(CloudBuildMessage job, CancellationToken token)
    {
        await using var command = data.CreateCommand("""
            SELECT id FROM rivetline.worker_reviews WHERE workspace_id = $1 AND claimed_by = $2 AND image = $3
            """);
        Bind(command, job.Workspace, job.Build);
        return (Guid?)await command.ExecuteScalarAsync(token);
    }
}
