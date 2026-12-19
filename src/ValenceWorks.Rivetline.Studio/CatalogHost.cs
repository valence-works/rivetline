using System.Security.Cryptography;
using System.Text.Json;

namespace ValenceWorks.Rivetline.Studio;

// Optional standalone HTTP store. No worker routes, workspace, feed credentials or Docker socket.
internal static class CatalogHost
{
    internal static void Map(WebApplication app)
    {
        const string storage = "/catalog-data";
        const string connections = "/local-catalogs/connections.json";
        const string reader = "/catalog-reader/connections.json";
        static string Secret() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        static void Save(string path, CatalogConnection[] values)
        {
            File.WriteAllBytes(path + ".tmp", JsonSerializer.SerializeToUtf8Bytes(values, PublishedEntry.Wire));
            File.Move(path + ".tmp", path);
        }
        if (!File.Exists(connections))
            Save(connections, [
                new("team", "Team", "private", "http://catalog:8080/private", Secret(), true),
                new("community", "Community", "public", "http://catalog:8080/public", Secret(), true)
            ]);
        if (!File.Exists(reader))
            Save(reader, [
                new("team", "Team", "private", "http://catalog:8080/private", Secret(), false),
                new("community", "Community", "public", "http://catalog:8080/public", null, false)
            ]);
        var writers = JsonSerializer.Deserialize<CatalogConnection[]>(File.ReadAllBytes(connections), PublishedEntry.Wire)!;
        var readers = JsonSerializer.Deserialize<CatalogConnection[]>(File.ReadAllBytes(reader), PublishedEntry.Wire)!;
        foreach (var scope in new[] { "private", "public" })
        {
            var directory = Directory.CreateDirectory(Path.Combine(storage, scope)).FullName;
            var group = app.MapGroup("/" + scope);
            group.AddEndpointFilter(async (context, next) =>
            {
                var request = context.HttpContext.Request;
                var read = HttpMethods.IsGet(request.Method);
                context.HttpContext.Response.Headers.CacheControl = "no-store";
                bool Authorized(CatalogConnection c) => c.Access == scope && !string.IsNullOrEmpty(c.Token)
                    && request.Headers.Authorization == "Bearer " + c.Token;
                if (!(read && (scope == "public" || readers.Any(Authorized))) && !writers.Any(Authorized))
                    return Results.Unauthorized();
                try { return await next(context); }
                catch (Exception e) when (e is ArgumentException or JsonException) { return Results.BadRequest(); }
            });
            group.MapGet("/", () => Directory.EnumerateFiles(directory, "*.json").Select(file =>
                JsonSerializer.Deserialize<PublishedEntry>(File.ReadAllBytes(file), PublishedEntry.Wire)!.Item).ToArray());
            group.MapGet("/{kind}/{key}", (string kind, string key) =>
            {
                var path = Path.Combine(directory, FileName(kind, key));
                return File.Exists(path) ? Results.File(path, "application/json") : Results.NotFound();
            });
            group.MapPut("/{kind}/{key}", async (string kind, string key, HttpRequest request, CancellationToken token) =>
            {
                var path = Path.Combine(directory, FileName(kind, key));
                var entry = await JsonSerializer.DeserializeAsync<PublishedEntry>(request.Body, PublishedEntry.Wire, token)
                    ?? throw new JsonException();
                Workspace.ValidateEntry(entry);
                if (entry.Item.Kind != kind || entry.Item.Key != key || entry.Bytes.Length > CatalogClient.Limit)
                    return Results.BadRequest();
                var temporary = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
                try
                {
                    await File.WriteAllBytesAsync(temporary, entry.Bytes, token);
                    File.Move(temporary, path);
                    return Results.NoContent();
                }
                catch (IOException) when (File.Exists(path)) { return Results.Conflict(); }
                finally { File.Delete(temporary); }
            });
        }
    }

    private static string FileName(string kind, string key)
    {
        var parts = key.Split('@');
        if (kind is not ("capability" or "preset") || parts.Length != 2) throw new ArgumentException();
        Workspace.CheckIdentity(parts[0], parts[1]);
        return kind + "-" + key + ".json";
    }
}
