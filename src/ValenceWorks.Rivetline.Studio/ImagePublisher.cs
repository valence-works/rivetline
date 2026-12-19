using System.Threading.Channels;

namespace ValenceWorks.Rivetline.Studio;

// Publication is a separate, explicit operation on verified output. Never replay a push on restart.
internal sealed class ImagePublisher(Workspace workspace, RegistrySecrets secrets, ILogger<ImagePublisher> logger) : BackgroundService
{
    private readonly Channel<StudioBuild> jobs = Channel.CreateUnbounded<StudioBuild>(new() { SingleReader = true });

    internal void Enqueue(StudioBuild job) => jobs.Writer.TryWrite(job);

    public override Task StartAsync(CancellationToken token)
    {
        foreach (var build in workspace.Builds().Where(b => b.Push?.Active == true))
            workspace.Save(build with { Push = build.Push! with { Status = PushStatus.Interrupted,
                Message = "Worker restarted. Check the registry before pushing again." } });
        return base.StartAsync(token);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var job in jobs.Reader.ReadAllAsync(stoppingToken))
        {
            var push = job.Push!;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            timeout.CancelAfter(TimeSpan.FromMinutes(20));
            var token = timeout.Token;
            var failure = "Could not read the saved registry credentials. Update them and retry.";
            try
            {
                if (job.Status != BuildStatus.Verified || job.Receipt is null || workspace.Build(job.Id).Archived)
                {
                    workspace.Save(job with { Push = push with { Status = PushStatus.Skipped, Message = "Build unavailable for publishing." } });
                    continue;
                }
                push = push with { Status = PushStatus.Running };
                workspace.Save(job with { Push = push });
                var config = RegistryClient.Config(push.Registry, secrets);
                string Archive(TargetBuildReceipt target) => Path.Combine(workspace.Output(job.Id), Path.GetFileName(target.Archive));
                failure = "The image archives no longer match the build receipt. Rebuild before pushing.";
                var targets = job.Receipt.Targets.ToDictionary(t => t.Name);
                if (targets.Count != push.Images.Length) throw new InvalidDataException();
                foreach (var image in push.Images)
                    if (await DistributionFiles.HashAsync(Archive(targets[image.Target]), token) != targets[image.Target].ArchiveSha256)
                        throw new InvalidDataException();

                for (var index = 0; index < push.Images.Length; index++)
                {
                    var image = push.Images[index];
                    var target = targets[image.Target];
                    var reference = image.Reference;
                    failure = $"Could not push {reference}. Check the registry, repository, credentials and write permission.";
                    await RegistryClient.Run(config, token, "image", "import", reference, Archive(target));
                    failure = $"Could not confirm the remote digest for {reference}. Check the tag before retrying.";
                    var digest = await RegistryClient.Run(config, token, "manifest", "head", reference, "--require-digest");
                    if (digest != target.ImageManifestDigest) throw new InvalidDataException();
                    push.Images[index] = image with { Digest = digest };
                    workspace.Save(job with { Push = push });
                }
                push = push with { Status = PushStatus.Pushed };
            }
            catch (OperationCanceledException)
            {
                push = push with { Status = PushStatus.Interrupted,
                    Message = "Push interrupted or timed out. Check remote tags before retrying." };
            }
            catch (Exception error)
            {
                logger.LogWarning("Registry push for {BuildId} failed ({Type})", job.Id, error.GetType().Name);
                push = push with { Status = PushStatus.Failed, Message = failure };
            }
            workspace.Save(job with { Push = push });
        }
    }
}
