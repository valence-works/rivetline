# Use the C# SDK

Use `ValenceWorks.Rivetline` when a .NET app owns the build job. The SDK uses the same builder as the CLI. The preview package can be packed locally from the [pinned source snapshot referenced by the quickstart](quickstart.md#pack-and-install-the-preview-tool).

```sh
dotnet pack src/ValenceWorks.Rivetline \
  -c Release -p:RestoreLockedMode=true -o /path/to/local-feed
```

Reference version `0.1.0-preview.1` in a `net10.0` project and configure that project’s NuGet sources to resolve the local package and its dependencies. The [example project](https://github.com/valence-works/rivetline/tree/929b8230bd073c343dd4b07ce18ef14e405d0d4e/examples/LocalConsumer) and [native test script](https://github.com/valence-works/rivetline/blob/929b8230bd073c343dd4b07ce18ef14e405d0d4e/tests/test_real_build.sh) show the local feed mapping.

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
