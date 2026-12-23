using System.Text.Json;
using System.Text.RegularExpressions;
using NuGet.Versioning;

namespace ValenceWorks.Rivetline;

internal static partial class PackageInputs
{
    private const string Label = "io.valenceworks.image-profile.";

    // Read the same platform manifest that BuildKit will use. Never execute the base.
    internal static async Task<SortedDictionary<string, string>> ReadHostAsync(
        TargetRecipe target, string reference, string workspace, CancellationToken token)
    {
        await Command.RunAsync("docker", ["pull", "--platform", target.Platform, reference], workspace, token);
        var metadata = await Command.RunAsync("docker", ["image", "inspect", "--format",
            DockerLoader.PlatformFormat(target.Platform) + " {{json .Config.Labels}}", reference], workspace, token, true);
        if (!metadata.StartsWith(target.Platform + " ", StringComparison.Ordinal))
            throw InvalidHost("The base does not match the requested platform.");
        using var labels = JsonDocument.Parse(metadata[(target.Platform.Length + 1)..]);
        var (path, provided) = ReadLabels(labels.RootElement, target.TargetFramework);
        var name = "rivetline-base-" + Guid.NewGuid().ToString("N");
        try
        {
            await Command.RunAsync("docker", ["create", "--pull", "never", "--platform", target.Platform,
                "--name", name, reference], workspace, token);
            var file = Path.Combine(workspace, "host.deps.json");
            await Command.RunAsync("docker", ["cp", $"{name}:{path}", file], workspace, token);
            if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                throw InvalidHost("The host dependency file must be a regular file.");
            await using var stream = File.OpenRead(file);
            using var deps = await JsonDocument.ParseAsync(stream, cancellationToken: token);
            return ReadProvided(target, deps.RootElement, provided);
        }
        finally
        {
            await RemoveContainerAsync(name, workspace);
        }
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

    internal static (string Path, string[]? Provided) ReadLabels(JsonElement labels, string framework)
    {
        string? Value(string key) => labels.TryGetProperty(Label + key, out var item) ? item.GetString() : null;
        if (labels.ValueKind != JsonValueKind.Object || Value("contract") is not ("1" or "2") ||
            Value("base-id") is not null || Value("tfm") != framework ||
            Value("deps") is not { } path || !Regex.IsMatch(path, @"\A/app/[A-Za-z0-9_.-]+\.deps\.json\z"))
            throw InvalidHost("Choose an unprofiled .NET image with a matching image-profile contract and framework.");
        if (Value("contract") == "1") return (path, null);
        var ids = Value("provided") ?? throw InvalidHost("Contract 2 requires an explicit provided label.");
        return (path, ids.Length == 0 ? [] : ids.Split(',', StringSplitOptions.TrimEntries));
    }

    internal static SortedDictionary<string, string> ReadProvided(TargetRecipe target, JsonElement dependencies, string[]? ids)
    {
        var selected = ids?.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (selected is not null && selected.Count != ids!.Length)
            throw InvalidHost("Duplicate package in the host declaration.");
        var shared = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in dependencies.GetProperty("libraries").EnumerateObject())
        {
            if (item.Value.GetProperty("type").GetString() != "package") continue;
            var parts = item.Name.Split('/');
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
