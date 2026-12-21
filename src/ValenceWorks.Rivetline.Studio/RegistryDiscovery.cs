using System.Text.Json;
using System.Text.RegularExpressions;

namespace ValenceWorks.Rivetline.Studio;

internal sealed record RegistryQuery(string? Repository = null, string? Tag = null, string? After = null, string? HubNamespace = null);

internal sealed partial class Workspace
{
    private static readonly Regex TagName = new(@"\A[a-zA-Z0-9_][a-zA-Z0-9_.-]{0,127}\z");
    private static readonly Regex ImageDigest = new(@"\Asha256:[0-9a-f]{64}\z");

    internal async Task<object> BrowseRegistryAsync(Guid id, RegistryQuery query, IHttpClientFactory clients, CancellationToken token)
    {
        // The empty ID is a public Docker Hub lookup. Never send saved credentials to the Hub catalog API.
        var registry = id == Guid.Empty ? new RegistryEntry(id, "Docker Hub", "docker.io", "", false)
            : Read<RegistryEntry>(RegistryPath(id));
        return await BrowseRegistryAsync(registry, query, clients, () => RegistryClient.Config(registry, RegistryCredentials), token);
    }

    internal static async Task<object> BrowseRegistryAsync(RegistryEntry registry, RegistryQuery query, IHttpClientFactory clients,
        Func<string> configuration, CancellationToken token)
    {
        var hub = registry.Host == "docker.io";
        var prefix = registry.Namespace.Length > 0 ? registry.Namespace : hub ? query.HubNamespace ?? "" : "";
        if (prefix.Length > 0 && !Repository(prefix)) throw new ArgumentException("Enter a lowercase repository namespace.");
        if (query.Tag is not null && (query.Repository is null || !TagName.IsMatch(query.Tag) && !ImageDigest.IsMatch(query.Tag)))
            throw new ArgumentException("Enter a tag or sha256 digest.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(24));
        const int size = 25;
        try
        {
            if (query.Repository is null && hub)
            {
                if (prefix.Length == 0 || prefix.Contains('/')) throw new ArgumentException("Enter a Docker Hub organization or username.");
                var page = 1;
                if (query.After != null && (!int.TryParse(query.After, out page) || page <= 0))
                    throw new ArgumentException("Invalid page.");
                using var client = clients.CreateClient("docker-hub");
                var json = await client.GetStringAsync($"{prefix}/repositories?page_size={size}&page={page}", timeout.Token);
                using var doc = JsonDocument.Parse(json);
                var names = doc.RootElement.GetProperty("results").EnumerateArray()
                    .Select(x => prefix + "/" + x.GetProperty("name").GetString()).Where(Repository).Take(size).ToArray();
                return new { items = names, next = doc.RootElement.GetProperty("next").ValueKind == JsonValueKind.String ? (page + 1).ToString() : null };
            }

            var config = configuration();
            async Task<object> List(string command, string path, Func<string, bool> valid)
            {
                var args = new List<string> { command, "ls", path, "--limit", (size + 1).ToString() };
                if (query.After is { } cursor)
                {
                    if (!valid(cursor)) throw new ArgumentException("Invalid page.");
                    args.AddRange(["--last", cursor]);
                }
                var text = await RegistryClient.Run(config, timeout.Token, args.ToArray());
                var rows = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Where(valid).Take(size + 1).ToArray();
                var items = rows.Take(size).ToArray();
                var next = rows.Length > size && items[^1] != query.After ? items[^1] : null;
                if (command == "repo" && prefix.Length > 0)
                    items = items.Where(r => r.StartsWith(prefix + "/", StringComparison.Ordinal)).ToArray();
                return new { items, next };
            }
            if (query.Repository is null) return await List("repo", registry.Host, Repository);
            if (!Repository(query.Repository) || prefix.Length != 0 && !query.Repository.StartsWith(prefix + "/", StringComparison.Ordinal))
                throw new ArgumentException("Choose a lowercase repository in this namespace.");
            var repository = registry.Host + "/" + query.Repository;
            if (query.Tag is null) return await List("tag", repository, TagName.IsMatch);

            // Resolve once. All subsequent requests use the immutable reference.
            var result = await RegistryClient.Run(config, timeout.Token, "manifest", "get", repository + (ImageDigest.IsMatch(query.Tag) ? "@" : ":") + query.Tag,
                "--format", "{{.GetDescriptor.Digest}} {{json .}}");
            var parts = result.Split(' ', 2);
            if (parts.Length != 2 || !ImageDigest.IsMatch(parts[0]) || ImageDigest.IsMatch(query.Tag) && parts[0] != query.Tag) throw new InvalidDataException();
            var reference = repository + "@" + parts[0];
            using var manifest = JsonDocument.Parse(parts[1]);
            var platforms = new Dictionary<string, string>();
            if (manifest.RootElement.TryGetProperty("manifests", out var children))
            {
                foreach (var child in children.EnumerateArray())
                {
                    if (!child.TryGetProperty("platform", out var platform) || platform.ValueKind != JsonValueKind.Object ||
                        !platform.TryGetProperty("os", out var os) || !platform.TryGetProperty("architecture", out var arch)) continue;
                    var name = $"{os}/{arch}";
                    if (!Platforms.Contains(name)) continue;
                    var digest = child.GetProperty("digest").GetString();
                    if (digest is null || !ImageDigest.IsMatch(digest)) throw new InvalidDataException();
                    platforms.TryAdd(name, digest);
                }
            }
            else
            {
                var name = await RegistryClient.Run(config, timeout.Token, "image", "inspect", reference,
                    "--format", "{{.OS}}/{{.Architecture}}");
                if (Platforms.Contains(name)) platforms.Add(name, parts[0]);
            }
            return new { reference, platforms };
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is not ArgumentException)
        {
            throw new ArgumentException(query.Repository is null
                ? "Cannot list this registry. Check listing access or enter the repository directly."
                : "Could not read the image. Check the repository, tag and pull access, then try again.");
        }
    }
}
