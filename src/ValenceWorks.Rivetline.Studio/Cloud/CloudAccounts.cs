using System.Security.Cryptography;
using System.Text;
using Npgsql;
using ValenceWorks.Rivetline.Studio.Entitlements;

namespace ValenceWorks.Rivetline.Studio.Cloud;

internal sealed record CloudIdentity(string Issuer, string Subject);
internal sealed record CloudWorkspace(Guid Id, string Name, string Role);
internal sealed record CloudWorkspaceInput(string Name);

internal sealed class CloudAccounts(NpgsqlDataSource data, IStudioEntitlements entitlements) : IHostedService
{
    internal const string Owner = "Owner";

    public async Task StartAsync(CancellationToken token)
    {
        await using var connection = await data.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT pg_advisory_xact_lock(1280197410);
            CREATE SCHEMA IF NOT EXISTS rivetline;
            CREATE TABLE IF NOT EXISTS rivetline.accounts (
                id uuid PRIMARY KEY,
                issuer text NOT NULL,
                subject text NOT NULL,
                UNIQUE (issuer, subject)
            );
            CREATE TABLE IF NOT EXISTS rivetline.workspaces (
                id uuid PRIMARY KEY,
                name text NOT NULL CHECK (char_length(name) BETWEEN 1 AND 60),
                created_at timestamptz NOT NULL DEFAULT now()
            );
            CREATE TABLE IF NOT EXISTS rivetline.memberships (
                account_id uuid NOT NULL REFERENCES rivetline.accounts(id),
                workspace_id uuid NOT NULL REFERENCES rivetline.workspaces(id),
                role text NOT NULL CHECK (role IN ('Owner', 'Member')),
                PRIMARY KEY (account_id, workspace_id)
            );
            CREATE TABLE IF NOT EXISTS rivetline.workspace_invitations (
                digest bytea PRIMARY KEY,
                workspace_id uuid NOT NULL REFERENCES rivetline.workspaces(id),
                expires_at timestamptz NOT NULL
            );
            CREATE TABLE IF NOT EXISTS rivetline.connections (
                workspace_id uuid NOT NULL REFERENCES rivetline.workspaces(id),
                kind text NOT NULL CHECK (kind IN ('git', 'registry')),
                id uuid NOT NULL,
                metadata jsonb NOT NULL,
                PRIMARY KEY (workspace_id, kind, id)
            );
            CREATE TABLE IF NOT EXISTS rivetline.builds (
                workspace_id uuid NOT NULL REFERENCES rivetline.workspaces(id),
                id uuid NOT NULL,
                state text NOT NULL,
                document jsonb NOT NULL,
                created_at timestamptz NOT NULL DEFAULT now(),
                send_after timestamptz NOT NULL DEFAULT now(),
                PRIMARY KEY (workspace_id, id)
            );
            ALTER TABLE rivetline.builds ADD COLUMN IF NOT EXISTS publish_owner uuid;
            ALTER TABLE rivetline.builds ADD COLUMN IF NOT EXISTS publish_since timestamptz;
            CREATE INDEX IF NOT EXISTS builds_publishing ON rivetline.builds (publish_since) WHERE publish_owner IS NOT NULL;
            CREATE TABLE IF NOT EXISTS rivetline.worker_reviews (
                id uuid PRIMARY KEY,
                workspace_id uuid NOT NULL REFERENCES rivetline.workspaces(id),
                edition_id uuid NOT NULL,
                image text NOT NULL,
                created_at timestamptz NOT NULL DEFAULT now(),
                claimed_by uuid,
                cancelled boolean NOT NULL DEFAULT false,
                UNIQUE (workspace_id, claimed_by)
            );
            CREATE INDEX IF NOT EXISTS worker_reviews_created ON rivetline.worker_reviews (created_at);
            CREATE INDEX IF NOT EXISTS builds_pending ON rivetline.builds (send_after)
                WHERE state IN ('Queued', 'Running');
            """;
        await command.ExecuteNonQueryAsync(token);
        await transaction.CommitAsync(token);
    }

    public Task StopAsync(CancellationToken token) => Task.CompletedTask;

    internal async Task<Guid> AccountAsync(CloudIdentity identity, CancellationToken token)
    {
        await using var command = data.CreateCommand("""
            INSERT INTO rivetline.accounts (id, issuer, subject) VALUES ($1, $2, $3)
            ON CONFLICT (issuer, subject) DO UPDATE SET subject = EXCLUDED.subject
            RETURNING id
            """);
        command.Parameters.AddWithValue(Guid.NewGuid());
        command.Parameters.AddWithValue(identity.Issuer);
        command.Parameters.AddWithValue(identity.Subject);
        return (Guid)(await command.ExecuteScalarAsync(token))!;
    }

    internal async Task<IReadOnlyList<CloudWorkspace>> ListAsync(Guid account, CancellationToken token)
    {
        await using var command = data.CreateCommand("""
            SELECT w.id, w.name, m.role FROM rivetline.memberships m
            JOIN rivetline.workspaces w ON w.id = m.workspace_id
            WHERE m.account_id = $1 ORDER BY w.created_at, w.id
            """);
        command.Parameters.AddWithValue(account);
        await using var reader = await command.ExecuteReaderAsync(token);
        var workspaces = new List<CloudWorkspace>();
        while (await reader.ReadAsync(token))
            workspaces.Add(ReadWorkspace(reader));
        return workspaces;
    }

    internal async Task<CloudWorkspace?> FindAsync(Guid account, Guid workspace, CancellationToken token)
    {
        await using var command = data.CreateCommand("""
            SELECT w.id, w.name, m.role FROM rivetline.memberships m
            JOIN rivetline.workspaces w ON w.id = m.workspace_id
            WHERE m.account_id = $1 AND w.id = $2
            """);
        command.Parameters.AddWithValue(account);
        command.Parameters.AddWithValue(workspace);
        await using var reader = await command.ExecuteReaderAsync(token);
        return await reader.ReadAsync(token) ? ReadWorkspace(reader) : null;
    }

    internal async Task<CloudWorkspace> CreateAsync(Guid account, CloudWorkspaceInput input, CancellationToken token)
    {
        var name = input.Name?.Trim();
        if (name is not { Length: > 0 and <= 60 } || name.Any(char.IsControl))
            throw new ArgumentException("Enter a workspace name between 1 and 60 characters.");

        await using var connection = await data.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT id FROM rivetline.accounts WHERE id = $1 FOR UPDATE";
        command.Parameters.AddWithValue(account);
        await command.ExecuteScalarAsync(token);

        command.CommandText = "SELECT count(*) FROM rivetline.memberships WHERE account_id = $1 AND role = 'Owner'";
        entitlements.RequireWorkspaceCapacity((long)(await command.ExecuteScalarAsync(token))!);

        var id = Guid.NewGuid();
        command.CommandText = """
            WITH workspace AS (
                INSERT INTO rivetline.workspaces (id, name) VALUES ($2, $3) RETURNING id
            )
            INSERT INTO rivetline.memberships (account_id, workspace_id, role)
            SELECT $1, id, 'Owner' FROM workspace
            """;
        command.Parameters.AddWithValue(id);
        command.Parameters.AddWithValue(name);
        await command.ExecuteNonQueryAsync(token);
        await transaction.CommitAsync(token);
        return new CloudWorkspace(id, name, Owner);
    }

    internal async Task<string?> InviteAsync(Guid owner, Guid workspace, CancellationToken token)
    {
        var invite = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        await using var command = data.CreateCommand("""
            INSERT INTO rivetline.workspace_invitations (digest, workspace_id, expires_at)
            SELECT $3, workspace_id, now() + INTERVAL '1 day' FROM rivetline.memberships
            WHERE account_id = $1 AND workspace_id = $2 AND role = 'Owner'
            """);
        command.Parameters.AddWithValue(owner);
        command.Parameters.AddWithValue(workspace);
        command.Parameters.AddWithValue(InviteDigest(invite));
        return await command.ExecuteNonQueryAsync(token) == 1 ? invite : null;
    }

    internal async Task<Guid?> JoinAsync(Guid account, string invite, CancellationToken token)
    {
        if (invite is not { Length: 64 } || !invite.All(Uri.IsHexDigit))
            return null;
        await using var command = data.CreateCommand("""
            WITH invitation AS (
                DELETE FROM rivetline.workspace_invitations
                WHERE digest = $2 AND expires_at > now() RETURNING workspace_id
            ), membership AS (
                INSERT INTO rivetline.memberships (account_id, workspace_id, role)
                SELECT $1, workspace_id, 'Member' FROM invitation
                ON CONFLICT (account_id, workspace_id) DO NOTHING
            )
            SELECT workspace_id FROM invitation
            """);
        command.Parameters.AddWithValue(account);
        command.Parameters.AddWithValue(InviteDigest(invite));
        return (Guid?)await command.ExecuteScalarAsync(token);
    }

    private static byte[] InviteDigest(string value) => SHA256.HashData(Encoding.ASCII.GetBytes(value));

    private static CloudWorkspace ReadWorkspace(NpgsqlDataReader reader) =>
        new(reader.GetGuid(0), reader.GetString(1), reader.GetString(2));
}
