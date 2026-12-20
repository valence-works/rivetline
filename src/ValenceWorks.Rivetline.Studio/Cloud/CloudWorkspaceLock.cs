using Npgsql;

namespace ValenceWorks.Rivetline.Studio.Cloud;

internal sealed class CloudWorkspaceLock(NpgsqlDataSource data)
{
    internal async Task RunAsync(Guid workspace, Func<Task> action, CancellationToken token, bool connections = false)
    {
        await using var connection = await data.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT pg_advisory_xact_lock(hashtextextended($1, $2))";
        command.Parameters.AddWithValue(workspace.ToString("N"));
        command.Parameters.AddWithValue(connections ? 773056L : 773054L);
        await command.ExecuteNonQueryAsync(token);
        await action();
        await transaction.CommitAsync(token);
    }
}
