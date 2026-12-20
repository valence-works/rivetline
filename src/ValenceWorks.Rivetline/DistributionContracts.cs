using System.Text.Json;

namespace ValenceWorks.Rivetline;

/// <summary>Builds every image in a distribution with one recipe and one lock.</summary>
public interface IDistributionBuilder
{
    Task<DistributionBuildResult> BuildAsync(DistributionBuildRequest request, CancellationToken cancellationToken = default);
}

public sealed record DistributionBuildRequest(string RecipePath, string OutputDirectory, string? LockPath = null, bool RequireLock = false,
    IProgress<DistributionBuildProgress>? Progress = null)
{
    public string? Revision { get; init; }
    public bool Load { get; init; }
    public IReadOnlyDictionary<string, string>? Tags { get; init; }
}
public sealed record DistributionBuildResult(string LockPath, string ReceiptPath, DistributionBuildReceipt Receipt);
public sealed record DistributionBuildReceipt(
    int SchemaVersion,
    string BuilderVersion,
    string RecipeSha256,
    string LockSha256,
    SourceProvenance Source,
    IReadOnlyList<TargetBuildReceipt> Targets,
    BuildToolchain Toolchain);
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
public sealed record SourceProvenance(string Repository, string Revision);
public sealed record PackageArchive(string Id, string Version, string Sha512);

internal sealed record DistributionRecipe(int SchemaVersion, SourceProvenance Source, IReadOnlyList<TargetRecipe> Targets, string? ApplicationProfile = null);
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
    string TargetFramework = "net10.0",
    IReadOnlyList<ArchiveSource>? PackageSources = null,
    AssemblyPlan? Assembly = null);

internal sealed record ArchiveSource(string? Directory = null, string? Inventory = null, string? Image = null,
    string[]? Include = null, string? NuGetCache = null);
internal sealed record AssemblyPlan(string? PackagesTo = null, string? NuplaneTo = null,
    Dictionary<string, string>? Files = null, PackageFile[]? Extract = null,
    Dictionary<string, string>? Links = null, Dictionary<string, string>? Environment = null,
    string[]? Entrypoint = null, string[]? PreservePackageCase = null);
internal sealed record PackageFile(string Package, string Path, string To);

internal sealed record DistributionLock(int SchemaVersion, string RecipeSha256, IReadOnlyList<TargetLock> Targets, string? Revision = null);
internal sealed record TargetLock(
    string Name,
    string Platform,
    string BaseImage,
    string ContextSha256,
    IReadOnlyList<PackageArchive> Packages,
    JsonElement? NuGetLock);
