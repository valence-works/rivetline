using System.Text.Json;
using System.Text.Json.Serialization;

namespace ValenceWorks.Rivetline;

/// <summary>Builds every image in a distribution with one recipe and one lock.</summary>
public interface IDistributionBuilder
{
    Task<DistributionBuildResult> BuildAsync(DistributionBuildRequest request, CancellationToken cancellationToken = default);
}

public sealed record DistributionBuildRequest(string RecipePath, string OutputDirectory, string? LockPath = null, bool RequireLock = false,
    IProgress<DistributionBuildProgress>? Progress = null)
{
    /// <summary>Optional checkout recorded by the caller without modifying a locked recipe.</summary>
    public SourceProvenance? Source { get; init; }
}
public sealed record DistributionBuildResult(string LockPath, string ReceiptPath, DistributionBuildReceipt Receipt);
public sealed record DistributionBuildReceipt(
    int SchemaVersion,
    string BuilderVersion,
    string RecipeSha256,
    string LockSha256,
    SourceProvenance? Source,
    IReadOnlyList<TargetBuildReceipt> Targets,
    BuildToolchain Toolchain)
{
    /// <summary>Present on new builds. Older receipt files may omit this field.</summary>
    public ApplicationProvenance? Application { get; init; }
}
public sealed record TargetBuildReceipt(
    string Name,
    string Platform,
    string BaseImage,
    string BasePlatformDigest,
    string ImageManifestDigest,
    string ConfigDigest,
    string Archive,
    string ArchiveSha256,
    IReadOnlyList<PackageArchive> Packages);
public sealed record ApplicationProvenance(string Id, string Version, string ContentSha256);
public sealed record SourceProvenance(string Repository, string Revision);
public sealed record PackageArchive(string Id, string Version, string Sha512);

internal sealed record ApplicationIdentity(string Id, string? Version = null);
internal sealed record DistributionRecipe(int SchemaVersion,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SourceProvenance? Source,
    IReadOnlyList<TargetRecipe> Targets,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ApplicationIdentity? Application = null);
internal sealed record TargetRecipe(
    string Name,
    string Platform,
    string BaseImage,
    string Context,
    string? BaseLayout = null,
    Dictionary<string, string?>? Packages = null,
    bool AllowPrerelease = false,
    string? NuGetConfig = null,
    string? PackageFeed = null,
    string? PackageInventory = null,
    string TargetFramework = "net10.0");
internal sealed record DistributionLock(int SchemaVersion, string RecipeSha256, IReadOnlyList<TargetLock> Targets);
internal sealed record TargetLock(
    string Name,
    string Platform,
    string BaseImage,
    string ContextSha256,
    IReadOnlyList<PackageArchive> Packages,
    JsonElement? NuGetLock);
