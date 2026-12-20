namespace ValenceWorks.Rivetline;

public enum DistributionBuildPhase
{
    Inputs,
    PackageResolution,
    BaseResolution,
    Assembly,
    ArtifactVerification,
    Completion,
    DockerImport
}

public enum DistributionFailureCategory
{
    InvalidInput,
    Resolution,
    Integrity,
    Assembly,
    Output,
    Cancelled
}

public sealed record DistributionBuildProgress(DistributionBuildPhase Phase, string? Target);

public sealed record DistributionBuildFailure(DistributionBuildPhase Phase, string? Target,
    DistributionFailureCategory Category, string Diagnostic, int? ProcessExitCode = null);

public sealed class DistributionBuildException : Exception
{
    internal DistributionBuildException(DistributionBuildFailure failure) : base(failure.Diagnostic) => Failure = failure;
    public DistributionBuildFailure Failure { get; }
}

public sealed class DistributionBuildCancelledException : OperationCanceledException
{
    internal DistributionBuildCancelledException(DistributionBuildFailure failure, CancellationToken token)
        : base(failure.Diagnostic, token) => Failure = failure;

    public DistributionBuildFailure Failure { get; }
}

public sealed record BuildToolchain(string DotNetSdkVersion, string BuildxVersion, string Builder,
    IReadOnlyList<string> BuildKitVersions);

internal sealed class BuildInputException(DistributionFailureCategory category, string message) : Exception(message)
{
    internal DistributionFailureCategory Category { get; } = category;
}
