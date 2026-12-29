# Rivetline

Rivetline builds Docker images for modular ASP.NET Core apps. It can bake selected NuGet packages into a host image so Nuplane can load their assemblies from disk at startup and CShells can enable the configured features. See [Package a modular ASP.NET Core app](docs/modular-apps.md) for the build and startup flow.

Rivetline builds a distribution of named OCI images from one recipe and one package lock. The SDK and .NET tool use the same builder.

[Documentation](docs/README.md) · [Quickstart](docs/quickstart.md) · [Architecture](docs/architecture.md)

[Start Rivetline Studio with Docker Compose](docs/studio.md) to build the Hello sample, [explore images and packages](docs/studio-discovery.md), and export a locked CI bundle.

In local Studio, you can [create, export and import application bundles](docs/studio.md#application-bundles) with templates, presets, host mappings and pinned build inputs. An optional [application profile](docs/studio.md#application-profiles) lets Studio users select a preset, add capabilities and review the resulting images with Keelchart. Manual package and feature choices live under **Advanced**. The build SDK and CLI work independently of Keelchart.

[Rivetline 1.1](docs/recipe-and-lock.md#declarative-targets-in-11) supports declarative assembly without a Dockerfile, curated local packages, Git provenance and verified local Docker import.

Install the [CLI](https://www.nuget.org/packages/ValenceWorks.Rivetline.Cli/1.5.0) in your repository. Skip the first command if you already have a tool manifest.

```sh
dotnet new tool-manifest
dotnet tool install ValenceWorks.Rivetline.Cli --version 1.5.0
dotnet tool run rivetline -- build \
  --recipe elsa-core.recipe.json \
  --lock elsa-core.lock.json \
  --locked \
  --output ./artifacts/elsa-core
```

The workspace needs .NET 10 and a Docker Buildx builder with the OCI exporter. Use a new or empty output directory. Omit `--lock` to resolve once and create `distribution.lock.json` in the output directory. An explicit path replays an existing lock or creates the named file on fresh resolution. `--locked` requires an explicit path to an existing lock, and replay leaves its bytes intact. To replay a generated default lock, pass its path and choose a new output directory.

For local development, [prepare mountable files](docs/recipe-and-lock.md#prepare-files-for-local-development) with `rivetline prepare`. Every target must declare its assembly inline or in an application profile.

Embedded consumers use the same SDK. The lock and receipt paths are returned as absolute paths.

```csharp
IDistributionBuilder builder = new DistributionBuilder();
var result = await builder.BuildAsync(
    new DistributionBuildRequest(RecipePath: recipePath, OutputDirectory: outputDirectory),
    cancellationToken);
```

The [packed SDK example](examples/LocalConsumer) uses the file-based recipe API. Packboat can retain the returned lock with its build record and pass it to the SDK for a pinned replay. The consumer owns package selection, runtime verification and promotion.

The SDK exposes sanitized failures with phase, target, category, diagnostic and optional process exit code. Cancellation throws `DistributionBuildCancelledException`, an `OperationCanceledException`. Set `Progress` on the request to observe phase and target changes. Raw subprocess streams are excluded.

## Recipe

A recipe names one or more Linux image targets. You can give the application an ID and a version. Git is optional. Each target has one base image and a local assembly context. Write `FROM rivetline-base` in the context's Dockerfile. Rivetline binds it to the locked image digest, using a local OCI layout when `baseLayout` is set. Remote access to the base may be required if the recipe supplies a registry reference without a local layout. Build steps run with networking disabled. Use a trusted context and Dockerfile.

The [Elsa production example](examples/elsa-production/) is a repository to copy for an own Elsa server on PostgreSQL, with an Azure pipeline.

The [recipe pipeline example](examples/RecipePipeline/) includes a committed recipe and lock, a pinned local .NET tool manifest, and build and publish scripts for GitHub Actions and Azure Pipelines. Run the local push proof from a committed checkout:

```bash
dotnet pack src/ValenceWorks.Rivetline.Cli -c Release -p:RestoreLockedMode=true -o /tmp/rivetline-tool-feed
bash tests/test_recipe_pipeline.sh /tmp/rivetline-tool-feed /tmp/rivetline-pipeline-proof
```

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

Use either an explicit `nuGetConfig` or a local `packageFeed` to resolve `packages`. A string names an exact direct package version. Use JSON null for a floating direct version. NuGet selects the latest eligible stable direct version by default and includes prereleases when `allowPrerelease` is true. NuGet resolves transitives using the packages’ own dependency ranges and its normal resolution rules. Arbitrary version ranges in the recipe are unsupported. Conflicting constraints fail resolution. A newer package becomes eligible during fresh resolution. Locked replay preserves the selected identities and archive hashes.

Consumers can supply an already selected baked inventory in `packageInventory` using Nuplane 2.0 format. A local `packageFeed` supplies those exact archives. This mode preserves the consumer’s chosen baked subset and bypasses graph resolution. In `packages` mode the resolved archives form the staged inventory. The trusted Dockerfile determines which staged files the image actually contains. The `rivetline-packages` build context provides the checked archives and the generated `nuplane.lock.json` and `profile-desired.json` integration files for Nuplane hosts. The consumer owns its shell settings and host compatibility.

Rivetline verifies the exported OCI graph and writes one `<target>.oci.tar` per target. The atomic creation of `build-receipt.json` commits the distribution. Archives left without that receipt are incomplete and ineligible for publication. The receipt records the application ID, version, [content hash](docs/recipe-and-lock.md#application-and-git), optional Git source, recipe and lock hashes, and the package and OCI digests for every target. It records the effective .NET SDK, Buildx version, selected builder and reported BuildKit worker versions. CI can select a pinned Buildx builder with `BUILDX_BUILDER`. A locked rebuild can differ at the byte level. Promote the exact artifacts that passed qualification.

The process helper derives from [Nuplane Image Builder at db86fad](https://github.com/valence-works/nuplane-image-builder/tree/db86fadd92aea38d9d0711acade0e4205cb73fc2), copyright Valence Works, under the MIT license. NuGet resolves dependency graphs, and the consuming host owns CShells configuration and installed acceptance.

```sh
dotnet build Rivetline.slnx -c Release
python3 tests/test_cli.py -v
```

To run the native packed-SDK example with a separate Docker image store, first pack the SDK into a local feed, then run `bash tests/test_real_build.sh FEED NEW_OUTPUT_DIRECTORY VERSION`. This witness uses a privileged nested Docker daemon with networking disabled.
