using System.Formats.Tar;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ValenceWorks.Rivetline;

internal static partial class OciImages
{
    private const int MaxMetadataSize = 10 * 1024 * 1024;

    internal static bool IsDigest(string value) => Digest().IsMatch(value);

    internal static async Task<string> VerifyBaseAsync(string layout, string digest, string platform, CancellationToken token)
    {
        ValidateLayout(await ReadFileJsonAsync(Path.Combine(layout, "oci-layout"), token));
        var index = await ReadFileJsonAsync(Path.Combine(layout, "index.json"), token);
        var selected = IndexEntries(index).Single(descriptor => ReadBlob(descriptor).Digest == digest);
        var result = await VerifyImageAsync(selected, platform, singleImage: false, ReadDocumentAsync, VerifyBlobAsync, token);
        return result.Manifest;

        Task<JsonElement> ReadDocumentAsync(Blob blob, CancellationToken cancellationToken) =>
            ReadFileJsonAsync(Path.Combine(layout, blob.Path), cancellationToken);

        async Task VerifyBlobAsync(Blob blob, CancellationToken cancellationToken)
        {
            var path = Path.Combine(layout, blob.Path);
            if (new FileInfo(path).Length != blob.Size || await DistributionFiles.HashAsync(path, cancellationToken) != blob.Digest)
                throw InvalidOci();
        }
    }

    internal static async Task<(string Manifest, string Config)> DescribeArchiveAsync(
        string path, string platform, CancellationToken token)
    {
        var entries = new Dictionary<string, Blob>(StringComparer.Ordinal);
        JsonElement index = default;
        JsonElement layout = default;
        await using var stream = File.OpenRead(path);
        using (var tar = new TarReader(stream, leaveOpen: true))
        {
            while (await tar.GetNextEntryAsync(cancellationToken: token) is { } entry)
            {
                if (entry.EntryType == TarEntryType.Directory)
                    continue;
                if (entry.DataStream is null ||
                    entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile))
                    throw InvalidOci();

                switch (entry.Name)
                {
                    case "index.json" when index.ValueKind == JsonValueKind.Undefined:
                        index = await ReadJsonAsync(entry.DataStream, entry.Length, token);
                        break;
                    case "oci-layout" when layout.ValueKind == JsonValueKind.Undefined:
                        layout = await ReadJsonAsync(entry.DataStream, entry.Length, token);
                        break;
                    default:
                        if (!entry.Name.StartsWith("blobs/sha256/", StringComparison.Ordinal))
                            throw InvalidOci();
                        var digest = "sha256:" + entry.Name["blobs/sha256/".Length..];
                        if (!IsDigest(digest) || entries.ContainsKey(entry.Name) ||
                            digest != "sha256:" + Convert.ToHexStringLower(await SHA256.HashDataAsync(entry.DataStream, token)))
                            throw InvalidOci();
                        entries.Add(entry.Name, new Blob(digest, entry.Length));
                        break;
                }
            }
        }

        ValidateLayout(layout);
        var selected = IndexEntries(index).Single();
        return await VerifyImageAsync(selected, platform, singleImage: true, ReadDocumentAsync, VerifyBlobAsync, token);

        async Task<JsonElement> ReadDocumentAsync(Blob blob, CancellationToken cancellationToken)
        {
            stream.Position = 0;
            using var tar = new TarReader(stream, leaveOpen: true);
            while (await tar.GetNextEntryAsync(cancellationToken: cancellationToken) is { } entry)
                if (entry.Name == blob.Path && entry.DataStream is not null)
                    return await ReadJsonAsync(entry.DataStream, entry.Length, cancellationToken);
            throw InvalidOci();
        }

        Task VerifyBlobAsync(Blob blob, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return entries.TryGetValue(blob.Path, out var actual) && actual == blob
                ? Task.CompletedTask
                : throw InvalidOci();
        }
    }

    internal static bool MatchesPlatform(JsonElement item, string platform)
    {
        var parts = platform.Split('/');
        return item.GetProperty("os").GetString() == parts[0] &&
               item.GetProperty("architecture").GetString() == parts[1] &&
               (parts.Length == 2 || (item.TryGetProperty("variant", out var variant) && variant.GetString() == parts[2]));
    }

    private static async Task<(string Manifest, string Config)> VerifyImageAsync(
        JsonElement selected, string platform, bool singleImage,
        Func<Blob, CancellationToken, Task<JsonElement>> readDocument,
        Func<Blob, CancellationToken, Task> verifyBlob, CancellationToken token)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal);
        while (true)
        {
            if (selected.TryGetProperty("platform", out var declared) && !MatchesPlatform(declared, platform))
                throw InvalidOci();
            var descriptor = ReadBlob(selected);
            if (visited.Count == 8 || !visited.Add(descriptor.Digest))
                throw InvalidOci();
            await verifyBlob(descriptor, token);
            var document = await readDocument(descriptor, token);
            if (document.GetProperty("schemaVersion").GetInt32() != 2)
                throw InvalidOci();

            var mediaType = selected.GetProperty("mediaType").GetString();
            if (mediaType is "application/vnd.oci.image.index.v1+json" or
                "application/vnd.docker.distribution.manifest.list.v2+json")
            {
                var entries = IndexEntries(document);
                selected = singleImage ? entries.Single() : entries.Single(item =>
                    item.TryGetProperty("platform", out var candidate) && MatchesPlatform(candidate, platform));
                continue;
            }

            if (mediaType is not ("application/vnd.oci.image.manifest.v1+json" or
                "application/vnd.docker.distribution.manifest.v2+json"))
                throw InvalidOci();
            var configEntry = document.GetProperty("config");
            if (configEntry.GetProperty("mediaType").GetString() is not ("application/vnd.oci.image.config.v1+json" or
                "application/vnd.docker.container.image.v1+json"))
                throw InvalidOci();
            var config = ReadBlob(configEntry);
            await verifyBlob(config, token);
            var details = await readDocument(config, token);
            if (!MatchesPlatform(details, platform))
                throw InvalidOci();
            var layers = document.GetProperty("layers").EnumerateArray().Select(ReadBlob).ToArray();
            var rootFileSystem = details.GetProperty("rootfs");
            var diffIds = rootFileSystem.GetProperty("diff_ids");
            if (rootFileSystem.GetProperty("type").GetString() != "layers" || diffIds.GetArrayLength() != layers.Length ||
                diffIds.EnumerateArray().Any(item => item.GetString() is not { } digest || !IsDigest(digest)))
                throw InvalidOci();
            foreach (var layer in layers)
                await verifyBlob(layer, token);
            return (descriptor.Digest, config.Digest);
        }
    }

    private static void ValidateLayout(JsonElement layout)
    {
        if (layout.ValueKind != JsonValueKind.Object || layout.GetProperty("imageLayoutVersion").GetString() != "1.0.0")
            throw InvalidOci();
    }

    private static JsonElement.ArrayEnumerator IndexEntries(JsonElement index)
    {
        if (index.ValueKind != JsonValueKind.Object || index.GetProperty("schemaVersion").GetInt32() != 2)
            throw InvalidOci();
        return index.GetProperty("manifests").EnumerateArray();
    }

    private static Blob ReadBlob(JsonElement descriptor)
    {
        var digest = descriptor.GetProperty("digest").GetString();
        var size = descriptor.GetProperty("size").GetInt64();
        return digest is not null && IsDigest(digest) && size >= 0 ? new Blob(digest, size) : throw InvalidOci();
    }

    private static async Task<JsonElement> ReadFileJsonAsync(string path, CancellationToken token)
    {
        await using var stream = File.OpenRead(path);
        return await ReadJsonAsync(stream, stream.Length, token);
    }

    private static async Task<JsonElement> ReadJsonAsync(Stream stream, long length, CancellationToken token)
    {
        if (length > MaxMetadataSize)
            throw InvalidOci();
        using var value = await JsonDocument.ParseAsync(stream, cancellationToken: token);
        return value.RootElement.Clone();
    }

    private static InvalidDataException InvalidOci() => new("Invalid or incomplete OCI image graph.");

    private sealed record Blob(string Digest, long Size)
    {
        internal string Path => "blobs/sha256/" + Digest[7..];
    }

    [GeneratedRegex(@"\Asha256:[0-9a-f]{64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Digest();
}
