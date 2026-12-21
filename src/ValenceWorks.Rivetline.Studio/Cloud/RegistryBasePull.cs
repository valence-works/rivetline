using System.Security.Cryptography;
using System.Text.Json;

namespace ValenceWorks.Rivetline.Studio.Cloud;

// Fetch only content-addressed blobs from this repository. Never follow URLs supplied by a
// manifest or extract its layers on the web host. The worker receives a local OCI layout.
internal sealed class RegistryBasePull(string reference, string config)
{
    internal const long MaxBytes = 512L * 1024 * 1024;
    private const int MetadataLimit = 2 * 1024 * 1024;
    private const string Platform = "linux/amd64";
    private sealed record Blob(string Digest, long Size, string MediaType);

    internal async Task<long> VerifyAsync(string? layout, long budget, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(layout is null ? 35 : 180));
        try
        {
            return await ReadImageAsync(layout, budget, timeout.Token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is not ArgumentException)
        {
            throw new ArgumentException("Could not verify the pinned Linux AMD64 image. Check the digest, registry credentials and pull access.");
        }
    }

    private async Task<long> ReadImageAsync(string? layout, long budget, CancellationToken token)
    {
        var parts = reference.Split('@');
        var repository = parts[0];
        var digest = parts[1];
        var bytes = await MetadataAsync(digest, MetadataLimit, token, "manifest", "get", reference, "--format", "raw-body");
        using var doc = JsonDocument.Parse(bytes);
        var manifest = doc.RootElement;
        var mediaType = manifest.GetProperty("mediaType").GetString();
        if (manifest.GetProperty("schemaVersion").GetInt32() != 2 ||
            mediaType is not ("application/vnd.oci.image.manifest.v1+json" or "application/vnd.docker.distribution.manifest.v2+json") ||
            manifest.TryGetProperty("subject", out _) || manifest.TryGetProperty("artifactType", out _))
            throw new InvalidDataException();

        var image = Descriptor(manifest.GetProperty("config"));
        if (image.Size > MetadataLimit || image.MediaType is not
            ("application/vnd.oci.image.config.v1+json" or "application/vnd.docker.container.image.v1+json"))
            throw new InvalidDataException();
        var layers = manifest.GetProperty("layers");
        if (layers.GetArrayLength() > 128) throw new ArgumentException("Use a base image with up to 128 layers.");
        var blobs = layers.EnumerateArray().Select(Descriptor).ToArray();
        long size = bytes.Length + image.Size;
        foreach (var layer in blobs)
        {
            if (layer.MediaType is not ("application/vnd.oci.image.layer.v1.tar" or "application/vnd.oci.image.layer.v1.tar+gzip"
                or "application/vnd.oci.image.layer.v1.tar+zstd" or "application/vnd.docker.image.rootfs.diff.tar.gzip"))
                throw new ArgumentException("Use standard OCI or Docker image layers stored in this registry.");
            size = checked(size + layer.Size);
        }
        if (size > budget) throw new ArgumentException("Use up to 512 MiB of compressed registry bases per build.");
        var details = await MetadataAsync(image.Digest, image.Size, token, "blob", "get", repository, image.Digest);
        if (details.LongLength != image.Size) throw new InvalidDataException();
        using var configuration = JsonDocument.Parse(details);
        ValidateConfig(configuration.RootElement, blobs.Length);
        if (layout is null) return size;

        var directory = Directory.CreateDirectory(Path.Combine(layout, "blobs", "sha256")).FullName;
        string PathFor(string id) => Path.Combine(directory, id[7..]);
        await File.WriteAllBytesAsync(PathFor(digest), bytes, token);
        await File.WriteAllBytesAsync(PathFor(image.Digest), details, token);
        await DistributionFiles.WriteAsync(Path.Combine(layout, "oci-layout"), new { imageLayoutVersion = "1.0.0" }, token);
        await DistributionFiles.WriteAsync(Path.Combine(layout, "index.json"), new
        {
            schemaVersion = 2, manifests = new[] { new { digest, mediaType, size = bytes.Length } }
        }, token);
        foreach (var layer in blobs.DistinctBy(b => b.Digest))
        {
            await using var file = new FileStream(PathFor(layer.Digest), FileMode.CreateNew, FileAccess.Write);
            if (await RegistryClient.DownloadAsync(config, file, layer.Size, token, "blob", "get", repository, layer.Digest) != layer.Size)
                throw new InvalidDataException();
        }
        await OciImages.VerifyBaseAsync(layout, digest, Platform, token);
        return size;
    }

    private async Task<byte[]> MetadataAsync(string digest, long limit, CancellationToken token, params string[] args)
    {
        using var output = new MemoryStream();
        await RegistryClient.DownloadAsync(config, output, limit, token, args);
        var bytes = output.ToArray();
        if ("sha256:" + Convert.ToHexStringLower(SHA256.HashData(bytes)) != digest) throw new InvalidDataException();
        return bytes;
    }

    private static Blob Descriptor(JsonElement item)
    {
        var digest = item.GetProperty("digest").GetString();
        var size = item.GetProperty("size").GetInt64();
        var type = item.GetProperty("mediaType").GetString();
        if (digest is null || !OciImages.IsDigest(digest) || size <= 0 || type is null ||
            item.TryGetProperty("urls", out _) || item.TryGetProperty("data", out _))
            throw new InvalidDataException();
        return new(digest, size, type);
    }

    internal static void ValidateConfig(JsonElement data, int layers)
    {
        if (!OciImages.MatchesPlatform(data, Platform))
            throw new ArgumentException("Choose an image built for Linux AMD64.");
        var fs = data.GetProperty("rootfs");
        var ids = fs.GetProperty("diff_ids");
        if (fs.GetProperty("type").GetString() != "layers" || ids.GetArrayLength() != layers ||
            ids.EnumerateArray().Any(id => id.GetString() is not { } value || !OciImages.IsDigest(value)))
            throw new InvalidDataException();
        // An inherited ONBUILD would turn Studio's copy-only Dockerfile into a build script.
        foreach (var field in data.EnumerateObject())
        {
            if (!field.Name.Equals("config", StringComparison.OrdinalIgnoreCase) || field.Value.ValueKind == JsonValueKind.Null) continue;
            foreach (var property in field.Value.EnumerateObject())
                if (property.Name.Equals("OnBuild", StringComparison.OrdinalIgnoreCase) &&
                    property.Value.ValueKind != JsonValueKind.Null && property.Value.GetArrayLength() != 0)
                    throw new ArgumentException("Choose a base image without ONBUILD instructions. Hosted builds only copy files.");
        }
    }
}
