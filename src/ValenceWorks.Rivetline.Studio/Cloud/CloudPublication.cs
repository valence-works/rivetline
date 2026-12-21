namespace ValenceWorks.Rivetline.Studio.Cloud;

// Registry updates are independent writes. Keep each confirmed destination even if a later one fails.
internal sealed class CloudPublication(ImagePush push)
{
    internal string Failure { get; private set; } = "Publication could not start. Check workspace access and the registry connection.";

    internal static void ProtectConfirmedImages(ImagePush next, ImagePush previous)
    {
        for (var index = 0; index < next.Images.Length; index++)
        {
            var image = next.Images[index];
            var prior = previous.Images.FirstOrDefault(p => p.Target == image.Target && p.Reference == image.Reference);
            if ((prior?.Digest ?? prior?.PreviousDigest) is { } digest)
                next.Images[index] = image with { PreviousDigest = digest };
        }
    }

    internal async Task PublishAsync(IReadOnlyList<TargetBuildReceipt> targets, Func<string, string, Task> download,
        Func<string, string, Task> upload, Func<string, Task<string>> resolve, Func<ImagePush, Task> checkpoint,
        CancellationToken token)
    {
        Failure = "The saved images could not be verified against the receipt. No images were uploaded in this attempt.";
        var byName = targets.ToDictionary(t => t.Name, StringComparer.Ordinal);
        if (byName.Count == 0 || byName.Count != push.Images.Length ||
            !byName.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(push.Images.Select(i => i.Target)))
            throw new InvalidDataException();

        var directory = Directory.CreateTempSubdirectory("rivetline-publish-");
        try
        {
            // Validate every archive before writing any tag. Request order need not match receipt order.
            var archives = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var target in targets)
            {
                var path = Path.Combine(directory.FullName, $"{archives.Count}.oci.tar");
                await download(HostedArtifacts.ImageKey(targets.Count, target.Name), path);
                if (await DistributionFiles.HashAsync(path, token) != target.ArchiveSha256)
                    throw new InvalidDataException();
                archives.Add(target.Name, path);
            }

            // Recheck earlier successes first. A moved or missing tag must never be silently replaced on retry.
            var order = Enumerable.Range(0, push.Images.Length).OrderByDescending(i => push.Images[i].PreviousDigest is not null);
            foreach (var index in order)
            {
                token.ThrowIfCancellationRequested();
                var image = push.Images[index];
                if (image.PreviousDigest is null)
                {
                    Failure = $"Could not publish {image.Reference}. Check the tag and write access before retrying.";
                    await upload(image.Reference, archives[image.Target]);
                }
                Failure = image.PreviousDigest is not null
                    ? $"Could not reconfirm {image.Reference}. Check the previous tag or choose a new one."
                    : $"Could not verify {image.Reference}. Check the remote digest before retrying.";
                var digest = await resolve(image.Reference);
                if (string.IsNullOrEmpty(digest) || digest != byName[image.Target].ImageManifestDigest)
                    throw new InvalidDataException();
                push.Images[index] = image with { Digest = digest, PreviousDigest = null };
                Failure = "Publication was interrupted. Check the remote tags before retrying.";
                await checkpoint(push);
            }
        }
        finally { DistributionFiles.TryCleanup(() => directory.Delete(recursive: true)); }
    }
}
