using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using NuGet.Versioning;

namespace ValenceWorks.Rivetline;

internal static partial class PackageInputs
{
    internal static async Task<(IReadOnlyList<PackageArchive> Packages, JsonElement? NuGetLock)> PrepareAsync(
        TargetRecipe target, TargetLock? locked, string recipeDirectory, string workspace, string destination,
        CancellationToken token, IReadOnlyDictionary<string, string>? provided = null,
        IReadOnlyDictionary<string, string>? matching = null)
    {
        Directory.CreateDirectory(destination);
        var roots = target.Packages ?? new Dictionary<string, string?>();
        if (target.PackageSources is not null)
        {
            if (target.PackageInventory is not null || roots.Count != 0 || target.NuGetConfig is not null ||
                target.PackageFeed is not null || target.PackageSources.Count == 0 || locked?.NuGetLock is not null)
                throw new BuildInputException(DistributionFailureCategory.InvalidInput, "Use packageSources alone for a curated package set.");
            return (await PrepareSourcesAsync(target, locked, recipeDirectory, workspace, destination, token), null);
        }
        if (target.PackageInventory is not null)
        {
            if (target.PackageFeed is null || roots.Count != 0 || target.NuGetConfig is not null || locked?.NuGetLock is not null)
                throw new BuildInputException(DistributionFailureCategory.InvalidInput, $"Target '{target.Name}' needs an offline feed with its imported Nuplane inventory.");
            var inventory = await DistributionFiles.ReadAsync<NuplaneInventory>(
                Path.GetFullPath(target.PackageInventory, recipeDirectory), token, lenient: true);
            if (inventory.SchemaVersion != "2.0" || inventory.Packages is null ||
                inventory.Packages.Any(package => package is null || package.Hash is null))
                throw new BuildInputException(DistributionFailureCategory.InvalidInput, $"Target '{target.Name}' needs a Nuplane 2.0 package inventory.");
            var archives = Normalize(inventory.Packages.Select(package =>
                new PackageArchive(package.Id, package.Version, package.Hash.StartsWith("sha512:", StringComparison.Ordinal)
                    ? package.Hash[7..] : package.Hash)), target);
            if (locked is not null && !archives.SequenceEqual(locked.Packages))
                throw new BuildInputException(DistributionFailureCategory.Integrity, $"Target '{target.Name}' has a package inventory different from the distribution lock.");
            var feed = Path.GetFullPath(target.PackageFeed, recipeDirectory);
            await CopyLockedAsync(archives, Directory.EnumerateFiles(feed, "*.nupkg"), destination, target, token);
            return (archives, null);
        }

        if (roots.Count == 0)
        {
            if (locked is not null && (locked.Packages.Count != 0 || locked.NuGetLock is not null))
                throw new BuildInputException(DistributionFailureCategory.Integrity, $"Target '{target.Name}' has packages that are missing from the recipe.");
            return ([], null);
        }

        IReadOnlyList<PackageArchive> resolved;
        JsonElement nuGetLock;
        string archivesDirectory;
        try
        {
            (resolved, nuGetLock, archivesDirectory) = await RestoreAsync(target, locked, recipeDirectory, workspace, token, provided, matching);
        }
        catch (CommandFailure failure) when (RestoreIssues(workspace) is { Count: > 0 } issues)
        {
            throw new CommandFailure(failure.ExitCode,
                string.Join(", ", issues.Select(issue => $"{issue.Code} {issue.Id}").Distinct().Take(12)));
        }
        await CopyLockedAsync(resolved, Directory.EnumerateFiles(archivesDirectory, "*.nupkg", SearchOption.AllDirectories),
            destination, target, token);
        return (resolved, nuGetLock);
    }

    internal static async Task<(IReadOnlyList<PackageArchive> Packages, JsonElement NuGetLock, string ArchiveDirectory)> RestoreAsync(
        TargetRecipe target, TargetLock? locked, string recipeDirectory, string workspace, CancellationToken token,
        IReadOnlyDictionary<string, string>? provided = null, IReadOnlyDictionary<string, string>? matching = null)
    {
        var roots = target.Packages!;
        if (!Framework().IsMatch(target.TargetFramework ?? ""))
            throw new BuildInputException(DistributionFailureCategory.InvalidInput, $"Target '{target.Name}' has an invalid .NET target framework.");
        var pins = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, value) in roots)
        {
            ValidateId(id, target);
            var pin = value is null
                ? (target.AllowPrerelease ? "*-*" : "*")
                : $"[{ExactVersion(value, target).ToNormalizedString()}]";
            if (!pins.TryAdd(id, pin))
                throw new BuildInputException(DistributionFailureCategory.InvalidInput, $"Duplicate package ID '{id}' in '{target.Name}'.");
        }

        if (locked is not null && locked.NuGetLock is not { ValueKind: JsonValueKind.Object })
            throw new BuildInputException(DistributionFailureCategory.Integrity, $"Target '{target.Name}' is missing its NuGet restore lock.");

        var project = Path.Combine(workspace, "Restore.csproj");
        var packages = Path.Combine(workspace, "nuget");
        var lockPath = Path.Combine(workspace, "packages.lock.json");
        var config = Path.Combine(workspace, "NuGet.Config");
        if (target.NuGetConfig is not null && target.PackageFeed is not null)
            throw new BuildInputException(DistributionFailureCategory.InvalidInput, $"Target '{target.Name}' must choose a NuGet configuration or an offline package feed.");
        if (target.NuGetConfig is not null)
        {
            config = Path.GetFullPath(target.NuGetConfig, recipeDirectory);
        }
        else if (target.PackageFeed is not null)
        {
            var feed = Path.GetFullPath(target.PackageFeed, recipeDirectory);
            new XElement("configuration", new XElement("packageSources", new XElement("clear"),
                new XElement("add", new XAttribute("key", "offline"), new XAttribute("value", feed)))).Save(config);
        }
        else
        {
            throw new BuildInputException(DistributionFailureCategory.InvalidInput, $"Target '{target.Name}' must explicitly configure its NuGet sources.");
        }

        var properties = new XElement("PropertyGroup", new XElement("TargetFramework", target.TargetFramework),
            new XElement("RestorePackagesWithLockFile", "true"), new XElement("TreatWarningsAsErrors", "true"));
        // NuGet takes the lowest version that a dependency range allows. For a package that the host's publisher released
        // with it that would be an older one, without the fixes that belong to this host.
        var transitive = new Dictionary<string, string>(matching ?? new Dictionary<string, string>(), StringComparer.OrdinalIgnoreCase);
        foreach (var (id, version) in provided ?? new Dictionary<string, string>()) transitive[id] = version;
        foreach (var id in pins.Keys.Where(id => provided?.ContainsKey(id) != true)) transitive.Remove(id);
        var restore = new XElement("Project", new XAttribute("Sdk", "Microsoft.NET.Sdk"), properties);
        if (provided is not null)
        {
            // Pin only packages encountered in the graph. Do not turn host libraries into roots.
            var central = new XElement("Project", new XElement("PropertyGroup",
                new XElement("ManagePackageVersionsCentrally", true),
                new XElement("CentralPackageFloatingVersionsEnabled", true),
                new XElement("CentralPackageTransitivePinningEnabled", true)));
            var versions = new Dictionary<string, string>(transitive, StringComparer.OrdinalIgnoreCase);
            // A plain version is a minimum, so NuGet would replace a missing one by a newer one.
            foreach (var id in transitive.Keys.Where(id => !provided.ContainsKey(id))) versions[id] = $"[{transitive[id]}]";
            foreach (var (id, version) in pins)
            {
                if (provided.TryGetValue(id, out var supplied))
                {
                    if (roots[id] is { } exact && !VersionComparer.VersionRelease.Equals(
                        NuGetVersion.Parse(exact), NuGetVersion.Parse(supplied)))
                        throw InvalidHost($"The requested version of '{id}' conflicts with the base image.");
                    versions[id] = $"[{supplied}]";
                }
                else versions[id] = version;
            }
            central.Add(new XElement("ItemGroup", versions.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase)
                .Select(p => new XElement("PackageVersion", new XAttribute("Include", p.Key), new XAttribute("Version", p.Value)))));
            central.Save(Path.Combine(workspace, "Directory.Packages.props"));
        }
        restore.Add(new XElement("ItemGroup", pins.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase).Select(pair =>
            new XElement("PackageReference", new XAttribute("Include", pair.Key),
                provided is null ? new XAttribute("Version", pair.Value) : null))));
        restore.Save(project);

        var arguments = new List<string>
        {
            "restore", project, "--configfile", config, "--packages", packages, "--lock-file-path", lockPath,
            "--no-http-cache", "-p:RestoreFallbackFolders=", "-p:DisableImplicitNuGetFallbackFolder=true",
            "-p:ImportDirectoryBuildProps=false", "-p:ImportDirectoryBuildTargets=false",
            provided is null ? "-p:ImportDirectoryPackagesProps=false" : "-p:ImportDirectoryPackagesProps=true",
            "-p:ImportDirectorySolutionProps=false",
            // The packages load in another host. Its loader needs every dependency that a package names, and the SDK would
            // leave out the ones that its own copy of the shared framework supersedes.
            "-p:RestoreEnablePackagePruning=false",
            // A vulnerability published tomorrow must not stop the replay of today's lock. Scan the image instead.
            "-p:NuGetAudit=false"
        };
        if (locked?.NuGetLock is { } restoreLock)
        {
            await File.WriteAllTextAsync(lockPath, restoreLock.GetRawText(), token);
            arguments.Add("--locked-mode");
        }
        await Command.RunAsync("dotnet", arguments, workspace, token);

        using var assets = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(workspace, "obj", "project.assets.json"), token));
        // Central transitive pinning can silently override a dependency's upper bound.
        // Validate the selected framework's actual dependency edges as well as root pins.
        if (provided is not null)
        {
            foreach (var framework in assets.RootElement.GetProperty("targets").EnumerateObject())
            foreach (var library in framework.Value.EnumerateObject())
            {
                if (!library.Value.TryGetProperty("dependencies", out var dependencies)) continue;
                foreach (var dependency in dependencies.EnumerateObject())
                    if (transitive.TryGetValue(dependency.Name, out var supplied) &&
                        !VersionRange.Parse(dependency.Value.GetString()!).Satisfies(NuGetVersion.Parse(supplied)))
                        throw InvalidHost($"The base version of '{dependency.Name}' conflicts with '{library.Name}'.");
            }
        }
        var found = new List<PackageArchive>();
        foreach (var library in assets.RootElement.GetProperty("libraries").EnumerateObject())
        {
            if (library.Value.GetProperty("type").GetString() != "package")
                continue;
            var identity = library.Name.Split('/');
            var id = identity[0];
            var version = identity[1];
            ValidateId(id, target);
            ExactVersion(version, target);
            if (provided is not null && provided.TryGetValue(id, out var supplied))
            {
                if (!VersionComparer.VersionRelease.Equals(NuGetVersion.Parse(version), NuGetVersion.Parse(supplied)))
                    throw InvalidHost($"The resolved version of '{id}' conflicts with the base image.");
                if (!pins.ContainsKey(id)) continue;
            }
            var name = ArchiveName(id, version);
            var path = Path.Combine(packages, id.ToLowerInvariant(), version.ToLowerInvariant(), name);
            found.Add(new PackageArchive(id, version, await FileHashAsync(path, token)));
        }

        var resolved = Normalize(found, target);
        foreach (var (id, version) in roots)
        {
            var actual = resolved.SingleOrDefault(p => p.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
            if (actual is null || (version is not null && !VersionComparer.VersionRelease.Equals(
                    ExactVersion(version, target), ExactVersion(actual.Version, target))))
                throw new BuildInputException(DistributionFailureCategory.InvalidInput, $"NuGet did not resolve the requested package '{id}' in '{target.Name}'.");
        }
        if (locked is not null && !resolved.SequenceEqual(locked.Packages))
            throw new BuildInputException(DistributionFailureCategory.Integrity, $"Target '{target.Name}' has resolved package bytes different from its distribution lock.");
        using var document = JsonDocument.Parse(await File.ReadAllBytesAsync(lockPath, token));
        return (resolved, document.RootElement.Clone(), packages);
    }

    // Take package identities from NuGet's structured logs, never messages or URLs.
    internal static IReadOnlyList<(string Id, string Code)> RestoreIssues(string workspace)
    {
        var issues = new List<(string, string)>();
        try
        {
            using var assets = JsonDocument.Parse(File.ReadAllText(Path.Combine(workspace, "obj", "project.assets.json")));
            if (assets.RootElement.TryGetProperty("logs", out var logs))
                foreach (var log in logs.EnumerateArray())
                    if (log.TryGetProperty("libraryId", out var library) && library.GetString() is { } id &&
                        PackageId().IsMatch(id) && log.TryGetProperty("code", out var code))
                        issues.Add((id, code.GetString() ?? ""));
        }
        catch (Exception error) when (error is IOException or JsonException) { }
        return issues;
    }

    private static async Task CopyLockedAsync(IReadOnlyList<PackageArchive> selected, IEnumerable<string> files,
        string destination, TargetRecipe target, CancellationToken token)
    {
        var feed = files.ToLookup(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase);
        foreach (var package in selected)
        {
            var name = ArchiveName(package.Id, package.Version);
            var paths = feed[name].ToArray();
            token.ThrowIfCancellationRequested();
            if (paths.Length != 1)
                throw new BuildInputException(DistributionFailureCategory.Integrity, $"{(paths.Length == 0 ? "Missing" : "Ambiguous")} package '{package.Id} {package.Version}' for '{target.Name}'.");
            var staged = Path.Combine(destination, name);
            await DistributionFiles.CopyAsync(paths[0], staged, token);
            if (await FileHashAsync(staged, token) != package.Sha512)
                throw new BuildInputException(DistributionFailureCategory.Integrity, $"Archive hash changed for '{package.Id} {package.Version}' in '{target.Name}'.");
            CheckIdentity(staged, package, target);
        }

        await WriteNuplaneMetadataAsync(selected, target.Assembly?.NuplaneFeed ?? "baked", destination, token);
    }

    // These optional files are a convention for Nuplane hosts. The archive inventory belongs to the distribution.
    private static async Task WriteNuplaneMetadataAsync(IReadOnlyList<PackageArchive> selected,
        string feed, string destination, CancellationToken token)
    {
        var timestamp = DateTimeOffset.UnixEpoch;
        await DistributionFiles.WriteAsync(Path.Combine(destination, "nuplane.lock.json"), new
        {
            schemaVersion = "2.0", generatedAt = timestamp,
            packages = selected.Select(package => new
            {
                package.Id, package.Version, feed, hash = "sha512:" + package.Sha512, timestamp
            })
        }, token);
        await DistributionFiles.WriteAsync(Path.Combine(destination, "profile-desired.json"), new
        {
            schemaVersion = "1.0", generatedAtUtc = timestamp,
            packages = selected.Select(package => new { package.Id, package.Version, sourceHint = feed })
        }, token);
    }

    private static void CheckIdentity(string path, PackageArchive package, TargetRecipe target)
    {
        var (id, version) = ReadIdentity(path);
        if (!package.Id.Equals(id, StringComparison.OrdinalIgnoreCase) || version is null ||
            !VersionComparer.VersionRelease.Equals(ExactVersion(package.Version, target), ExactVersion(version, target)))
            throw new BuildInputException(DistributionFailureCategory.Integrity, $"Archive identity differs from '{package.Id} {package.Version}' in '{target.Name}'.");
    }

    private static (string Id, string Version) ReadIdentity(string path)
    {
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("A package cannot be a symbolic link.");
        using var archive = ZipFile.OpenRead(path);
        var entry = archive.Entries.SingleOrDefault(item =>
            !item.FullName.Contains('/') && item.Name.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase));
        if (entry is null || entry.Length > 2 * 1024 * 1024)
            throw new BuildInputException(DistributionFailureCategory.Integrity, "Expected one valid NuGet manifest.");
        using var stream = entry.Open();
        var metadata = XDocument.Load(stream).Root?.Elements().SingleOrDefault(node => node.Name.LocalName == "metadata");
        var id = metadata?.Elements().SingleOrDefault(node => node.Name.LocalName == "id")?.Value;
        var version = metadata?.Elements().SingleOrDefault(node => node.Name.LocalName == "version")?.Value;
        return (id ?? throw InvalidSource(), version ?? throw InvalidSource());
    }

    private static PackageArchive[] Normalize(IEnumerable<PackageArchive> packages, TargetRecipe target)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return packages.Select(package =>
        {
            ValidateId(package.Id, target);
            var version = ExactVersion(package.Version, target).ToNormalizedString();
            Span<byte> digest = stackalloc byte[64];
            if (!ids.Add(package.Id) ||
                !Convert.TryFromBase64String(package.Sha512, digest, out var length) || length != digest.Length)
                throw new BuildInputException(DistributionFailureCategory.InvalidInput, $"Duplicate package identity or invalid SHA-512 for '{package.Id}' in '{target.Name}'.");
            return new PackageArchive(package.Id, version, Convert.ToBase64String(digest));
        }).OrderBy(package => package.Id, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static void ValidateId(string id, TargetRecipe target)
    {
        if (string.IsNullOrEmpty(id) || !PackageId().IsMatch(id))
            throw new BuildInputException(DistributionFailureCategory.InvalidInput, $"Target '{target.Name}' contains an invalid NuGet package ID.");
    }

    private static NuGetVersion ExactVersion(string value, TargetRecipe target)
    {
        if (!NuGetVersion.TryParse(value, out var version) || (version.IsPrerelease && !target.AllowPrerelease))
            throw new BuildInputException(DistributionFailureCategory.InvalidInput, $"Target '{target.Name}' requires exact NuGet versions and explicit permission for prereleases.");
        return version;
    }

    private static async Task<string> FileHashAsync(string path, CancellationToken token)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToBase64String(await SHA512.HashDataAsync(stream, token));
    }

    private static string ArchiveName(string id, string version) => $"{id}.{version}.nupkg".ToLowerInvariant();
    private sealed record NuplaneInventory(string SchemaVersion, IReadOnlyList<NuplanePackage> Packages);
    private sealed record NuplanePackage(string Id, string Version, string Hash);

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9._-]{0,99}\z", RegexOptions.CultureInvariant)]
    private static partial Regex PackageId();
    [GeneratedRegex(@"\Anet[0-9]+\.[0-9]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex Framework();
}
