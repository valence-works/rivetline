using System.Text.Json;
using System.Text.RegularExpressions;
using NuGet.Versioning;

namespace ValenceWorks.Rivetline;

/// <param name="Provided">The packages that the host has itself, so the image doesn't get them again.</param>
/// <param name="Matching">The version that fits the host, for each package that its publisher released with it.</param>
internal sealed record HostPackages(SortedDictionary<string, string> Provided, IReadOnlyDictionary<string, string> Matching);

internal static partial class PackageInputs
{
    private const string Label = "io.valenceworks.image-profile.";
    private static readonly JsonDocumentOptions Settings = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    // Read the same platform manifest that BuildKit will use. Never execute the base.
    internal static async Task<HostPackages> ReadHostAsync(
        TargetRecipe target, string reference, string workspace, CancellationToken token)
    {
        await Command.RunAsync("docker", ["pull", "--platform", target.Platform, reference], workspace, token);
        var metadata = await Command.RunAsync("docker", ["image", "inspect", "--format",
            DockerLoader.PlatformFormat(target.Platform) + " {{json .Config.Labels}}", reference], workspace, token, true);
        if (!metadata.StartsWith(target.Platform + " ", StringComparison.Ordinal))
            throw InvalidHost("The base does not match the requested platform.");
        using var labels = JsonDocument.Parse(metadata[(target.Platform.Length + 1)..]);
        var (path, provided, versions) = ReadLabels(labels.RootElement, target.TargetFramework);
        var name = "rivetline-base-" + Guid.NewGuid().ToString("N");
        try
        {
            await Command.RunAsync("docker", ["create", "--pull", "never", "--platform", target.Platform,
                "--name", name, reference], workspace, token);
            using var deps = await CopyJsonAsync(name, path, workspace, token);
            return new HostPackages(
                ReadProvided(target, deps.RootElement, provided,
                    provided is null ? await ReadSharedAsync(name, Path.GetDirectoryName(path)!, workspace, token) : new HashSet<string>()),
                versions is null ? new Dictionary<string, string>() : await ReadMatchingAsync(target, name, versions, workspace, token));
        }
        finally
        {
            await RemoveContainerAsync(name, workspace);
        }
    }

    // A package that the host declares as its own must not be baked too: the types of a second copy are not the host's types.
    // Only the Production list is complete when a host has one: the general list serves its development builds.
    private static async Task<IReadOnlySet<string>> ReadSharedAsync(string container, string directory, string workspace, CancellationToken token)
    {
        foreach (var file in new[] { "appsettings.Production.json", "appsettings.json" })
        {
            try
            {
                using var settings = await CopyJsonAsync(container, $"{directory}/{file}", workspace, token);
                if (settings.RootElement.TryGetProperty("Nuplane", out var nuplane) &&
                    nuplane.TryGetProperty("HostProvidedPackages", out var ids))
                    return ids.EnumerateArray().Select(id => id.GetString() ?? throw new JsonException())
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);
            }
            catch (CommandFailure)
            {
                // A host needs neither file, and the dependency file just came out of the same container.
            }
            catch (Exception error) when (error is JsonException or InvalidOperationException)
            {
                throw InvalidHost($"The host's {file} is not valid.");
            }
        }
        return new HashSet<string>();
    }

    private static async Task<IReadOnlyDictionary<string, string>> ReadMatchingAsync(
        TargetRecipe target, string container, string path, string workspace, CancellationToken token)
    {
        try
        {
            using var file = await CopyJsonAsync(container, path, workspace, token);
            var versions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var package in file.RootElement.EnumerateObject())
            {
                ValidateId(package.Name, target);
                if (!NuGetVersion.TryParse(package.Value.GetString(), out var version)) throw new JsonException();
                versions.Add(package.Name, version.ToNormalizedString());
            }
            return versions;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or ArgumentException)
        {
            throw InvalidHost($"The host's {Path.GetFileName(path)} is not valid.");
        }
    }

    private static async Task<JsonDocument> CopyJsonAsync(string container, string path, string workspace, CancellationToken token)
    {
        var file = Path.Combine(workspace, "host-" + Path.GetFileName(path));
        await Command.RunAsync("docker", ["cp", $"{container}:{path}", file], workspace, token);
        if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
            throw InvalidHost("The host dependency and settings files must be regular files.");
        await using var stream = File.OpenRead(file);
        return await JsonDocument.ParseAsync(stream, Settings, token);
    }

    internal static async Task RemoveContainerAsync(string name, string workspace)
    {
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try { await Command.RunAsync("docker", ["rm", "-fv", name], workspace, cleanup.Token); }
        catch (Exception e) when (e is CommandFailure or OperationCanceledException)
        {
            // A cancelled create can leave no container. Preserve the original failure.
        }
    }

    internal static (string Path, string[]? Provided, string? Versions) ReadLabels(JsonElement labels, string framework)
    {
        string? Value(string key) => labels.TryGetProperty(Label + key, out var item) ? item.GetString() : null;
        if (labels.ValueKind != JsonValueKind.Object || Value("contract") is not ("1" or "2") ||
            Value("base-id") is not null || Value("tfm") != framework ||
            Value("deps") is not { } path || !Regex.IsMatch(path, @"\A/app/[A-Za-z0-9_.-]+\.deps\.json\z"))
            throw InvalidHost("Choose an unprofiled .NET image with a matching image-profile contract and framework.");
        var versions = Value("versions");
        if (versions is not null && !Regex.IsMatch(versions, @"\A/app/[A-Za-z0-9_.-]+\.json\z"))
            throw InvalidHost("The versions label must name a JSON file in /app.");
        if (Value("contract") == "1") return (path, null, versions);
        var ids = Value("provided") ?? throw InvalidHost("Contract 2 requires an explicit provided label.");
        return (path, ids.Length == 0 ? [] : ids.Split(',', StringSplitOptions.TrimEntries), versions);
    }

    private static SortedDictionary<string, string> ReadProvided(TargetRecipe target, JsonElement dependencies, string[]? ids,
        IReadOnlySet<string> sharedProjects)
    {
        var selected = ids?.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (selected is not null && selected.Count != ids!.Length)
            throw InvalidHost("Duplicate package in the host declaration.");
        var shared = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in dependencies.GetProperty("libraries").EnumerateObject())
        {
            var parts = item.Name.Split('/');
            // The host's own projects have a package too when the product publishes them.
            if (item.Value.GetProperty("type").GetString() != "package" && !sharedProjects.Contains(parts[0])) continue;
            if (selected is not null && !selected.Contains(parts[0])) continue;
            ValidateId(parts[0], target);
            if (parts.Length != 2 || !NuGetVersion.TryParse(parts[1], out var version) ||
                !shared.TryAdd(parts[0], version.ToNormalizedString()))
                throw InvalidHost("Expected a single exact version for each provided package.");
        }
        if (selected is not null && selected.Count != shared.Count)
            throw InvalidHost("A provided package is missing from the host dependency file.");
        return shared;
    }

    private static BuildInputException InvalidHost(string message) => new(DistributionFailureCategory.Integrity, message);
}
