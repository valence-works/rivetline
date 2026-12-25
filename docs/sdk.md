# Use the C# SDK

Use `ValenceWorks.Rivetline` when a .NET app owns the build job. The SDK uses the same builder as the CLI. Install the [stable SDK from NuGet.org](https://www.nuget.org/packages/ValenceWorks.Rivetline/1.5.0) in your .NET 10 project.

```sh
dotnet add package ValenceWorks.Rivetline --version 1.5.0
```

To test from source, use the [quickstart checkout](quickstart.md#pack-and-install-the-tool).

```sh
dotnet pack src/ValenceWorks.Rivetline \
  -c Release -p:RestoreLockedMode=true -o /path/to/local-feed
```

Reference version `1.5.0` in a `net10.0` project and configure that project’s NuGet sources to resolve the local package and its dependencies. The [example project](../examples/LocalConsumer) and [native test script](../tests/test_real_build.sh) show the local feed mapping.

## Build a distribution

```csharp
using ValenceWorks.Rivetline;

IDistributionBuilder builder = new DistributionBuilder();

var built = await builder.BuildAsync(
    new DistributionBuildRequest(
        RecipePath: recipePath,
        OutputDirectory: outputDirectory),
    cancellationToken);

Console.WriteLine(built.LockPath);
Console.WriteLine(built.ReceiptPath);
foreach (var image in built.Receipt.Targets)
    Console.WriteLine($"{image.Name} {image.ImageManifestDigest}");
```

Both returned paths are absolute. Retain the lock, receipt, and original OCI archives with the producer’s build record. Resolve the archive paths relative to the receipt directory. Verify their hashes against `Receipt.Targets` when moving them.

## Prepare local mounts

```csharp
IDistributionPreparer preparer = new DistributionBuilder();
var request = new DistributionBuildRequest("distribution.recipe.json", "./local");
var prepared = await preparer.PrepareAsync(request, cancellationToken);
foreach (var target in prepared.Receipt.Targets)
    Console.WriteLine(Path.Combine(request.OutputDirectory, target.Directory));
```

[Preparation](recipe-and-lock.md#prepare-files-for-local-development) shares the build request, input checks, lock and cancellation behavior. Keep `Load` false and omit `Tags`. Only a successful image build returns a `DistributionBuildReceipt`.

## Application and Git

Read `built.Receipt.Application` for the ID, version and [input content hash](recipe-and-lock.md#application-and-git). Older receipts can lack this field. `built.Receipt.Source` is nullable. A recipe can omit Git entirely.

When your CI integration knows the actual checkout, pass it directly without editing the recipe or changing its lock.

```csharp
var request = new DistributionBuildRequest(recipePath, outputDirectory)
{
    Source = new SourceProvenance(repositoryHttpsUrl, fullCommitHash)
};
var result = await builder.BuildAsync(request, cancellationToken);
```

The SDK validates the URL and revision format. If the recipe also declares a source, the two must match. A request-only source applies to that build. Pass it again on replay if needed. The SDK never infers a repository from the working directory.

## Replay a retained lock

```csharp
var replayed = await builder.BuildAsync(
    new DistributionBuildRequest(
        RecipePath: recipePath,
        OutputDirectory: replayDirectory,
        LockPath: built.LockPath,
        RequireLock: true),
    cancellationToken);
```

Use a new output directory. The supplied lock is read-only during replay. A replay produces its own receipt and archives.

## Observe the build

Set the optional `Progress` property to an `IProgress<DistributionBuildProgress>` to receive phase changes and target names. Pass a cancellation token to the same `BuildAsync` call.

- `DistributionBuildException.Failure` includes the phase, target when applicable, failure category, sanitized diagnostic, and process exit code when available.
- `DistributionBuildCancelledException` is an `OperationCanceledException`. Its `Failure` identifies where the build stopped.
- Only a successful receipt authorizes downstream handling of the full output. A failed or cancelled run can leave a lock or other files in the output directory.

Embedded consumers still select their packages and base, determine host compatibility, run installed acceptance tests, and decide when to publish or deploy.

## Verify a loaded image offline

Use Docker and Skopeo on a trusted runner. Load a target under a distinct local tag, then ask the SDK to verify it against the receipt.

```csharp
var builder = new DistributionBuilder();
var tags = new Dictionary<string, string> { ["server"] = "example/server:review" };
var result = await builder.BuildAsync(new DistributionBuildRequest(
    recipePath, outputDirectory, LockPath: lockPath, RequireLock: true)
    { Load = true, Tags = tags }, cancellationToken);
var server = result.Receipt.Targets.Single(t => t.Name == "server");
var imageId = await builder.VerifyAsync(server, tags["server"], TimeSpan.FromMinutes(2),
    archivePath: "verified-server.tar", cancellationToken: cancellationToken);
```

The check compares the loaded configuration digest and platform, then starts the immutable Docker image ID with networking disabled and pulls disabled. The image must declare a Docker health check that can succeed offline. A stopped container or missing check fails verification. Timeout and caller cancellation are distinct outcomes. Rivetline attempts to remove the container and its anonymous volumes on every exit. Omit `archivePath` to skip export. When supplied, it receives the exact archive checked against the receipt after health succeeds. A later change to the Docker tag cannot replace it. The caller decides whether to publish.

For hosts that supply part of the NuGet dependency graph, see [host packages](recipe-and-lock.md#host-packages).
