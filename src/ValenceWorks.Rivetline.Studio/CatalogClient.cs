using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace ValenceWorks.Rivetline.Studio;

internal sealed record CatalogConnection(string Id, string Name, string Access, string Url, string? Token, bool CanPublish);

// Only the operator can configure endpoints and credentials. The browser selects a connection by ID.
internal sealed class CatalogClient(HttpClient http)
{
    internal const int Limit = 2 * 1024 * 1024;

    private static CatalogConnection[] Connections()
    {
        var list = new List<CatalogConnection>();
        foreach (var file in new[] { "/local-catalogs/connections.json", "/catalog-connections/connections.json" })
        {
            if (!File.Exists(file)) continue;
            try
            {
                var configs = JsonSerializer.Deserialize<CatalogConnection[]>(File.ReadAllBytes(file), PublishedEntry.Wire);
                if (configs is null) throw new JsonException();
                foreach (var c in configs)
                {
                    if (c is null || string.IsNullOrWhiteSpace(c.Id) || !c.Id.All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '-') ||
                        list.Any(other => other.Id == c.Id) || string.IsNullOrWhiteSpace(c.Name) ||
                        c.Access is not ("private" or "public") || !Uri.TryCreate(c.Url, UriKind.Absolute, out var uri) ||
                        uri.UserInfo != "" || uri.Query != "" || uri.Fragment != "" ||
                        (uri.Scheme != "https" && !(uri.Scheme == "http" && uri.Host == "catalog" && uri.Port == 8080)) ||
                        ((c.Access == "private" || c.CanPublish) && string.IsNullOrWhiteSpace(c.Token)))
                        throw new JsonException();
                    list.Add(c);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
            {
                throw new ArgumentException("Check the worker catalog connections file.");
            }
        }
        return list.ToArray();
    }

    internal object Sources() => Connections().Select(c => new { c.Id, c.Name, c.Access, c.CanPublish, c.Url });

    internal CatalogConnection Connection(string id, bool publish = false)
    {
        var source = Connections().SingleOrDefault(c => c.Id == id) ?? throw new ArgumentException("Choose a configured catalog.");
        if (publish && !source.CanPublish) throw new ArgumentException("This catalog connection is read-only.");
        return source;
    }

    internal async Task<CatalogItem[]> ListAsync(string id, CancellationToken token)
    {
        var bytes = await SendAsync(Connection(id), "", null, token);
        var items = JsonSerializer.Deserialize<CatalogItem[]>(bytes, PublishedEntry.Wire) ?? throw new JsonException();
        foreach (var item in items)
        {
            if (item is null || item.Digest is not { Length: 64 } || string.IsNullOrWhiteSpace(item.Name))
                throw new ArgumentException("Invalid catalog listing.");
            PathFor(item.Kind, item.Key);
        }
        return items.OrderBy(i => i.Kind).ThenBy(i => i.Key.Split('@')[0])
            .ThenByDescending(i => Version.Parse(i.Key.Split('@')[1])).ToArray();
    }

    private static string PathFor(string kind, string key)
    {
        var parts = key?.Split('@');
        if (kind is not ("preset" or "capability") || parts?.Length != 2)
            throw new ArgumentException("Choose a versioned preset or capability.");
        Workspace.CheckIdentity(parts[0], parts[1]);
        return $"/{kind}/{key}";
    }

    internal async Task<PublishedEntry> FetchAsync(CatalogConnection source, CatalogSelection selection, CancellationToken token)
    {
        var bytes = await SendAsync(source, PathFor(selection.Kind, selection.Key), null, token);
        if (Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)) != selection.Digest)
            throw new ArgumentException("The selected version changed. Refresh the catalog and review it again.");
        return JsonSerializer.Deserialize<PublishedEntry>(bytes, PublishedEntry.Wire) ?? throw new JsonException();
    }

    internal async Task PublishAsync(CatalogConnection source, PublishedEntry entry, CancellationToken token)
    {
        var item = entry.Item;
        if (entry.Bytes.Length > Limit) throw new ArgumentException("Catalog entries are limited to 2 MiB.");
        await SendAsync(source, PathFor(item.Kind, item.Key), entry.Bytes, token);
    }

    private async Task<byte[]> SendAsync(CatalogConnection source, string path, byte[]? body, CancellationToken token)
    {
        using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Put, source.Url.TrimEnd('/') + path);
        if (body is not null)
        {
            request.Content = new ByteArrayContent(body);
            request.Content.Headers.ContentType = new("application/json");
            request.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Any);
        }
        if (body is not null || source.Access == "private")
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", source.Token);
        try
        {
            using var response = await http.SendAsync(request, token);
            if (response.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.PreconditionFailed)
                throw new ArgumentException("This version is already published. Choose a new version.");
            if (!response.IsSuccessStatusCode)
                throw new ArgumentException($"Catalog request failed (HTTP {(int)response.StatusCode}). Check the connection and permissions.");
            return await response.Content.ReadAsByteArrayAsync(token);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !token.IsCancellationRequested)
        {
            throw new ArgumentException("The catalog did not respond or exceeded the 2 MiB limit. Try again.");
        }
    }
}
