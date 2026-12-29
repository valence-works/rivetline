using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text;
using System.Text.RegularExpressions;

namespace ValenceWorks.Rivetline;

public sealed partial class DistributionBuilder : IDistributionBuilder, IDistributionPreparer
{
    private const int Version = 1;

    private readonly Action<string> deleteWorkspace;
    private readonly Action<string> deleteMarker;

    public DistributionBuilder() : this(path => Directory.Delete(path, recursive: true), File.Delete) { }

    internal DistributionBuilder(Action<string> deleteWorkspace, Action<string> deleteMarker)
    {
        this.deleteWorkspace = deleteWorkspace;
        this.deleteMarker = deleteMarker;
    }

    public async Task<DistributionBuildResult> BuildAsync(DistributionBuildRequest request, CancellationToken cancellationToken = default) =>
        (await RunAsync(request, prepareOnly: false, cancellationToken)).Build!;

    public async Task<DistributionPrepareResult> PrepareAsync(DistributionBuildRequest request, CancellationToken cancellationToken = default) =>
        (await RunAsync(request, prepareOnly: true, cancellationToken)).Preparation!;

    private sealed record Completion(DistributionBuildResult? Build = null, DistributionPrepareResult? Preparation = null);

    private async Task<Completion> RunAsync(DistributionBuildRequest request, bool prepareOnly, CancellationToken cancellationToken)
    {
        var state = new BuildState(request?.Progress);
        try
        {
            ArgumentNullException.ThrowIfNull(request);
            return await ExecuteAsync(request, prepareOnly, state, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw new DistributionBuildCancelledException(state.Failure(DistributionFailureCategory.Cancelled,
                "The distribution build was cancelled."), cancellationToken);
        }
        catch (BuildInputException error)
        {
            throw new DistributionBuildException(state.Failure(error.Category, error.Message));
        }
        catch (CommandFailure error)
        {
            var diagnostic = error.Diagnostic.Length == 0 ? "" : $" ({error.Diagnostic})";
            throw new DistributionBuildException(state.Failure(state.Category,
                $"The external tool failed with exit code {error.ExitCode}{diagnostic}.", error.ExitCode));
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or
            InvalidOperationException or System.Text.Json.JsonException or System.Xml.XmlException or
            System.ComponentModel.Win32Exception or KeyNotFoundException or FormatException or OverflowException)
        {
            throw new DistributionBuildException(state.Failure(state.Category, state.Diagnostic));
        }
    }

    private async Task<Completion> ExecuteAsync(DistributionBuildRequest request, bool prepareOnly, BuildState state, CancellationToken token)
    {
        state.Enter(DistributionBuildPhase.Inputs, DistributionFailureCategory.InvalidInput);
        token.ThrowIfCancellationRequested();
        if (prepareOnly && (request.Load || request.Tags is { Count: > 0 }))
            throw new BuildInputException(DistributionFailureCategory.InvalidInput, "Only build supports --load and --tag.");
        var recipePath = Path.GetFullPath(request.RecipePath);
        var output = Path.GetFullPath(request.OutputDirectory);
        var lockPath = request.LockPath is null ? Path.Combine(output, "distribution.lock.json") : Path.GetFullPath(request.LockPath);
        var recipeDirectory = Path.GetDirectoryName(recipePath)!;
        if (SamePath(recipePath, lockPath) || Within(recipePath, output) || SamePath(lockPath, output) ||
            (Within(lockPath, output) && (!SamePath(Path.GetDirectoryName(lockPath)!, output) ||
                ReservedOutputName(Path.GetFileName(lockPath), prepareOnly))))
            throw new BuildInputException(DistributionFailureCategory.InvalidInput, "Choose separate paths for the recipe, lock and build artifacts.");
        if (request.RequireLock && (request.LockPath is null || !File.Exists(lockPath)))
            throw new BuildInputException(DistributionFailureCategory.InvalidInput, "The locked build requires an existing distribution lock supplied explicitly.");
        if (request.LockPath is null && File.Exists(lockPath))
            throw new BuildInputException(DistributionFailureCategory.InvalidInput,
                "The default lock already exists. Supply it explicitly to replay into a new output directory.");

        var (recipe, recipeHash) = DistributionFiles.ReadSnapshot<DistributionRecipe>(await File.ReadAllBytesAsync(recipePath, token));
        var dynamicRevision = recipe.Source?.Revision == "git";
        if (dynamicRevision)
        {
            var revision = request.Revision ?? request.Source?.Revision ?? await Command.RunAsync("git", ["rev-parse", "--verify", "HEAD"],
                recipeDirectory, token, captureOutput: true);
            recipe = recipe with { Source = recipe.Source! with { Revision = revision } };
        }
        else if (request.Revision is not null && request.Revision != (recipe.Source ?? request.Source)?.Revision)
            throw new BuildInputException(DistributionFailureCategory.InvalidInput, "A pinned source revision cannot be overridden.");
        DistributionLock? known = null;
        string? knownHash = null;
        if (File.Exists(lockPath))
            (known, knownHash) = DistributionFiles.ReadSnapshot<DistributionLock>(await File.ReadAllBytesAsync(lockPath, token));
        // 1.1 accepted whitespace in HTTPS paths. Editing an existing recipe would break its byte-bound lock.
        ValidateRecipe(recipe, allowLegacyWhitespace: known?.RecipeSha256 == recipeHash);
        if (request.Source is { } checkout)
        {
            ValidateSource(checkout);
            if (recipe.Source is not null && recipe.Source != checkout)
                throw new BuildInputException(DistributionFailureCategory.InvalidInput, "The supplied checkout differs from the recipe's Git source.");
        }
        var sourceProvenance = recipe.Source ?? request.Source;
        var tags = DockerLoader.Tags(request, recipe, sourceProvenance?.Revision);
        if (recipe.ApplicationProfile is { } profile)
        {
            var plans = await DistributionFiles.ReadAsync<Profile>(Path.GetFullPath(profile, recipeDirectory), token);
            if (plans.Assembly is null || recipe.Targets.Any(t => t.Assembly != null ||
                !plans.Assembly.TryGetValue(t.Name, out var plan) || plan == null))
                throw new BuildInputException(DistributionFailureCategory.InvalidInput, "The application profile must define assembly for each target exactly once.");
            recipe = recipe with { Targets = recipe.Targets.Select(t => t with { Assembly = plans.Assembly[t.Name] }).ToArray() };
        }
        if (prepareOnly && recipe.Targets.Any(t => t.Assembly is null))
            throw new BuildInputException(DistributionFailureCategory.InvalidInput,
                "Prepare requires declarative assembly for every target, inline or in an application profile.");
        var lockRevision = dynamicRevision ? recipe.Source!.Revision : null;
        if (known is not null && (known.SchemaVersion != Version || known.RecipeSha256 != recipeHash || known.Revision != lockRevision ||
            known.Targets is null || !known.Targets.Select(item => item?.Name).SequenceEqual(recipe.Targets.Select(item => item.Name))))
            throw new BuildInputException(DistributionFailureCategory.Integrity, "The existing distribution lock does not match the recipe.");

        foreach (var target in recipe.Targets)
        {
            var directories = (target.PackageSources ?? []).Where(s => s is { Image: null }).Select(s => s.Directory);
            foreach (var source in directories.Append(target.Context).Append(target.BaseLayout).Append(target.PackageFeed).OfType<string>())
            {
                var path = Path.GetFullPath(source, recipeDirectory);
                if (Within(output, path) || Within(path, output) || Within(lockPath, path))
                    throw new BuildInputException(DistributionFailureCategory.InvalidInput,
                        "The lock and output must be outside the assembly input directories.");
            }
        }

        state.Enter(DistributionBuildPhase.Completion, DistributionFailureCategory.Output);
        Directory.CreateDirectory(output);
        var marker = Path.Combine(output, ".rivetline-building");
        var ownership = new FileStream(marker, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        var workspace = Path.Combine(output, ".work");
        var ownsWorkspace = false;
        var buildStarted = false;
        try
        {
            if (Directory.EnumerateFileSystemEntries(output).Any(entry => !SamePath(entry, marker) && !SamePath(entry, lockPath)))
                throw new BuildInputException(DistributionFailureCategory.InvalidInput, "Choose an empty output directory for each build.");
            Directory.CreateDirectory(workspace);
            ownsWorkspace = buildStarted = true;

            var planned = await PrepareAllAsync(recipe, known, recipeDirectory, workspace, state, token);
            var application = IdentifyApplication(recipe.Application, planned);
            if (request.Load && tags.Count < recipe.Targets.Count)
            {
                state.Enter(DistributionBuildPhase.Inputs, DistributionFailureCategory.InvalidInput);
                tags = DockerLoader.Tags(request, recipe, application.ContentSha256["sha256:".Length..]);
            }
            state.Enter(DistributionBuildPhase.Completion, DistributionFailureCategory.Output);
            var lockHash = knownHash ?? await DistributionFiles.WriteNewAsync(lockPath,
                new DistributionLock(Version, recipeHash, planned.Select(item => item.Lock).ToArray(), lockRevision), token);
            await VerifyInputsAsync();

            var builderVersion = typeof(DistributionBuilder).Assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
            if (prepareOnly)
            {
                var staging = Path.Combine(workspace, ".targets");
                var targets = planned.Select(target => StageFiles(target, staging, state, token)).ToArray();
                state.Enter(DistributionBuildPhase.Completion, DistributionFailureCategory.Output);
                await VerifyInputsAsync();
                Directory.Move(staging, Path.Combine(output, "targets"));
                var prepared = new DistributionPrepareReceipt(Version, builderVersion, recipeHash, lockHash,
                    sourceProvenance, targets, application);
                var path = Path.Combine(output, "prepare-receipt.json");
                await CommitAsync(path, prepared);
                return new Completion(Preparation: new DistributionPrepareResult(lockPath, path, prepared));
            }

            state.Enter(DistributionBuildPhase.Assembly, DistributionFailureCategory.Assembly);
            var toolchain = await ReadToolchainAsync(workspace, token);
            var receipts = new List<TargetBuildReceipt>();
            foreach (var target in planned)
                receipts.Add(await BuildTargetAsync(target, toolchain.Builder, state, token));

            if (request.Load)
            {
                foreach (var (target, receiptItem) in planned.Zip(receipts))
                {
                    state.Enter(DistributionBuildPhase.DockerImport, DistributionFailureCategory.Assembly, target.Recipe.Name);
                    await DockerLoader.LoadAsync(target.Workspace, receiptItem, tags[target.Recipe.Name], token);
                }
            }

            state.Enter(DistributionBuildPhase.Completion, DistributionFailureCategory.Output);
            await VerifyInputsAsync();
            foreach (var target in planned)
                File.Move(Path.Combine(target.Workspace, target.Recipe.Name + ".oci.tar"),
                    Path.Combine(output, target.Recipe.Name + ".oci.tar"));
            var receipt = new DistributionBuildReceipt(Version, builderVersion, recipeHash, lockHash, sourceProvenance, receipts, toolchain)
            {
                Application = application
            };
            var receiptPath = Path.Combine(output, "build-receipt.json");
            var result = new DistributionBuildResult(lockPath, receiptPath, receipt);
            await CommitAsync(receiptPath, receipt);
            return new Completion(Build: result);

            async Task CommitAsync<T>(string path, T success)
            {
                deleteWorkspace(workspace);
                ownsWorkspace = false;
                token.ThrowIfCancellationRequested();
                await DistributionFiles.WriteNewAsync(path, success, token);
            }

            async Task VerifyInputsAsync()
            {
                if (await DistributionFiles.HashAsync(lockPath, token) != lockHash ||
                    await DistributionFiles.HashAsync(recipePath, token) != recipeHash)
                    throw new BuildInputException(DistributionFailureCategory.Integrity, "The recipe or lock changed during the build.");
            }
        }
        catch
        {
            if (buildStarted)
                DistributionFiles.TryCleanup(() => File.WriteAllText(Path.Combine(output, "build-failed.txt"),
                    $"Build did not complete during {state.Phase}.\n"));
            if (ownsWorkspace)
                DistributionFiles.TryCleanup(() => deleteWorkspace(workspace));
            throw;
        }
        finally
        {
            // The marker is advisory after the atomic receipt rename. It cannot revoke success or mask a failure.
            DistributionFiles.TryCleanup(ownership.Dispose);
            DistributionFiles.TryCleanup(() => deleteMarker(marker));
        }
    }

    private static async Task<IReadOnlyList<PreparedTarget>> PrepareAllAsync(DistributionRecipe recipe, DistributionLock? locked,
        string recipeDirectory, string workspace, BuildState state, CancellationToken token)
    {
        var staged = new List<PreparedTarget>(recipe.Targets.Count);
        for (var index = 0; index < recipe.Targets.Count; index++)
        {
            var target = recipe.Targets[index];
            state.Enter(DistributionBuildPhase.Inputs, DistributionFailureCategory.InvalidInput, target.Name);
            var prior = locked?.Targets[index];
            if (prior is not null && (prior.Platform != target.Platform || prior.Packages is null))
                throw new InvalidOperationException($"Target '{target.Name}' differs from its distribution lock.");
            var directory = Directory.CreateDirectory(Path.Combine(workspace, target.Name)).FullName;
            var context = Path.Combine(directory, "context");
            var reference = prior?.BaseImage ?? target.BaseImage;
            var platformDigest = "";
            HostPackages? host = null;
            if (target.UseHostPackages)
            {
                if (target.Packages is not { Count: > 0 } || target.BaseLayout is not null ||
                    target.PackageInventory is not null || target.PackageSources is not null)
                    throw new BuildInputException(DistributionFailureCategory.InvalidInput,
                        "Host package resolution requires a registry base and NuGet package roots.");
                state.Enter(DistributionBuildPhase.BaseResolution, DistributionFailureCategory.Resolution, target.Name);
                (reference, platformDigest) = await ResolveBaseAsync(target, prior?.BaseImage, null, directory, token);
                host = await PackageInputs.ReadHostAsync(target, Repository(reference) + "@" + platformDigest, directory, token);
                if (prior is not null && (prior.ProvidedPackages is null || prior.ProvidedPackages.Count != host.Provided.Count ||
                    prior.ProvidedPackages.Any(p => !host.Provided.TryGetValue(p.Key, out var version) || p.Value != version)))
                    throw new BuildInputException(DistributionFailureCategory.Integrity, "The host packages differ from the lock.");
            }
            else if (prior?.ProvidedPackages is not null)
                throw new BuildInputException(DistributionFailureCategory.Integrity, "Unexpected host packages in the lock.");
            state.Enter(DistributionBuildPhase.PackageResolution, DistributionFailureCategory.Resolution, target.Name);
            var packageDirectory = Path.Combine(directory, "packages");
            var (packages, nugetLock) = await PackageInputs.PrepareAsync(target, prior, recipeDirectory, directory, packageDirectory, token, host?.Provided, host?.Matching);
            state.Enter(DistributionBuildPhase.Inputs, DistributionFailureCategory.InvalidInput, target.Name);
            var declared = target.Assembly is null ? null :
                await AssemblyContext.PrepareAsync(target, recipeDirectory, directory, packages, token);
            var input = declared?.Directory ?? Path.GetFullPath(target.Context, recipeDirectory);
            var contextHash = await DistributionFiles.SnapshotAsync(input, context, token);
            if (prior is not null && prior.ContextSha256 != contextHash)
                throw new BuildInputException(DistributionFailureCategory.Integrity, "The assembly context changed since the distribution was locked.");
            var dockerfilePath = Path.Combine(context, "Dockerfile");
            var dockerfile = await File.ReadAllTextAsync(dockerfilePath, token);
            if (FromInstruction().Matches(dockerfile).Count != 1 || !BaseInstruction().IsMatch(dockerfile) ||
                FrontendInstruction().IsMatch(dockerfile))
                throw new InvalidOperationException($"Target '{target.Name}' must use one FROM rivetline-base and Docker's bundled frontend.");
            var baseLayout = target.BaseLayout is null ? null : Path.GetFullPath(target.BaseLayout, recipeDirectory);
            staged.Add(new PreparedTarget(target, new TargetLock(target.Name, target.Platform,
                reference, contextHash, packages, nugetLock, host?.Provided), directory, baseLayout, platformDigest, declared));
        }

        // Ordinary targets need no base inspection until their inputs have been validated.
        for (var index = 0; index < staged.Count; index++)
        {
            var target = staged[index];
            if (target.Recipe.UseHostPackages) continue;
            state.Enter(DistributionBuildPhase.BaseResolution, target.BaseLayout is null
                ? DistributionFailureCategory.Resolution : DistributionFailureCategory.Integrity, target.Recipe.Name);
            var (reference, platformDigest) = await ResolveBaseAsync(target.Recipe, locked is null ? null : target.Lock.BaseImage,
                target.BaseLayout, target.Workspace, token);
            staged[index] = target with { Lock = target.Lock with { BaseImage = reference }, BasePlatformDigest = platformDigest };
        }
        return staged;
    }

    private static TargetPrepareReceipt StageFiles(PreparedTarget target, string staging, BuildState state, CancellationToken token)
    {
        var name = target.Recipe.Name;
        state.Enter(DistributionBuildPhase.Completion, DistributionFailureCategory.Output, name);
        var root = Directory.CreateDirectory(Path.Combine(staging, name)).FullName;
        foreach (var (source, destination) in target.Declared!.Files)
        {
            token.ThrowIfCancellationRequested();
            // The mapping already validated every component. Never materialize image symlinks on the host.
            var path = Path.Combine(root, destination[1..]);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (File.Exists(path) || Directory.Exists(path))
                throw new BuildInputException(DistributionFailureCategory.InvalidInput, "Prepared file destinations overlap.");
            File.Move(Path.Combine(target.Workspace, source), path);
        }
        return new TargetPrepareReceipt(name, target.Lock.Platform, target.Lock.BaseImage, target.BasePlatformDigest,
            $"targets/{name}", target.Lock.Packages);
    }

    private static async Task<(string Reference, string PlatformDigest)> ResolveBaseAsync(
        TargetRecipe recipe, string? lockedBase, string? layout, string workspace, CancellationToken token)
    {
        var requested = recipe.BaseImage;
        var requestedDigest = requested.Contains('@') ? requested.Split('@')[1] : null;
        var repository = Repository(requested);
        var reference = lockedBase ?? (requestedDigest is not null ? repository + "@" + requestedDigest : requested);
        if (!reference.Contains('@') && (lockedBase is not null || layout is not null))
            throw new BuildInputException(DistributionFailureCategory.Integrity, "The base image requires a lock-pinned SHA-256 digest.");
        if (reference.Contains('@'))
        {
            var pinned = reference.Split('@');
            if (pinned.Length != 2 || pinned[0] != repository || !OciImages.IsDigest(pinned[1]) ||
                (requestedDigest is not null && pinned[1] != requestedDigest))
                throw new BuildInputException(DistributionFailureCategory.Integrity, "The base digest differs from its recipe or lock.");
            if (layout is not null)
                return (reference, await OciImages.VerifyBaseAsync(layout, pinned[1], recipe.Platform, token));
        }

        var metadata = await Command.RunAsync("docker",
            ["buildx", "imagetools", "inspect", reference, "--format", "{{json .Manifest}}"],
            workspace, token, captureOutput: true);
        using var description = System.Text.Json.JsonDocument.Parse(metadata);
        var root = description.RootElement;
        var digest = ReadBaseDigest(root);
        if (reference.Contains('@') && reference != repository + "@" + digest)
            throw new BuildInputException(DistributionFailureCategory.Integrity, "The registry returned a different base digest.");
        var selected = root.TryGetProperty("manifests", out var children)
            ? ReadBaseDigest(children.EnumerateArray().Single(item => item.TryGetProperty("platform", out var platform) &&
                OciImages.MatchesPlatform(platform, recipe.Platform)))
            : digest;
        return (repository + "@" + digest, selected);
    }

    private static string ReadBaseDigest(System.Text.Json.JsonElement descriptor)
    {
        var digest = descriptor.GetProperty("digest").GetString();
        return digest is not null && OciImages.IsDigest(digest) ? digest :
            throw new BuildInputException(DistributionFailureCategory.Integrity, "The registry returned an invalid base digest.");
    }

    private static async Task<BuildToolchain> ReadToolchainAsync(string workspace, CancellationToken token)
    {
        var sdk = await Command.RunAsync("dotnet", ["--version"], workspace, token, captureOutput: true);
        var buildx = await Command.RunAsync("docker", ["buildx", "version"], workspace, token, captureOutput: true);
        var builder = await Command.RunAsync("docker", ["buildx", "inspect", "--bootstrap"], workspace, token, captureOutput: true);
        var name = BuilderName().Match(builder).Groups[1].Value;
        var versions = BuildKitVersion().Matches(builder).Select(match => match.Groups[1].Value)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var buildxVersion = ToolVersion().Match(buildx).Value;
        if (!ToolVersion().IsMatch(sdk) || ToolVersion().Match(sdk).Value != sdk ||
            name.Length == 0 || buildxVersion.Length == 0 || versions.Length == 0)
            throw new InvalidDataException("Unable to identify the effective build tools.");
        return new BuildToolchain(sdk, buildxVersion, name, versions);
    }

    private static async Task<TargetBuildReceipt> BuildTargetAsync(PreparedTarget target, string builder, BuildState state, CancellationToken token)
    {
        var name = target.Recipe.Name;
        state.Enter(DistributionBuildPhase.Assembly, DistributionFailureCategory.Assembly, name);
        var archive = name + ".oci.tar";
        var context = Path.Combine(target.Workspace, "context");
        var outputPath = Path.Combine(target.Workspace, archive);
        var selectedDockerfile = Path.Combine(target.Workspace, "Dockerfile");
        var arguments = new List<string>
        {
            "buildx", "build", "--builder", builder, "--platform", target.Recipe.Platform, "--pull=false", "--network", "none",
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
            originalDockerfile = BaseInstruction().Replace(originalDockerfile, "FROM " + Repository(target.Lock.BaseImage) + "@" + target.BasePlatformDigest);
        }

        await File.WriteAllTextAsync(selectedDockerfile, originalDockerfile, new UTF8Encoding(false), token);
        arguments.AddRange(["--file", "Dockerfile", "./context"]);
        await Command.RunAsync("docker", arguments, target.Workspace, token);
        state.Enter(DistributionBuildPhase.ArtifactVerification, DistributionFailureCategory.Integrity, name);
        var (manifest, config) = await OciImages.DescribeArchiveAsync(outputPath, target.Recipe.Platform, token);
        return new TargetBuildReceipt(name, target.Recipe.Platform, target.Lock.BaseImage, target.BasePlatformDigest, manifest, config,
            archive, await DistributionFiles.HashAsync(outputPath, token), target.Lock.Packages);
    }

    // Hash effective assembly inputs, independent of JSON formatting, Git metadata and build timestamps.
    private static ApplicationProvenance IdentifyApplication(ApplicationIdentity? identity, IReadOnlyList<PreparedTarget> planned)
    {
        var inputs = planned.OrderBy(t => t.Lock.Name, StringComparer.Ordinal).Select(t => new
        {
            t.Lock.Name, t.Lock.Platform, t.Lock.BaseImage, t.BasePlatformDigest, t.Lock.ContextSha256,
            Packages = t.Lock.Packages.OrderBy(p => p.Id, StringComparer.Ordinal)
        }).ToArray();
        var hash = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(inputs)));
        return new(identity?.Id ?? string.Join(".", inputs.Select(t => t.Name)),
            identity?.Version ?? "0.0.0+sha256." + hash[..12], "sha256:" + hash);
    }

    internal static void ValidateSource(SourceProvenance source, bool allowLegacyWhitespace = false)
    {
        if (string.IsNullOrEmpty(source.Repository) || (!allowLegacyWhitespace && source.Repository.Any(char.IsWhiteSpace)) ||
            !Uri.TryCreate(source.Repository, UriKind.Absolute, out var url) || url.Scheme != "https" ||
            url.UserInfo.Length != 0 || url.Query.Length != 0 || url.Fragment.Length != 0 ||
            !SourceRevision().IsMatch(source.Revision ?? ""))
            throw new InvalidOperationException("Use an HTTPS repository without credentials and a full Git commit.");
    }

    internal static void ValidateRecipe(DistributionRecipe recipe, bool allowLegacyWhitespace = false)
    {
        if (recipe.SchemaVersion != Version || recipe.Targets is not { Count: > 0 })
            throw new InvalidOperationException("Use a version 1 recipe with named targets.");
        if (recipe.Source is not null) ValidateSource(recipe.Source, allowLegacyWhitespace);
        if (recipe.Application is { } app && (app.Id is not { Length: > 0 and <= 128 } ||
            !Regex.IsMatch(app.Id, @"\A[A-Za-z0-9][A-Za-z0-9._-]*\z") ||
            app.Version is { } version && (version.Length > 128 || version.Any(char.IsWhiteSpace) ||
                !NuGet.Versioning.SemanticVersion.TryParse(version, out _))))
            throw new InvalidOperationException("Use a valid application ID and an optional semantic version.");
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

    private static bool ReservedOutputName(string name, bool prepareOnly) =>
        (prepareOnly && (name.Equals("targets", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("prepare-receipt.json", StringComparison.OrdinalIgnoreCase))) ||
        new[] { ".work", ".rivetline-building", "build-receipt.json", "build-failed.txt" }.Contains(name, StringComparer.OrdinalIgnoreCase) ||
        name.EndsWith(".oci.tar", StringComparison.OrdinalIgnoreCase);

    private static bool SamePath(string path, string other) => Path.GetRelativePath(path, other) == ".";
    // Existing application profiles contain additional Studio-specific sections.
    [System.Text.Json.Serialization.JsonUnmappedMemberHandling(System.Text.Json.Serialization.JsonUnmappedMemberHandling.Skip)]
    private sealed record Profile(Dictionary<string, AssemblyPlan> Assembly);
    private sealed record PreparedTarget(TargetRecipe Recipe, TargetLock Lock, string Workspace, string? BaseLayout,
        string BasePlatformDigest, AssemblyContext.DeclaredContext? Declared);

    private sealed class BuildState(IProgress<DistributionBuildProgress>? progress)
    {
        private string? target;
        internal DistributionBuildPhase Phase { get; private set; }
        internal DistributionFailureCategory Category { get; private set; }
        internal string Diagnostic => Phase switch
        {
            DistributionBuildPhase.Inputs => "The recipe, lock or assembly inputs are invalid or unreadable.",
            DistributionBuildPhase.PackageResolution => "The package inputs could not be resolved or verified.",
            DistributionBuildPhase.BaseResolution => "The pinned base image could not be resolved or verified.",
            DistributionBuildPhase.Assembly => "The OCI assembly or build tool configuration failed.",
            DistributionBuildPhase.DockerImport => "Docker import failed. Check Skopeo, Docker and the local tag.",
            DistributionBuildPhase.ArtifactVerification => "The exported OCI image is incomplete or inconsistent.",
            _ => "The output could not be written or finalized."
        };

        internal void Enter(DistributionBuildPhase phase, DistributionFailureCategory category, string? name = null)
        {
            Phase = phase;
            Category = category;
            target = name;
            progress?.Report(new DistributionBuildProgress(phase, name));
        }

        internal DistributionBuildFailure Failure(DistributionFailureCategory category, string diagnostic, int? exitCode = null) =>
            new(Phase, target, category, diagnostic, exitCode);
    }

    [GeneratedRegex(@"^Name:[ \t]+([a-zA-Z0-9._-]+)[ \t]*\r?$", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex BuilderName();

    [GeneratedRegex(@"^BuildKit version:[ \t]+(v?[0-9]+\.[0-9]+\.[0-9]+[a-zA-Z0-9.+-]*)[ \t]*\r?$",
        RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex BuildKitVersion();

    [GeneratedRegex(@"\bv?[0-9]+\.[0-9]+\.[0-9]+[a-zA-Z0-9.+-]*", RegexOptions.CultureInvariant)]
    private static partial Regex ToolVersion();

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
