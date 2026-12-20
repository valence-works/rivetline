namespace ValenceWorks.Rivetline.Studio;

// Persist only known events. Process output and signed storage URLs never belong in the build document.
internal enum BuildStep
{
    Queued, Preparing, Inputs, PackageResolution, BaseResolution, StartingBuilder, Assembly, ArtifactVerification,
    Dispatching, WorkerReserved, WaitingForWorker, WorkerStarted, WorkerRejected, WorkerExited, Collecting, Verified, Failed, Interrupted
}

internal sealed record BuildLine(DateTimeOffset At, BuildStep Step, string? Target = null, int? ExitCode = null)
{
    internal static BuildStep? StepFor(DistributionBuildPhase phase) => phase switch
    {
        DistributionBuildPhase.Inputs => BuildStep.Inputs,
        DistributionBuildPhase.PackageResolution => BuildStep.PackageResolution,
        DistributionBuildPhase.BaseResolution => BuildStep.BaseResolution,
        DistributionBuildPhase.Assembly => BuildStep.Assembly,
        DistributionBuildPhase.ArtifactVerification => BuildStep.ArtifactVerification,
        // The SDK also enters Completion before creating the workspace and writing the lock.
        // Only a committed receipt may mark the build verified.
        _ => null
    };
}

internal sealed partial record StudioBuild
{
    internal StudioBuild Record(BuildStep step, string? target = null, int? exitCode = null) =>
        Append(new BuildLine(DateTimeOffset.UtcNow, step, target, exitCode));

    internal StudioBuild Append(BuildLine line)
    {
        const int limit = 64;
        var lines = Output ?? [new BuildLine(CreatedAt, BuildStep.Queued)];
        var last = lines.LastOrDefault();
        if (last?.Step == line.Step && last.Target == line.Target && last.ExitCode == line.ExitCode)
            return this;
        return this with { Output = [.. lines.TakeLast(limit - 1), line] };
    }
}
