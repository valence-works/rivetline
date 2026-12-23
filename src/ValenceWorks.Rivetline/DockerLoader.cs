using System.Formats.Tar;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ValenceWorks.Rivetline;

internal static partial class DockerLoader
{
    internal static Dictionary<string, string> Tags(DistributionBuildRequest request, DistributionRecipe recipe, string? tagSeed)
    {
        var result = new Dictionary<string, string>();
        if (request.Load)
            foreach (var target in recipe.Targets)
            {
                // Git-free defaults are available only after resolving the application content.
                if (tagSeed is null && request.Tags?.ContainsKey(target.Name) != true) continue;
                var tag = request.Tags?.GetValueOrDefault(target.Name) ?? $"{target.Name}:{tagSeed![..12]}";
                if (string.IsNullOrEmpty(tag) || !ImageTag().IsMatch(tag) || result.ContainsValue(tag))
                    throw InvalidTags();
                result.Add(target.Name, tag);
            }
        if (request.Tags?.Keys.Any(k => !result.ContainsKey(k)) == true) throw InvalidTags();
        return result;
    }

    internal static async Task LoadAsync(string directory, TargetBuildReceipt target, string tag, CancellationToken token)
    {
        var platform = target.Platform.Split('/');
        var args = new List<string> { "--override-os", platform[0], "--override-arch", platform[1] };
        if (platform.Length == 3) args.AddRange(["--override-variant", platform[2]]);
        args.AddRange(["copy", "--quiet", "oci-archive:" + target.Archive, $"docker-archive:import.tar:{tag}"]);
        await Command.RunAsync("skopeo", args, directory, token);
        await Command.RunAsync("docker", ["load", "-i", "import.tar"], directory, token);
        File.Delete(Path.Combine(directory, "import.tar"));

        await CheckTagAsync(directory, target, tag, token);
    }

    internal static string PlatformFormat(string platform) =>
        platform.Split('/').Length == 3 ? "{{.Os}}/{{.Architecture}}/{{.Variant}}" : "{{.Os}}/{{.Architecture}}";

    internal static async Task CheckTagAsync(string directory, TargetBuildReceipt target, string tag, CancellationToken token)
    {
        if (!ImageTag().IsMatch(tag)) throw InvalidTags();
        // Docker's containerd store may report an index ID instead of the config digest.
        // Verify the configuration, including rootfs diff IDs, by reading back the local tag.
        await Command.RunAsync("docker", ["save", "-o", "import.tar", tag], directory, token);
        await CheckArchiveAsync(Path.Combine(directory, "import.tar"), target, tag, token);
    }

    internal static async Task CheckIdAsync(string directory, TargetBuildReceipt target, string id, CancellationToken token)
    {
        if (id == target.ConfigDigest) return;
        // A containerd image ID can be an index digest. Check its configuration
        // independently of the mutable tag before running or retaining anything.
        await Command.RunAsync("docker", ["save", "-o", "identity.tar", id], directory, token);
        await CheckArchiveAsync(Path.Combine(directory, "identity.tar"), target, null, token);
    }

    private static async Task CheckArchiveAsync(string path, TargetBuildReceipt target, string? tag, CancellationToken token)
    {
        await using var stream = File.OpenRead(path);
        string config;
        using (var tar = new TarReader(stream, leaveOpen: true))
        {
            var manifest = await FindAsync(tar, "manifest.json", token);
            using var json = await JsonDocument.ParseAsync(manifest, cancellationToken: token);
            var entry = json.RootElement.EnumerateArray().Single();
            config = entry.GetProperty("Config").GetString() ?? throw Mismatch();
            if (tag is not null && !entry.GetProperty("RepoTags").EnumerateArray().Any(v => v.GetString() == tag))
                throw Mismatch();
        }
        stream.Position = 0;
        using var reader = new TarReader(stream, leaveOpen: true);
        var data = await FindAsync(reader, config, token);
        if ("sha256:" + Convert.ToHexStringLower(await SHA256.HashDataAsync(data, token)) != target.ConfigDigest)
            throw Mismatch();
    }

    private static async Task<Stream> FindAsync(TarReader tar, string name, CancellationToken token)
    {
        while (await tar.GetNextEntryAsync(cancellationToken: token) is { } entry)
            if (entry.Name == name && entry.DataStream is not null) return entry.DataStream;
        throw Mismatch();
    }

    private static BuildInputException Mismatch() => new(DistributionFailureCategory.Integrity,
        "The imported Docker image does not match the verified OCI configuration or tag.");
    private static BuildInputException InvalidTags() => new(DistributionFailureCategory.InvalidInput,
        "Supply distinct local image tags for known targets with --load.");

    [GeneratedRegex(@"\A(?:[a-z0-9][a-z0-9.-]*(?::[0-9]+)?/)?[a-z0-9][a-z0-9._/-]*:[a-zA-Z0-9_][a-zA-Z0-9_.-]{0,127}\z")]
    private static partial Regex ImageTag();
}
