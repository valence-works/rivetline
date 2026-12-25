using System.Threading.Channels;

namespace ValenceWorks.Rivetline.Studio;

// Based on the Nuplane Image Builder workbench's job and progress model.
internal sealed class BuildQueue(Workspace workspace, IDistributionBuilder builder, ILogger<BuildQueue> logger,
    ImagePublisher? publisher = null) : BackgroundService
{
    private readonly Channel<StudioBuild> jobs = Channel.CreateUnbounded<StudioBuild>(new UnboundedChannelOptions { SingleReader = true });

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        await workspace.RecoverAsync();
        await base.StartAsync(cancellationToken);
    }

    internal async Task<StudioBuild> EnqueueAsync(Guid edition, string? approval, CancellationToken token, PushRequest? push = null)
    {
        if (push is not null && publisher is null)
            throw new ArgumentException("Registry publishing is disabled on this worker.");
        var build = await workspace.QueueBuildAsync(edition, approval, token, push);
        jobs.Writer.TryWrite(build);
        return build;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var build in jobs.Reader.ReadAllAsync(stoppingToken))
            await AssembleAsync(build, stoppingToken);
    }

    private async Task AssembleAsync(StudioBuild job, CancellationToken token)
    {
        var running = job.Record(BuildStep.Preparing) with { Status = BuildStatus.Running, Phase = DistributionBuildPhase.Inputs };
        try
        {
            workspace.Save(running);
            var progress = new BuildProgress(update =>
            {
                if (BuildLine.StepFor(update.Phase) is not { } step) return;
                if (step == BuildStep.Assembly && update.Target is null) step = BuildStep.StartingBuilder;
                running = running.Record(step, update.Target) with { Phase = update.Phase, Target = update.Target };
                workspace.Save(running);
            });
            var recipe = await workspace.PrepareAsync(running, progress, token);
            var result = await builder.BuildAsync(new DistributionBuildRequest(
                recipe, workspace.Output(job.Id), Progress: progress), token);
            try
            {
                await workspace.ExportRequirementsAsync(running, result.Receipt, token);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                logger.LogError(error, "Unable to export application requirements for {BuildId}", job.Id);
                workspace.Save(running.Record(BuildStep.Failed) with { Status = BuildStatus.Failed,
                    Phase = DistributionBuildPhase.Completion, Target = null, Failure = new DistributionBuildFailure(
                    DistributionBuildPhase.Completion, null, DistributionFailureCategory.Output,
                    "Could not verify the application requirements against this build. Review the recipe and try again.") });
                return;
            }
            var verified = running.Record(BuildStep.Verified) with { Status = BuildStatus.Verified, Phase = DistributionBuildPhase.Completion, Target = null,
                Receipt = result.Receipt, Push = running.Push is { } push ? push with { Status = PushStatus.Queued } : null };
            workspace.Save(verified);
            if (verified.Push is not null) publisher!.Enqueue(verified);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            workspace.Save(running.Record(BuildStep.Interrupted) with { Status = BuildStatus.Interrupted });
        }
        catch (DistributionBuildException error)
        {
            workspace.Save(running.Record(BuildStep.Failed, error.Failure.Target, error.Failure.ProcessExitCode) with
            {
                Status = BuildStatus.Failed, Phase = error.Failure.Phase, Target = error.Failure.Target, Failure = error.Failure
            });
        }
        catch (FeedConnectionException error)
        {
            workspace.Save(running.Record(BuildStep.Failed) with
            {
                Status = BuildStatus.Failed,
                Phase = DistributionBuildPhase.PackageResolution,
                Failure = new DistributionBuildFailure(DistributionBuildPhase.PackageResolution, null,
                    DistributionFailureCategory.Resolution, error.Message)
            });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            logger.LogError(error, "Unable to prepare or store build {BuildId}", job.Id);
            workspace.Save(running.Record(BuildStep.Failed) with
            {
                Status = BuildStatus.Failed,
                Failure = new DistributionBuildFailure(DistributionBuildPhase.Inputs, null,
                    DistributionFailureCategory.Output, "Check that the sample archive and workspace are available to the worker.")
            });
        }
    }

    private sealed class BuildProgress(Action<DistributionBuildProgress> write) : IProgress<DistributionBuildProgress>
    {
        public void Report(DistributionBuildProgress value) => write(value);
    }
}
