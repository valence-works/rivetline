using System.Text.Json;
using System.Text.RegularExpressions;
using Azure.Security.KeyVault.Secrets;
using Microsoft.AspNetCore.DataProtection;
using Npgsql;

namespace ValenceWorks.Rivetline.Studio.Cloud;

// Constructed only after membership has been checked. The caller cannot supply a secret
// name, vault URI or destination to an operation on an existing connection.
internal sealed class CloudConnections(Guid workspace, NpgsqlDataSource data, IServiceProvider services)
{
    internal Guid WorkspaceId => workspace;

    internal static bool Enabled(IConfiguration config, Guid workspace)
    {
        var selection = config["Cloud:ConnectionWorkspaces"] ?? "";
        return selection == "*" || selection.Split(',', StringSplitOptions.TrimEntries)
            .Any(item => Guid.TryParseExact(item, "D", out var allowed) && allowed == workspace);
    }

    internal IFeedSecrets Secrets(string purpose)
    {
        if (purpose is not ("registry" or "git")) throw new ArgumentException("Unknown connection type.");
        if (services.GetService<SecretClient>() is { } vault)
            return new VaultFeedSecrets(workspace, vault, purpose);
        if (!services.GetRequiredService<IHostEnvironment>().IsDevelopment())
            throw new InvalidOperationException("Azure Key Vault is required.");
        var root = CloudAuthentication.Required(services.GetRequiredService<IConfiguration>(), "Cloud:WorkspaceRoot");
        return new FeedSecrets(Path.Combine(root, workspace.ToString("N"), "credentials", purpose),
            services.GetRequiredService<IDataProtectionProvider>(), $"Rivetline Cloud {workspace:N} {purpose} v1");
    }

    private static string Kind<T>() => typeof(T) == typeof(GitLink) ? "git" :
        typeof(T) == typeof(RegistryEntry) ? "registry" : throw new InvalidOperationException();

    internal T[] List<T>()
    {
        using var command = data.CreateCommand("""
            SELECT metadata FROM rivetline.connections WHERE workspace_id = $1 AND kind = $2 ORDER BY id
            """);
        command.Parameters.AddWithValue(workspace);
        command.Parameters.AddWithValue(Kind<T>());
        using var reader = command.ExecuteReader();
        var rows = new List<T>();
        while (reader.Read()) rows.Add(JsonSerializer.Deserialize<T>(reader.GetString(0), CloudBuildJobs.Json)!);
        return rows.ToArray();
    }

    internal GitLink Git(Guid id) => List<GitLink>().SingleOrDefault(x => x.Id == id) ?? throw new FileNotFoundException();

    internal RegistryEntry Registry(Guid id)
    {
        var entry = List<RegistryEntry>().SingleOrDefault(x => x.Id == id) ?? throw new FileNotFoundException();
        CheckHost(entry.Host);
        return entry;
    }

    internal static void CheckHost(string host)
    {
        if (host != "docker.io" && !Regex.IsMatch(host, @"\A[a-z0-9][a-z0-9-]{3,61}[a-z0-9]\.azurecr\.io\z"))
            throw new ArgumentException("Connect Docker Hub or an Azure Container Registry login server.");
    }

    internal void Insert<T>(Guid id, T metadata)
    {
        if (List<T>().Length >= 20) throw new ArgumentException("Remove an unused connection before adding another.");
        using var command = data.CreateCommand("""
            INSERT INTO rivetline.connections(workspace_id, kind, id, metadata) VALUES ($1, $2, $3, $4::jsonb)
            """);
        command.Parameters.AddWithValue(workspace);
        command.Parameters.AddWithValue(Kind<T>());
        command.Parameters.AddWithValue(id);
        command.Parameters.AddWithValue(JsonSerializer.Serialize(metadata, CloudBuildJobs.Json));
        command.ExecuteNonQuery();
    }

    internal void Remove<T>(Guid id)
    {
        using var command = data.CreateCommand("""
            DELETE FROM rivetline.connections WHERE workspace_id = $1 AND kind = $2 AND id = $3
            """);
        command.Parameters.AddWithValue(workspace);
        command.Parameters.AddWithValue(Kind<T>());
        command.Parameters.AddWithValue(id);
        if (command.ExecuteNonQuery() != 1) throw new FileNotFoundException();
    }

    internal RegistryEntry Register(RegisterRegistry input)
    {
        var entry = Workspace.ValidateRegistry(input);
        CheckHost(entry.Host);
        if (entry.Host == "docker.io" && (entry.Namespace.Length == 0 || entry.Namespace.Contains('/')))
            throw new ArgumentException("Provide a Docker Hub username or organization.");
        if (List<RegistryEntry>().Any(r => r.Name.Equals(entry.Name, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("Choose a unique registry name.");
        var credentials = ValidateCredential(input.Credentials);
        var secrets = Secrets("registry");
        secrets.Save(entry.Id, credentials);
        try { Insert(entry.Id, entry); }
        catch { secrets.Remove(entry.Id); throw; }
        return entry;
    }

    private static FeedCredentials ValidateCredential(FeedCredentials? credentials)
    {
        var value = RegistrySecrets.Validate(credentials);
        if (value.Secret.Any(char.IsControl) || value.Username.Any(char.IsControl) ||
            JsonSerializer.SerializeToUtf8Bytes(value).Length > 24000)
            throw new ArgumentException("Enter a valid registry username and token.");
        return value;
    }

    internal RegistryEntry Change(Guid id, FeedCredentials? credentials)
    {
        var entry = Registry(id);
        using var command = data.CreateCommand("""
            SELECT 1 FROM rivetline.builds WHERE workspace_id = $1 AND document #>> '{push,registry,id}' = $2
                AND document #>> '{push,status}' IN ('Queued', 'Running') LIMIT 1
            """);
        command.Parameters.AddWithValue(workspace);
        command.Parameters.AddWithValue(id.ToString());
        if (command.ExecuteScalar() is not null) throw new ArgumentException("Wait for the current push to finish.");
        var secrets = Secrets("registry");
        if (credentials is null)
        {
            secrets.Remove(id);
            Remove<RegistryEntry>(id);
        }
        else secrets.Save(id, ValidateCredential(credentials));
        return entry;
    }

    internal async Task<GitBuildRecipe> RecipeAsync(Guid id, CancellationToken token)
    {
        var jobs = services.GetRequiredService<CloudBuildJobs>();
        var build = await jobs.GetAsync(new(workspace, id), token);
        if (build is not { Status: BuildStatus.Verified, Receipt: not null, Archived: false })
            throw new FileNotFoundException();
        // Read the ZIP central directory and selected entry with ranged blob reads.
        await using var bundle = await jobs.Blob(workspace, id, "bundle").OpenReadAsync(cancellationToken: token);
        using var zip = new System.IO.Compression.ZipArchive(bundle);
        return ReadRecipe(build, zip);
    }

    internal static GitBuildRecipe ReadRecipe(StudioBuild build, System.IO.Compression.ZipArchive zip)
    {
        var entry = zip.GetEntry("recipe.json") ?? throw new FileNotFoundException();
        using var stream = entry.Open();
        return Workspace.VerifyGitRecipe(build, stream, entry.Length);
    }
}
