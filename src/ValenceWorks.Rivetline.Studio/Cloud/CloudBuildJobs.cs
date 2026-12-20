using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Sas;
using Npgsql;
using ValenceWorks.Rivetline.Studio.Entitlements;

namespace ValenceWorks.Rivetline.Studio.Cloud;

internal sealed record CloudBuildMessage(Guid Workspace, Guid Build);

internal sealed partial class CloudBuildJobs(NpgsqlDataSource data, BlobServiceClient blobs, IConfiguration configuration, IStudioEntitlements entitlements)
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    internal async Task<StudioBuild> StageAsync(Guid workspaceId, Workspace workspace, Guid editionId, CancellationToken token)
    {
        var edition = workspace.HostedBuildEdition(editionId);
        var build = new StudioBuild(Guid.NewGuid(), edition, DateTimeOffset.UtcNow, BuildStatus.Queued);
        await using var connection = await data.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await RequireCapacityAsync(transaction, workspaceId, token);
        var recipe = await workspace.PrepareAsync(build, new Progress<DistributionBuildProgress>(), token);
        var input = Blob(workspaceId, build.Id, "input.zip");
        var archive = Path.Combine(Path.GetTempPath(), $"rivetline-input-{build.Id:N}.zip");
        try
        {
            ZipFile.CreateFromDirectory(Path.GetDirectoryName(recipe)!, archive, CompressionLevel.NoCompression, includeBaseDirectory: false);
            await input.UploadAsync(archive, overwrite: false, token);
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO rivetline.builds (workspace_id, id, state, document)
                VALUES ($1, $2, 'Queued', $3::jsonb)
                """;
            command.Parameters.AddWithValue(workspaceId);
            command.Parameters.AddWithValue(build.Id);
            command.Parameters.AddWithValue(JsonSerializer.Serialize(build, Json));
            await command.ExecuteNonQueryAsync(token);
            await ClaimReviewAsync(transaction, workspaceId, editionId, build.Id, token);
            await transaction.CommitAsync(token);
            return build;
        }
        finally
        {
            DistributionFiles.TryCleanup(() => File.Delete(archive));
            DistributionFiles.TryCleanup(() => Directory.Delete(Path.GetDirectoryName(recipe)!, recursive: true));
        }
    }

    // The workspace lock spans this check, staging and the committed queue entry.
    private async Task RequireCapacityAsync(NpgsqlTransaction transaction, Guid workspaceId, CancellationToken token)
    {
        await using var command = transaction.Connection!.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT count(*) FILTER (WHERE state IN ('Queued', 'Running')),
                   count(*) FILTER (WHERE created_at >= now() - $2::interval)
            FROM rivetline.builds WHERE workspace_id = $1
            """;
        command.Parameters.AddWithValue(workspaceId);
        command.Parameters.AddWithValue(entitlements.BuildWindow);
        await using (var usage = await command.ExecuteReaderAsync(token))
        {
            await usage.ReadAsync(token);
            entitlements.RequireBuildCapacity(usage.GetInt64(0), usage.GetInt64(1));
        }
    }

    internal async Task<IReadOnlyList<StudioBuild>> ListAsync(Guid workspace, Guid? edition, CancellationToken token)
    {
        await using var command = data.CreateCommand("""
            WITH matching AS (
                SELECT document, created_at, document @> '{"archived":true}' AS archived
                FROM rivetline.builds WHERE workspace_id = $1
                    AND ($2 IS NULL OR document->'edition'->>'id' = $2::text)
            )
            SELECT document - 'output' FROM (
                (SELECT * FROM matching WHERE NOT archived ORDER BY created_at DESC LIMIT 100)
                UNION ALL
                SELECT * FROM matching WHERE archived
            ) visible ORDER BY created_at DESC
            """);
        command.Parameters.AddWithValue(workspace);
        command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Text, Value = (object?)edition?.ToString("D") ?? DBNull.Value });
        await using var reader = await command.ExecuteReaderAsync(token);
        var results = new List<StudioBuild>();
        while (await reader.ReadAsync(token))
            results.Add(JsonSerializer.Deserialize<StudioBuild>(reader.GetString(0), Json)!);
        return results;
    }

    internal async Task<StudioBuild?> GetAsync(CloudBuildMessage message, CancellationToken token)
    {
        await using var command = data.CreateCommand("SELECT document FROM rivetline.builds WHERE workspace_id = $1 AND id = $2");
        command.Parameters.AddWithValue(message.Workspace);
        command.Parameters.AddWithValue(message.Build);
        var value = (string?)await command.ExecuteScalarAsync(token);
        return value is null ? null : JsonSerializer.Deserialize<StudioBuild>(value, Json);
    }

    internal async Task<StudioBuild?> ArchiveAsync(CloudBuildMessage message, bool archived, CancellationToken token)
    {
        await using var command = data.CreateCommand("""
            UPDATE rivetline.builds SET document = jsonb_set(document, '{archived}', to_jsonb($3::boolean))
                WHERE workspace_id = $1 AND id = $2 AND publish_owner IS NULL RETURNING document
            """);
        command.Parameters.AddWithValue(message.Workspace);
        command.Parameters.AddWithValue(message.Build);
        command.Parameters.AddWithValue(archived);
        var value = (string?)await command.ExecuteScalarAsync(token);
        return value is null ? null : JsonSerializer.Deserialize<StudioBuild>(value, Json);
    }

    internal async Task<TrashBatchResult> MoveToTrashAsync(Guid workspace, TrashBatchInput input, CancellationToken token)
    {
        var ids = Workspace.TrashIds(input);
        var moved = await SetArchivedAsync(workspace, ids, true, token);
        return new TrashBatchResult(ids.Where(moved.Contains).ToArray(), ids.Except(moved).ToArray());
    }

    internal async Task<HashSet<Guid>> SetArchivedAsync(Guid workspace, Guid[] ids, bool archived, CancellationToken token)
    {
        await using var command = data.CreateCommand("""
            UPDATE rivetline.builds SET document = jsonb_set(document, '{archived}', to_jsonb($3::boolean))
                WHERE workspace_id = $1 AND id = ANY($2) AND publish_owner IS NULL RETURNING id
            """);
        command.Parameters.AddWithValue(workspace);
        command.Parameters.AddWithValue(ids);
        command.Parameters.AddWithValue(archived);
        await using var reader = await command.ExecuteReaderAsync(token);
        var updated = new HashSet<Guid>();
        while (await reader.ReadAsync(token))
            updated.Add(reader.GetGuid(0));
        return updated;
    }

    internal async Task<IReadOnlyList<CloudBuildMessage>> DueAsync(CancellationToken token)
    {
        await using var command = data.CreateCommand("""
            SELECT workspace_id, id FROM rivetline.builds
                WHERE state IN ('Queued', 'Running') AND send_after <= now()
                ORDER BY created_at LIMIT 10
            """);
        await using var reader = await command.ExecuteReaderAsync(token);
        var results = new List<CloudBuildMessage>();
        while (await reader.ReadAsync(token))
            results.Add(new CloudBuildMessage(reader.GetGuid(0), reader.GetGuid(1)));
        return results;
    }

    internal async Task NudgeLaterAsync(CloudBuildMessage message, CancellationToken token)
    {
        await using var command = data.CreateCommand("""
            UPDATE rivetline.builds SET send_after = now() + INTERVAL '2 minutes'
                WHERE workspace_id = $1 AND id = $2
            """);
        command.Parameters.AddWithValue(message.Workspace);
        command.Parameters.AddWithValue(message.Build);
        await command.ExecuteNonQueryAsync(token);
    }

    internal async Task SaveAsync(CloudBuildMessage message, StudioBuild build, CancellationToken token)
    {
        await using var command = data.CreateCommand("""
            UPDATE rivetline.builds SET state = $3,
                document = jsonb_set($4::jsonb, '{archived}', COALESCE(document->'archived', 'false'::jsonb))
                WHERE workspace_id = $1 AND id = $2
            """);
        command.Parameters.AddWithValue(message.Workspace);
        command.Parameters.AddWithValue(message.Build);
        command.Parameters.AddWithValue(build.Status.ToString());
        command.Parameters.AddWithValue(JsonSerializer.Serialize(build, Json));
        await command.ExecuteNonQueryAsync(token);
    }

    internal async Task<(Uri Image, Uri Input, Uri Output)> TaskLocationsAsync(CloudBuildMessage job, CancellationToken token)
    {
        var image = blobs.GetBlobContainerClient("artifacts").GetBlobClient(CloudAuthentication.Required(configuration, "Cloud:WorkerImageBlob"));
        var input = Blob(job.Workspace, job.Build, "input.zip");
        var output = Blob(job.Workspace, job.Build, "output.zip");
        var ends = DateTimeOffset.UtcNow.AddMinutes(40);
        var key = (await blobs.GetUserDelegationKeyAsync(DateTimeOffset.UtcNow.AddMinutes(-5), ends, token)).Value;
        return (Signed(image, BlobSasPermissions.Read), Signed(input, BlobSasPermissions.Read), Signed(output, BlobSasPermissions.Create | BlobSasPermissions.Write));

        Uri Signed(BlobClient blob, BlobSasPermissions permissions)
        {
            var signer = new BlobSasBuilder(permissions, ends)
            {
                BlobContainerName = blob.BlobContainerName,
                BlobName = blob.Name,
                Protocol = SasProtocol.Https,
                Resource = "b"
            };
            return new BlobUriBuilder(blob.Uri) { Sas = signer.ToSasQueryParameters(key, blobs.AccountName) }.ToUri();
        }
    }

    internal BlobClient Blob(Guid workspace, Guid build, string name) =>
        blobs.GetBlobContainerClient("artifacts").GetBlobClient($"builds/{workspace:N}/{build:N}/{name}");

    internal async Task<DistributionBuildReceipt> PublishOutputAsync(CloudBuildMessage message, CancellationToken token)
    {
        var archive = Path.Combine(Path.GetTempPath(), $"rivetline-output-{message.Build:N}.zip");
        try
        {
            await Blob(message.Workspace, message.Build, "output.zip").DownloadToAsync(archive, token);
            using var zip = ZipFile.OpenRead(archive);
            var receiptEntry = zip.GetEntry("build-receipt.json") ?? throw new InvalidDataException("A verified receipt is missing.");
            await using var stream = receiptEntry.Open();
            var receipt = await JsonSerializer.DeserializeAsync<DistributionBuildReceipt>(stream, Json, token)
                ?? throw new InvalidDataException("The build receipt could not be read.");
            var image = Path.GetFileName(receipt.Targets.Single().Archive);
            foreach (var (source, destination) in new[]
            {
                ("build-receipt.json", "receipt"), ("distribution.lock.json", "lock"), (image, "oci"), ("replay.zip", "bundle")
            })
            {
                var file = zip.GetEntry(source) ?? throw new InvalidDataException("A build artifact is missing.");
                // Block blob uploads need a seekable input for retries of large archives.
                var path = Path.Combine(Path.GetTempPath(), $"rivetline-artifact-{Guid.NewGuid():N}");
                try
                {
                    using (var output = File.Create(path))
                    await using (var contents = file.Open())
                        await contents.CopyToAsync(output, token);
                    await Blob(message.Workspace, message.Build, destination).UploadAsync(path, overwrite: true, token);
                }
                finally
                {
                    DistributionFiles.TryCleanup(() => File.Delete(path));
                }
            }
            return receipt;
        }
        finally
        {
            DistributionFiles.TryCleanup(() => File.Delete(archive));
        }
    }

    internal async Task<IResult> DownloadAsync(CloudBuildMessage message, string kind, CancellationToken token)
    {
        var build = await GetAsync(message, token);
        if (build is not { Status: BuildStatus.Verified, Receipt: not null, Archived: false })
            return Results.NotFound();
        var file = kind switch
        {
            "receipt" => ("build-receipt.json", "application/json"),
            "lock" => ("distribution.lock.json", "application/json"),
            "oci" => (Path.GetFileName(build.Receipt.Targets.Single().Archive), "application/x-tar"),
            "bundle" => ("replay.zip", "application/zip"),
            _ => default
        };
        if (file.Item1 is null)
            return Results.NotFound();
        BlobDownloadStreamingResult output = (await Blob(message.Workspace, message.Build, kind).DownloadStreamingAsync(cancellationToken: token)).Value;
        return Results.File(output.Content, file.Item2, file.Item1);
    }
}
