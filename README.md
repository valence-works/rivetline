# Rivetline

Rivetline builds a distribution of named OCI images from one recipe and one package lock. The SDK and .NET tool use the same builder.

```sh
dotnet tool run rivetline -- build \
  --recipe elsa-core.recipe.json \
  --lock elsa-core.lock.json \
  --locked \
  --output ./artifacts/elsa-core
```

The workspace needs .NET 10 and a Docker Buildx builder with the OCI exporter. Use a new or empty output directory. With no existing lock, the builder resolves the package graph for each target, snapshots the complete distribution lock once, then builds every target from it. `--locked` requires the existing lock. Review or explicitly replace a lock when changing the recipe or a staged assembly context.

## Recipe

A recipe names the source Git revision and one or more Linux image targets. Each target has one base image and a local assembly context. Write `FROM rivetline-base` in the context's Dockerfile. Rivetline binds it to the locked image digest, using a local OCI layout when `baseLayout` is set. Remote access to the base may be required if the recipe supplies a registry reference without a local layout. Build steps run with networking disabled. Use a trusted context and Dockerfile.

```json
{
  "schemaVersion": 1,
  "source": {
    "repository": "https://github.com/example/application",
    "revision": "0123456789abcdef0123456789abcdef01234567"
  },
  "targets": [
    {
      "name": "server",
      "platform": "linux/arm64",
      "baseImage": "example/foundation:stable",
      "context": "server",
      "packageFeed": "./offline-feed",
      "packages": { "Example.Hosting": "1.0.0", "Example.Activities": null }
    }
  ]
}
```

Use either an explicit `nuGetConfig` or a local `packageFeed` to resolve `packages`. Exact versions remain exact. A null selects the newest eligible stable version through NuGet's floating version rules. Set `allowPrerelease` to include prereleases. The target framework defaults to `net10.0`.

Consumers that already have a Nuplane 2.0 package lock can specify that file in `packageInventory` instead of `packages`. A local `packageFeed` must contain the archive for each exact package. The builder checks package membership, embedded identities and SHA-512 hashes for every target before Docker starts. The named context `rivetline-packages` exposes the checked archives and the generated `nuplane.lock.json` and `profile-desired.json`. Copy the files into the locations your host uses.

Rivetline writes one `<target>.oci.tar` per target and a single `build-receipt.json` after the distribution succeeds. The receipt binds recipe, lock, builder, source, platform, package and OCI digests. OCI archives can be inspected or imported independently of the producing builder. Rivetline builds artifacts locally. Publication and deployment use their own workflows.

The process helper derives from [Nuplane Image Builder at db86fad](https://github.com/valence-works/nuplane-image-builder/tree/db86fadd92aea38d9d0711acade0e4205cb73fc2), copyright Valence Works, under the MIT license. NuGet resolves dependency graphs, and the consuming host owns CShells configuration and installed acceptance.

```sh
dotnet build Rivetline.slnx -c Release
python3 tests/test_cli.py -v
```
