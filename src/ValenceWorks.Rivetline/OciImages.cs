using System.Formats.Tar;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ValenceWorks.Rivetline;

internal static partial class OciImages
{
    internal static bool IsDigest(string value) => Digest().IsMatch(value);

    internal static async Task VerifyBaseAsync(string layout, string digest, string platform, CancellationToken token)
    {
        var checkedBlobs = new HashSet<string>(StringComparer.Ordinal);
        using var index = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(layout, "index.json"), token));
        var selected = index.RootElement.GetProperty("manifests").EnumerateArray()
            .SingleOrDefault(descriptor => descriptor.GetProperty("digest").GetString() == digest);
        if (selected.ValueKind == JsonValueKind.Undefined ||
            !await VerifyDescriptorAsync(selected, platform, token))
            throw new InvalidOperationException($"The supplied OCI base does not contain {digest} for {platform}.");

        async Task<bool> VerifyDescriptorAsync(JsonElement descriptor, string requested, CancellationToken cancellationToken)
        {
            var path = await VerifyBlobAsync(descriptor, cancellationToken);
            using var document = JsonDocument.Parse(await File.ReadAllBytesAsync(path, cancellationToken));
            var root = document.RootElement;
            if (root.TryGetProperty("manifests", out var manifests))
            {
                foreach (var child in manifests.EnumerateArray().Where(item => DeclaresPlatform(item, requested)))
                    if (await VerifyDescriptorAsync(child, requested, cancellationToken))
                        return true;
                return false;
            }

            var configPath = await VerifyBlobAsync(root.GetProperty("config"), cancellationToken);
            using var config = JsonDocument.Parse(await File.ReadAllBytesAsync(configPath, cancellationToken));
            if (!MatchesPlatform(config.RootElement, requested))
                return false;
            foreach (var layer in root.GetProperty("layers").EnumerateArray())
                await VerifyBlobAsync(layer, cancellationToken);
            return true;
        }

        async Task<string> VerifyBlobAsync(JsonElement descriptor, CancellationToken cancellationToken)
        {
            var hash = descriptor.GetProperty("digest").GetString();
            if (hash is null || !IsDigest(hash))
                throw new InvalidOperationException("OCI base contains an invalid blob digest.");
            var path = Path.Combine(layout, "blobs", "sha256", hash[7..]);
            if (checkedBlobs.Add(hash) &&
                (!File.Exists(path) || new FileInfo(path).Length != descriptor.GetProperty("size").GetInt64() ||
                 await DistributionFiles.HashAsync(path, cancellationToken) != hash))
                throw new InvalidOperationException($"OCI base blob {hash} is absent or has changed.");
            return path;
        }
    }

    internal static async Task<(string Manifest, string Config)> DescribeArchiveAsync(
        string path, string platform, CancellationToken token)
    {
        var index = await ReadArchiveJsonAsync(path, "index.json", token);
        var descriptor = index.GetProperty("manifests").EnumerateArray()
            .Single(item => DeclaresPlatform(item, platform));
        var manifestDigest = ReadDigest(descriptor);
        var manifest = await ReadArchiveJsonAsync(path, "blobs/sha256/" + manifestDigest[7..], token);
        var configDigest = ReadDigest(manifest.GetProperty("config"));
        var config = await ReadArchiveJsonAsync(path, "blobs/sha256/" + configDigest[7..], token);
        if (!MatchesPlatform(config, platform))
            throw new InvalidOperationException($"The image archive does not contain the requested platform {platform}.");
        return (manifestDigest, configDigest);
    }

    private static string ReadDigest(JsonElement descriptor)
    {
        var digest = descriptor.GetProperty("digest").GetString();
        return digest is not null && IsDigest(digest) ? digest : throw new InvalidOperationException("Invalid OCI image digest.");
    }

    private static bool DeclaresPlatform(JsonElement descriptor, string platform) =>
        !descriptor.TryGetProperty("platform", out var details) || MatchesPlatform(details, platform);

    private static bool MatchesPlatform(JsonElement item, string platform)
    {
        var parts = platform.Split('/');
        return item.GetProperty("os").GetString() == parts[0] &&
               item.GetProperty("architecture").GetString() == parts[1] &&
               (parts.Length == 2 || (item.TryGetProperty("variant", out var variant) && variant.GetString() == parts[2]));
    }

    private static async Task<JsonElement> ReadArchiveJsonAsync(string path, string name, CancellationToken token)
    {
        await using var stream = File.OpenRead(path);
        await using var reader = new TarReader(stream);
        while (await reader.GetNextEntryAsync(cancellationToken: token) is { } entry)
        {
            if (entry.Name != name || entry.DataStream is null)
                continue;
            if (entry.Length > 10 * 1024 * 1024)
                throw new InvalidOperationException($"OCI descriptor '{name}' is too large.");
            using var value = await JsonDocument.ParseAsync(entry.DataStream, cancellationToken: token);
            return value.RootElement.Clone();
        }

        throw new InvalidOperationException($"The built image is missing OCI descriptor '{name}'.");
    }

    [GeneratedRegex(@"\Asha256:[0-9a-f]{64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Digest();
}
