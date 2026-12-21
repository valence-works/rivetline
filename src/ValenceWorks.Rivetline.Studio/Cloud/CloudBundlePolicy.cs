using System.Text.RegularExpressions;

namespace ValenceWorks.Rivetline.Studio;

internal sealed partial class Workspace
{
    internal const long MaxCloudBundleBytes = 256L * 1024 * 1024;

    // Apply this before any planning, including on imports. Archive hashes establish integrity,
    // not trust. Only the exact, copy-only Designer convention may reach hosted assembly.
    private void ValidateCloudBundle(string stage, ApplicationBundle manifest)
    {
        const string message = "Cloud accepts Designer bundles with approved Linux AMD64 hosts and generated build files only.";
        RequireNewVersion(manifest.Id, manifest.Version);
        var folder = Path.Combine(stage, "profile");
        var profile = ApplicationProfile.Load(folder) ?? throw new ArgumentException(message);
        var recipe = DistributionFiles.ReadSnapshot<DistributionRecipe>(File.ReadAllBytes(Path.Combine(folder, "recipe.json"))).Model;
        CheckHostedProfile(recipe, profile);
        if (Directory.Exists(Path.Combine(stage, "pairs")) || profile.PrimaryTarget is null ||
            recipe.Targets.Count > 16 || recipe.Application?.Id != manifest.Id || recipe.Application.Version != manifest.Version)
            throw new ArgumentException(message);
        var declarations = new HashSet<string>(StringComparer.Ordinal)
        {
            "application.json", "catalog.json", "mappings.json", "inventory.json", "preset.json", "recipe.json",
            profile.Baseline + ".json", profile.Reference + ".json"
        };
        var allowed = declarations.Select(file => "profile/" + file).ToHashSet(StringComparer.Ordinal);
        foreach (var target in recipe.Targets)
        {
            var id = target.Name;
            if (!Regex.IsMatch(id, @"\A[a-z0-9][a-z0-9_-]{0,62}\z") || id is "archives" or "composition" or "bases" or "cli" or "pairs" ||
                target.Context != id || !target.PackageFeed!.StartsWith($"archives/{id}/", StringComparison.Ordinal))
                throw new ArgumentException(message);
            var options = id == profile.Primary ? profile.PrimaryTarget : profile.AdditionalTargets?.GetValueOrDefault(id);
            if (options is null) throw new ArgumentException(message);
            var feed = ApplicationProfile.Relative(target.PackageFeed);
            var source = feed[($"archives/{id}/").Length..];
            var directory = Path.GetDirectoryName(source)!;
            var packages = Path.GetFileName(source);
            var inventory = $"{directory}/nuplane.lock.json";
            if (target.PackageInventory != $"{id}/{inventory}") throw new ArgumentException(message);
            var context = Path.Combine(folder, id);
            var files = Directory.EnumerateFiles(context, "*", SearchOption.AllDirectories)
                .Select(p => Path.GetRelativePath(context, p).Replace('\\', '/')).ToHashSet(StringComparer.Ordinal);
            if (!files.SetEquals(["Dockerfile", "shells.json", inventory, $"{directory}/{options.DesiredFile}"]))
                throw new ArgumentException(message);
            foreach (var file in files) allowed.Add($"profile/{id}/{file}");
            var prefix = $"profile/{feed}/";
            foreach (var file in manifest.Files.Where(f => f.Path.StartsWith(prefix, StringComparison.Ordinal)))
            {
                if (!file.Path.EndsWith(".nupkg", StringComparison.OrdinalIgnoreCase) || file.Path[prefix.Length..].Contains('/'))
                    throw new ArgumentException(message);
                allowed.Add(file.Path);
            }
            var dockerfile = File.ReadAllText(Path.Combine(context, "Dockerfile"));
            var shell = Regex.Match(dockerfile, @"(?m)^COPY shells\.json /([A-Za-z0-9._/-]+)/shells\.json$").Groups[1].Value;
            var host = new DesignedHost(id, profile.Targets[id], target.BaseImage, options, directory, shell, [], Guid.Empty, [], PackageFolder: packages);
            CheckHosts([host], id, target.Platform, profile.Manifest, null);
            if (dockerfile != HostDockerfile(directory, packages, options.DesiredFile, shell))
                throw new ArgumentException(message);
        }
        if (!allowed.SetEquals(manifest.Files.Select(file => file.Path))) throw new ArgumentException(message);
    }
}
