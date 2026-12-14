using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;

namespace ValenceWorks.Rivetline;

public sealed partial class DistributionBuilder : IDistributionBuilder
{
    private const int Version = 1;

    public async Task<DistributionBuildResult> BuildAsync(DistributionBuildRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var token = cancellationToken;
        var recipePath = Path.GetFullPath(request.RecipePath);
        var lockPath = Path.GetFullPath(request.LockPath);
        var output = Path.GetFullPath(request.OutputDirectory);
        var recipeDirectory = Path.GetDirectoryName(recipePath)!;
        if (SamePath(recipePath, lockPath) || Within(recipePath, output) || Within(lockPath, output))
            throw new ArgumentException("Choose separate paths for the recipe, lock and build output.");
        if (request.RequireLock && !File.Exists(lockPath))
            throw new InvalidOperationException("The locked build requires an existing distribution lock.");

        var (recipe, recipeHash) = DistributionFiles.ReadSnapshot<DistributionRecipe>(await File.ReadAllBytesAsync(recipePath, token));
        ValidateRecipe(recipe);
        DistributionLock? known = null;
        string? knownHash = null;
        if (File.Exists(lockPath))
            (known, knownHash) = DistributionFiles.ReadSnapshot<DistributionLock>(await File.ReadAllBytesAsync(lockPath, token));
        if (known is not null && (known.SchemaVersion != Version || known.RecipeSha256 != recipeHash ||
            known.Targets is null || !known.Targets.Select(item => item.Name).SequenceEqual(recipe.Targets.Select(item => item.Name))))
            throw new InvalidOperationException("The existing distribution lock does not match the recipe.");

        foreach (var target in recipe.Targets)
        {
            foreach (var source in new[] { target.Context, target.BaseLayout, target.PackageFeed }.OfType<string>())
            {
                var path = Path.GetFullPath(source, recipeDirectory);
                if (Within(output, path) || Within(path, output) || Within(lockPath, path))
                    throw new ArgumentException($"The lock and output must be outside the input directories for '{target.Name}'.");
            }
        }

        Directory.CreateDirectory(output);
        var marker = Path.Combine(output, ".rivetline-building");
        var ownership = new FileStream(marker, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            if (Directory.EnumerateFileSystemEntries(output).Any(entry => !SamePath(entry, marker)))
                throw new InvalidOperationException("Choose an empty output directory for each distribution build.");

            var workspace = Path.Combine(output, ".work");
            Directory.CreateDirectory(workspace);
            var phase = "preflight";
            try
            {
                var planned = await PrepareAllAsync(recipe, known, recipeDirectory, workspace, token);
                if (known is null)
                {
                    var written = new DistributionLock(Version, recipeHash, planned.Select(item => item.Lock).ToArray());
                    await DistributionFiles.WriteNewAsync(lockPath, written, token);
                }
                var lockHash = knownHash ?? await DistributionFiles.HashAsync(lockPath, token);
                if (await DistributionFiles.HashAsync(lockPath, token) != lockHash ||
                    await DistributionFiles.HashAsync(recipePath, token) != recipeHash)
                    throw new InvalidOperationException("The recipe or lock changed during preflight.");

                var receipts = new List<TargetBuildReceipt>();
                foreach (var target in planned)
                {
                    phase = "assembling " + target.Recipe.Name;
                    receipts.Add(await BuildTargetAsync(target, token));
                }

                phase = "writing the distribution receipt";
                if (await DistributionFiles.HashAsync(lockPath, token) != lockHash ||
                    await DistributionFiles.HashAsync(recipePath, token) != recipeHash)
                    throw new InvalidOperationException("The recipe or lock changed during assembly.");
                foreach (var target in planned)
                    File.Move(Path.Combine(target.Workspace, target.Recipe.Name + ".oci.tar"),
                        Path.Combine(output, target.Recipe.Name + ".oci.tar"));
                var builderVersion = typeof(DistributionBuilder).Assembly
                    .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
                var receipt = new DistributionBuildReceipt(Version, builderVersion, recipeHash, lockHash, recipe.Source, receipts);
                var receiptPath = Path.Combine(output, "build-receipt.json");
                await DistributionFiles.WriteNewAsync(receiptPath, receipt, token);
                return new DistributionBuildResult(receiptPath, receipt);
            }
            catch
            {
                try { await File.WriteAllTextAsync(Path.Combine(output, "build-failed.txt"), $"Build did not complete during {phase}.\n"); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
                throw;
            }
            finally
            {
                Directory.Delete(workspace, recursive: true);
            }
        }
        finally
        {
            ownership.Dispose();
            File.Delete(marker);
        }
    }

    private static async Task<IReadOnlyList<PreparedTarget>> PrepareAllAsync(DistributionRecipe recipe, DistributionLock? locked,
        string recipeDirectory, string workspace, CancellationToken token)
    {
        var staged = new List<PreparedTarget>(recipe.Targets.Count);
        for (var index = 0; index < recipe.Targets.Count; index++)
        {
            var target = recipe.Targets[index];
            var prior = locked?.Targets[index];
            if (prior is not null && (prior.Platform != target.Platform || prior.Packages is null))
                throw new InvalidOperationException($"Target '{target.Name}' differs from its distribution lock.");
            var directory = Directory.CreateDirectory(Path.Combine(workspace, target.Name)).FullName;
            var context = Path.Combine(directory, "context");
            var contextHash = await DistributionFiles.SnapshotAsync(Path.GetFullPath(target.Context, recipeDirectory), context, token);
            if (prior is not null && prior.ContextSha256 != contextHash)
                throw new InvalidOperationException($"Assembly context changed for '{target.Name}'.");
            var dockerfilePath = Path.Combine(context, "Dockerfile");
            var dockerfile = await File.ReadAllTextAsync(dockerfilePath, token);
            if (FromInstruction().Matches(dockerfile).Count != 1 || !BaseInstruction().IsMatch(dockerfile) ||
                FrontendInstruction().IsMatch(dockerfile))
                throw new InvalidOperationException($"Target '{target.Name}' must use one FROM rivetline-base and Docker's bundled frontend.");
            var packageDirectory = Path.Combine(directory, "packages");
            var (packages, nugetLock) = await PackageInputs.PrepareAsync(target, prior, recipeDirectory, directory, packageDirectory, token);
            var baseLayout = target.BaseLayout is null ? null : Path.GetFullPath(target.BaseLayout, recipeDirectory);
            staged.Add(new PreparedTarget(target, new TargetLock(target.Name, target.Platform,
                prior?.BaseImage ?? target.BaseImage, contextHash, packages, nugetLock), directory, baseLayout));
        }

        // Every target's package bytes and context are validated before invoking Docker.
        for (var index = 0; index < staged.Count; index++)
        {
            var target = staged[index];
            var reference = await ResolveBaseAsync(target, locked is not null, token);
            staged[index] = target with { Lock = target.Lock with { BaseImage = reference } };
        }
        return staged;
    }

    private static async Task<string> ResolveBaseAsync(PreparedTarget target, bool hasLock, CancellationToken token)
    {
        var requested = target.Recipe.BaseImage;
        var requestedDigest = requested.Contains('@') ? requested.Split('@')[1] : null;
        var repository = Repository(requested);
        var reference = !hasLock && requestedDigest is not null ? repository + "@" + requestedDigest : target.Lock.BaseImage;
        if (!reference.Contains('@'))
        {
            if (hasLock || target.BaseLayout is not null)
                throw new InvalidOperationException($"Target '{target.Recipe.Name}' requires a SHA-256 base digest.");
            var digest = await Command.RunAsync("docker", ["buildx", "imagetools", "inspect", requested, "--format", "{{.Manifest.Digest}}"],
                target.Workspace, $"Base resolution for '{target.Recipe.Name}'", token);
            reference = repository + "@" + digest;
        }

        var pinned = reference.Split('@');
        if (pinned.Length != 2 || pinned[0] != repository || !OciImages.IsDigest(pinned[1]) ||
            (requestedDigest is not null && pinned[1] != requestedDigest))
            throw new InvalidOperationException($"Target '{target.Recipe.Name}' has a base digest different from its recipe or lock.");
        if (target.BaseLayout is not null)
            await OciImages.VerifyBaseAsync(target.BaseLayout, pinned[1], target.Recipe.Platform, token);
        return pinned[0] + "@" + pinned[1];
    }

    private static async Task<TargetBuildReceipt> BuildTargetAsync(PreparedTarget target, CancellationToken token)
    {
        var name = target.Recipe.Name;
        var archive = name + ".oci.tar";
        var context = Path.Combine(target.Workspace, "context");
        var outputPath = Path.Combine(target.Workspace, archive);
        var selectedDockerfile = Path.Combine(target.Workspace, "Dockerfile");
        var arguments = new List<string>
        {
            "buildx", "build", "--platform", target.Recipe.Platform, "--pull=false", "--network", "none",
            "--provenance=false", "--sbom=false", "--progress=plain", "--output", $"type=oci,dest={archive}",
            "--label", "org.opencontainers.image.base.name=" + target.Lock.BaseImage,
            "--build-context", "rivetline-packages=./packages"
        };
        var originalDockerfile = await File.ReadAllTextAsync(Path.Combine(context, "Dockerfile"), token);
        if (target.BaseLayout is not null)
        {
            if (target.BaseLayout.Contains('@') || target.BaseLayout.Contains(','))
                throw new ArgumentException("Choose an OCI layout path without '@' or ','.");
            var digest = target.Lock.BaseImage.Split('@')[1];
            arguments.AddRange(["--build-context", $"rivetline-base=oci-layout://{target.BaseLayout}@{digest}"]);
        }
        else
        {
            originalDockerfile = BaseInstruction().Replace(originalDockerfile, "FROM " + target.Lock.BaseImage);
        }

        await File.WriteAllTextAsync(selectedDockerfile, originalDockerfile, new UTF8Encoding(false), token);
        arguments.AddRange(["--file", "Dockerfile", "./context"]);
        await Command.RunAsync("docker", arguments, target.Workspace, $"OCI assembly for '{name}'", token);
        var (manifest, config) = await OciImages.DescribeArchiveAsync(outputPath, target.Recipe.Platform, token);
        return new TargetBuildReceipt(name, target.Recipe.Platform, target.Lock.BaseImage, manifest, config,
            archive, await DistributionFiles.HashAsync(outputPath, token), target.Lock.Packages);
    }

    private static void ValidateRecipe(DistributionRecipe recipe)
    {
        if (recipe.SchemaVersion != Version || recipe.Source is null ||
            !Uri.TryCreate(recipe.Source.Repository, UriKind.Absolute, out var source) || source.Scheme != "https" ||
            source.UserInfo.Length != 0 || source.Query.Length != 0 || source.Fragment.Length != 0 ||
            !SourceRevision().IsMatch(recipe.Source.Revision ?? "") || recipe.Targets is not { Count: > 0 })
            throw new InvalidOperationException("Use a version 1 recipe with named targets and HTTPS source provenance pinned to a Git commit.");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var target in recipe.Targets)
        {
            if (target is null || !TargetName().IsMatch(target.Name ?? "") || !names.Add(target.Name!) ||
                !Platform().IsMatch(target.Platform ?? "") || !ImageReference().IsMatch(target.BaseImage ?? "") ||
                string.IsNullOrWhiteSpace(target.Context))
                throw new InvalidOperationException("Each target needs a unique lowercase name, Linux platform, base image and assembly context.");
        }
    }

    private static string Repository(string reference)
    {
        var digest = reference.IndexOf('@');
        var name = digest >= 0 ? reference[..digest] : reference;
        var tag = name.LastIndexOf(':');
        return tag > name.LastIndexOf('/') ? name[..tag] : name;
    }

    private static bool Within(string path, string directory)
    {
        var relative = Path.GetRelativePath(directory, path);
        return relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
            !Path.IsPathRooted(relative);
    }

    private static bool SamePath(string path, string other) => Path.GetRelativePath(path, other) == ".";
    private sealed record PreparedTarget(TargetRecipe Recipe, TargetLock Lock, string Workspace, string? BaseLayout);

    [GeneratedRegex(@"\A[a-z0-9][a-z0-9_-]{0,62}\z", RegexOptions.CultureInvariant)]
    private static partial Regex TargetName();

    [GeneratedRegex(@"\Alinux/[a-z0-9]+(?:/[a-z0-9]+)?\z", RegexOptions.CultureInvariant)]
    private static partial Regex Platform();

    [GeneratedRegex(@"\A[a-z0-9][a-z0-9._:/-]*(?::[A-Za-z0-9_.-]+)?(?:@sha256:[0-9a-f]{64})?\z", RegexOptions.CultureInvariant)]
    private static partial Regex ImageReference();

    [GeneratedRegex(@"\A[0-9a-f]{40}(?:[0-9a-f]{24})?\z", RegexOptions.CultureInvariant)]
    private static partial Regex SourceRevision();

    [GeneratedRegex(@"^[ \t]*FROM\b", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex FromInstruction();

    [GeneratedRegex(@"^[ \t]*FROM[ \t]+rivetline-base[ \t]*\r?$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex BaseInstruction();

    [GeneratedRegex(@"^\s*#\s*syntax\s*=", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex FrontendInstruction();
}
