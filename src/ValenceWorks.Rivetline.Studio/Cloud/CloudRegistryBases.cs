using System.Text;
using ValenceWorks.Rivetline.Studio.Cloud;

namespace ValenceWorks.Rivetline.Studio;

internal sealed record RegisterCloudBase(string Name, string Reference, Guid RegistryId);

internal sealed partial class Workspace
{
    // Only the verified registration operation writes this binding. An imported recipe,
    // host definition or backup cannot grant authority to pull from a connection.
    private sealed record RegistryPin(Guid BaseId, string Reference, Guid RegistryId);

    private bool RequiresRegistryPull(string reference) =>
        hostedWorkspace && reference is not (BaseImage or PreviousBaseImage) && !approvedImages.Contains(reference);

    private string PinPath(string reference) =>
        Path.Combine(root, "registry-bases", Fingerprint(Encoding.UTF8.GetBytes(reference)) + ".json");

    private bool HasRegistryPin(string reference, Guid? id = null)
    {
        if (registryBases is null || string.IsNullOrEmpty(reference) || !File.Exists(PinPath(reference))) return false;
        var pin = Read<RegistryPin>(PinPath(reference));
        return pin.Reference == reference && (id is null || pin.BaseId == id) && File.Exists(BasePath(pin.BaseId)) &&
            GetBase(pin.BaseId) is { Archived: false } image && image.Reference == reference;
    }

    private RegistryBasePull Pull(Guid registryId, string reference)
    {
        if (registryBases is null) throw new ArgumentException("Only a workspace owner can pull registry bases.");
        try
        {
            var entry = registryId == Guid.Empty ? new RegistryEntry(Guid.Empty, "Docker Hub", "docker.io", "", false)
                : registryBases.Registry(registryId);
            CloudConnections.CheckHost(entry.Host);
            if (reference is not { Length: > 0 and <= 512 } || !RepositoryDigest.IsMatch(reference) ||
                !reference.StartsWith(entry.Host + "/", StringComparison.Ordinal))
                throw new ArgumentException("Choose a digest in the selected registry.");
            var repository = reference[(entry.Host.Length + 1)..reference.IndexOf('@')];
            if (!Repository(repository) || entry.Host == "docker.io" && repository.Count(c => c == '/') != 1 ||
                entry.Namespace.Length > 0 && !repository.StartsWith(entry.Namespace + "/", StringComparison.Ordinal))
                throw new ArgumentException("Choose a repository in the selected namespace.");
            var credentials = entry.Authenticated ? registryBases.Secrets("registry").Read(entry.Id) : null;
            return new(reference, RegistryClient.Config(entry, credentials));
        }
        catch (FileNotFoundException)
        {
            throw new ArgumentException("Reconnect this registry, then verify the same digest again in Explore → Images.");
        }
    }

    internal async Task<IResult> RegisterCloudBaseAsync(RegisterCloudBase input, CancellationToken token)
    {
        if (registryBases is null) return Results.StatusCode(403);
        var name = Label(input.Name, "base image");
        var pull = Pull(input.RegistryId, input.Reference);
        if (!RequiresRegistryPull(input.Reference))
            throw new ArgumentException("This image is already approved. Select it from Base images.");
        var existing = BaseImages().FirstOrDefault(b => b.Reference == input.Reference);
        if (existing?.Archived == true)
            throw new ArgumentException("Restore this base image from Trash before reconnecting it.");
        await pull.VerifyAsync(null, RegistryBasePull.MaxBytes, token);
        var image = existing ?? SaveBase(name, input.Reference, ["linux/amd64"]);
        Write(PinPath(image.Reference), new RegistryPin(image.Id, image.Reference, input.RegistryId));
        return Results.Ok(image);
    }

    private async Task StageRegistryBasesAsync(DistributionRecipe recipe, string path, CancellationToken token)
    {
        var staged = new Dictionary<string, string>(StringComparer.Ordinal);
        var targets = new List<TargetRecipe>();
        var remaining = RegistryBasePull.MaxBytes;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        foreach (var target in recipe.Targets)
        {
            CheckHostedBase(target.BaseImage);
            if (!RequiresRegistryPull(target.BaseImage))
            {
                targets.Add(target);
                continue;
            }
            if (target.Platform != "linux/amd64" || target.BaseLayout is not null)
                throw new ArgumentException("Use a verified Linux AMD64 registry image.");
            if (!staged.TryGetValue(target.BaseImage, out var layout))
            {
                var pin = Read<RegistryPin>(PinPath(target.BaseImage));
                layout = "bases/" + target.Name;
                var directory = Path.Combine(Path.GetDirectoryName(path)!, layout);
                try
                {
                    remaining -= await Pull(pin.RegistryId, target.BaseImage).VerifyAsync(directory, remaining, timeout.Token);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    throw new ArgumentException("The registry pull timed out. Check access or use a smaller base image.");
                }
                staged.Add(target.BaseImage, layout);
            }
            targets.Add(target with { BaseLayout = layout });
        }
        await DistributionFiles.WriteAsync(path, recipe with { Targets = targets }, token);
    }
}
