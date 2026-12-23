namespace ValenceWorks.Rivetline;

public sealed partial class DistributionBuilder
{
    /// <summary>
    /// Check a local Docker tag against its build receipt, run the image with networking disabled and
    /// return the immutable Docker image ID after its health check passes. Does not publish the image.
    /// </summary>
    public Task<string> VerifyAsync(TargetBuildReceipt target, string tag, TimeSpan timeout,
        CancellationToken cancellationToken = default) =>
        VerifyAsync(target, tag, timeout, null, cancellationToken);

    /// <summary>
    /// Optionally retain the exact Docker archive checked against the receipt after health succeeds.
    /// The destination must be a new file. No mutable tag is read again after verification.
    /// </summary>
    public async Task<string> VerifyAsync(TargetBuildReceipt target, string tag, TimeSpan timeout,
        string? archivePath, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentException.ThrowIfNullOrWhiteSpace(tag);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        var token = deadline.Token;
        var directory = Directory.CreateTempSubdirectory("rivetline-verify-");
        var name = "rivetline-check-" + Guid.NewGuid().ToString("N");
        Task<string> InspectAsync() => Command.RunAsync("docker",
            ["image", "inspect", "--format", "{{.Id}} " + DockerLoader.PlatformFormat(target.Platform), tag], directory.FullName, token, true);
        try
        {
            if (tag.StartsWith('-')) throw new ArgumentException("Expected a local Docker tag.", nameof(tag));
            var identity = await InspectAsync();
            var parts = identity.Split(' ');
            if (parts.Length != 2 || !OciImages.IsDigest(parts[0]) || parts[1] != target.Platform)
                throw new InvalidDataException("The loaded image platform differs from the receipt.");
            await DockerLoader.CheckTagAsync(directory.FullName, target, tag, token);
            await DockerLoader.CheckIdAsync(directory.FullName, target, parts[0], token);
            if (identity != await InspectAsync())
                throw new InvalidDataException("The loaded image changed during verification.");
            await Command.RunAsync("docker", ["run", "--detach", "--name", name, "--platform", target.Platform,
                "--network", "none", "--pull", "never", parts[0]], directory.FullName, token);
            while (true)
            {
                var state = await Command.RunAsync("docker", ["inspect", "--format",
                    "{{.State.Running}} {{if .State.Health}}{{.State.Health.Status}}{{else}}missing{{end}}", name],
                    directory.FullName, token, true);
                switch (state)
                {
                    case "true healthy":
                        token.ThrowIfCancellationRequested();
                        if (archivePath is not null)
                            File.Move(Path.Combine(directory.FullName, "import.tar"), archivePath);
                        return parts[0];
                    case "true missing": throw new InvalidOperationException("The image must declare a Docker health check.");
                    case "true starting":
                    case "true unhealthy":
                        await Task.Delay(500, token);
                        break;
                    default: throw new InvalidOperationException("The verification container stopped before becoming healthy.");
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("The image did not become healthy offline before the verification deadline.");
        }
        catch (BuildInputException error)
        {
            throw new InvalidDataException(error.Message, error);
        }
        catch (CommandFailure error)
        {
            throw new InvalidOperationException($"Docker verification failed with exit code {error.ExitCode}.");
        }
        finally
        {
            await PackageInputs.RemoveContainerAsync(name, directory.FullName);
            DistributionFiles.TryCleanup(() => directory.Delete(true));
        }
    }
}
