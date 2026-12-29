# Recipes and locks

A recipe declares what to build. A distribution lock records the resolved inputs for every target. The build receipt records which artifacts a completed run produced.

## Prepare files for local development

Use `prepare` when you want to run the base hosts with bind mounts. Each target needs an `assembly` section, either inline or in the application profile. A Dockerfile alone cannot describe the files to mount.

```sh
dotnet tool run rivetline -- prepare --recipe distribution.recipe.json --output ./local
dotnet tool run rivetline -- build --recipe distribution.recipe.json \
  --locked --lock ./local/distribution.lock.json --output ./images
```

Both commands accept the same lock and revision options. You can also prepare from a build lock. Use a fresh output directory for each run. Wait for a successful exit and `prepare-receipt.json` before mounting anything. The receipt gives the target directories relative to the output, pinned base and platform digests, package hashes, application identity and lock hash.

For example, `packagesTo: /app/packages` on a target named `server` puts its selected archives in `./local/targets/server/app/packages`. Mount that directory read-only at `/app/packages` in the matching base image. File mappings, extracted files, package casing and optional Nuplane metadata follow the same rules as image assembly. Only the declared payload is present. Configure runtime environment, writable paths and startup commands in your launcher. Image symlinks are never created on the host.

Remote bases still require Buildx inspection. Image-backed package sources use Docker to copy archives from stopped containers. Preparation skips image assembly, Docker import and OCI export. Only `build` accepts `--load` and `--tag` or produces `build-receipt.json`.

## Recipe fields

The root object requires `schemaVersion: 1` and a non-empty `targets` array. The `application` and `source` fields are optional. Use a unique lowercase target name for each output. Each target has a Linux `platform` such as `linux/amd64` or `linux/arm64`.

| Target field | Purpose |
| --- | --- |
| `name`, `platform` | Select the output name and the Linux platform. |
| `baseImage` | A registry image reference. Prefer a digest for reviewed inputs. |
| `baseLayout` | Optional path to a local OCI image layout. Pair it with a base image reference pinned by digest. |
| `context` | Input directory. Provide a Dockerfile or a declarative assembly plan. |
| `packages` | Optional direct NuGet package IDs and version selections. |
| `nuGetConfig` | Explicit NuGet configuration for package resolution. Use this or `packageFeed`. |
| `packageFeed` | Local directory containing NuGet archives. Also supplies the files for `packageInventory`. |
| `useHostPackages` | Optional. Inspect the selected registry platform for [shared .NET packages](#host-packages) before resolving NuGet roots. Defaults to false. |
| `packageInventory` | Optional path to an already selected Nuplane 2.0 inventory. Use with `packageFeed` and omit `packages`. |
| `allowPrerelease` | Enable prerelease package versions. Defaults to false. |
| `targetFramework` | Framework for NuGet resolution. Defaults to `net10.0`. |

Paths in the recipe are relative to the recipe file. Keep the output and lock outside the input directories. For a custom build use a trusted Dockerfile and context. The Dockerfile uses a single `FROM rivetline-base` and Docker’s bundled frontend. Rivetline supplies the selected base and makes verified staged archives available in the named `rivetline-packages` build context. The Dockerfile decides which files land in the image.

## Declarative targets in 1.1

A base image provides the host. An assembly plan describes what goes on top of it. Rivetline generates private BuildKit instructions for declared targets. A checked-in Dockerfile remains available for applications that need custom steps.

For example, place a text file at `content/message.txt` next to this recipe, inside a Git checkout.

```json
{
  "schemaVersion": 1,
  "source": { "repository": "https://example.org/team/demo", "revision": "git" },
  "targets": [{
    "name": "demo",
    "platform": "linux/amd64",
    "baseImage": "docker.io/library/alpine@sha256:49340b346798875b5592e5d420241f2f9cfba5f47e62ebb1446a1b34734e898f",
    "context": "content",
    "assembly": {
      "files": { "message.txt": "/app/message.txt" },
      "environment": { "HOME": "/tmp" },
      "entrypoint": ["cat", "/app/message.txt"]
    }
  }]
}
```

```sh
dotnet tool run rivetline -- build --recipe recipe.json --output first
dotnet tool run rivetline -- build --recipe recipe.json --output replay \
  --lock first/distribution.lock.json --locked --load --tag demo=localhost/demo:test
docker run --rm --platform linux/amd64 localhost/demo:test
```

With `revision: "git"`, Rivetline uses the recipe checkout's HEAD or the exact SHA supplied with `--revision`. It binds the resolved revision to the lock and records it in the receipt. Replay requires the original revision. Explicitly pinned recipe revisions cannot be changed by a flag.

### Share conventions between recipes

Instead of inline plans, set the recipe root's `applicationProfile` to a relative JSON file such as `application.json`. Its `assembly` object maps target names to plans. For example, `{"assembly":{"demo":{"files":{"message.txt":"/app/message.txt"}}}}`. Each selected host needs one plan. Other profile sections belong to the application or Studio. The CLI consumes only the assembly section. The generated instructions and mapped file contents are part of the target's locked context.

| Plan field | Meaning |
| --- | --- |
| `files` | Map individual context-relative files to absolute paths. Only mapped files enter the build. |
| `packagesTo` | Destination directory for verified archives. Required when packages are selected. |
| `preservePackageCase` | Array of IDs whose installed filenames should preserve inventory casing. Other archive names use lowercase. |
| `nuplaneTo` | Optional directory for the Nuplane lock and desired profile. |
| `nuplaneFeed` | Optional feed name in those two files, from version 1.5. Defaults to `baked`. It must match the name of the feed that reads `packagesTo` in the host's Nuplane settings. Use letters, digits, `.`, `_`, `+` and `-`. Requires `nuplaneTo`. |
| `extract` | Array of exact package files, e.g. `[{"package":"Example.Module","path":"lib/net10.0/Example.Module.dll","to":"/app/plugins/Example.Module.dll"}]`. |
| `links` | Map image paths to absolute symlink targets. Existing empty directories can be replaced. The base must provide sh, rmdir and ln. |
| `environment` | Literal, single-line environment defaults. Supply credentials at deployment. |
| `entrypoint` | Executable and arguments as a JSON string array. Defaults to the inherited entrypoint. |

### Combine already selected archives

Use `packageSources` for curated packages from one or more sources. It is mutually exclusive with the NuGet resolver and the single-feed import fields. It performs no dependency expansion. All selected IDs must be unique across sources. Missing IDs, ambiguous versions and hash mismatches fail the build.

```json
"packageSources": [
  { "directory": "build/packages", "include": ["Example.Module"] },
  { "nuGetCache": "dependencies.json" }
]
```

- **Directory** — Use a flat directory of standard `id.version.nupkg` files. An optional `inventory` JSON file contains a `packages` array with `id`, `version` and either a Nuplane `hash` (base64 SHA-512 with optional `sha512:` prefix) or a hexadecimal `sha512`. Without it Rivetline reads the package identities and hashes the archives. An optional `include` array selects IDs.
- **Image** — Add `image` pinned by SHA-256. Set `directory` and `inventory` to absolute paths inside that image. Rivetline copies the archives and Nuplane 2.0 inventory from a stopped container for the target platform. It never starts the container. Use `include` to select a subset.
- **NuGet cache** — Point `nuGetCache` at a JSON file keyed by ID. Each value contains an exact `version` and lowercase hex `sha256`. Restore those packages before assembly. Rivetline reads `NUGET_PACKAGES` or the default user cache.

Keep the recipe, application profile, inputs and package sources available for replay. Trust these inputs as you would your build code.

### Add packages to an image that already has some

Select the base image's own packages together with yours. Rivetline then writes one Nuplane lock for the complete set. Pin `baseImage` and `image` to the same digest. This target adds the archives in `extras` to an Elsa Essentials image and replaces its shell settings.

```json
{
  "name": "server",
  "platform": "linux/amd64",
  "baseImage": "docker.io/elsaworkflows/elsa-essentials-host@sha256:<digest>",
  "context": "context",
  "allowPrerelease": true,
  "packageSources": [
    {
      "image": "docker.io/elsaworkflows/elsa-essentials-host@sha256:<digest>",
      "directory": "/app/profile-packages",
      "inventory": "/app/nuplane.lock.json"
    },
    { "directory": "extras" }
  ],
  "assembly": {
    "packagesTo": "/app/profile-packages",
    "nuplaneTo": "/app",
    "nuplaneFeed": "profile-packages",
    "files": { "shells.json": "/app/shells.json" }
  }
}
```

Start from the `shells.json` in the same image and enable the features of the added packages. Put every dependency that the base lacks in `extras`, because this mode does not resolve packages. Some hosts also scan a directory for assemblies. Use `extract` to place them there. To replace a package of the base, list the others in `include` on the image source. The old archive stays in the image, but the new lock no longer lists it.

Mapped files belong to root. Elsa saves runtime feature changes in `shells.json`, so mount a writable copy if you want to change features in the running container.

### Load local images

`--load` requires Skopeo and Docker. It imports the verified archives after all targets build and reads back each Docker configuration digest before committing the success receipt. Use `--tag target=repository:tag` once per custom tag. Defaults use the target name and the first 12 characters of the Git revision, or the first 12 hex digits of the application content hash when Git is absent. Use distinct tags on shared daemons. Import can replace those local tags and a failed multi-image import can leave earlier tags in Docker. Require a successful receipt before using them. No registry push is performed.

SDK callers can set `Revision`, `Load` and `Tags` on `DistributionBuildRequest`. The original constructor and file-based recipe API remain compatible.

## Application and Git

For an application created locally, a recipe can look like this.

```json
{
  "schemaVersion": 1,
  "application": { "id": "team.orders", "version": "1.0.0" },
  "targets": [
    { "name": "api", "platform": "linux/amd64", "baseImage": "example/foundation:stable", "context": "api" }
  ]
}
```

Every new receipt includes `application.id`, `application.version` and `application.contentSha256`. Specify an ID of up to 128 ASCII letters, digits, dots, underscores or hyphens, beginning with a letter or digit. The version is an optional semantic version. Without an explicit identity, the SDK joins the sorted target names with dots. Without a version, it uses `0.0.0+sha256.<first 12 hash digits>`. Supply a stable ID for a product whose set of targets changes.

The content hash covers all targets in name order, including their platforms, pinned bases, selected platform digests, assembly context hashes and exact package IDs, versions and SHA-512 hashes. It excludes the application label, Git fields, JSON formatting, toolchain and output timestamps. Compare the OCI digests to identify particular output images. A change to the recipe file still invalidates its old lock, even when the effective content hash stays the same.

If you have a Git reference, add a root-level `source` with an HTTPS `repository` and a full lowercase 40- or 64-digit hexadecimal `revision`, or use `"git"` to [resolve the checkout at build time](#declarative-targets-in-11). Omit credentials, query strings and fragments. The SDK also accepts a [caller-supplied checkout](sdk.md#application-and-git) for builds from a connected repository. No Git client is required for a standalone SDK build.

Older tools that require `source` and reject unknown fields cannot read these new recipes. Use CLI 1.2 or later for Git-free recipes and the `application` field. Existing version 1 recipes and their locks remain valid.

## Choose a package mode

**No packages.** Omit package configuration for an image assembled entirely from its base and context.

**Resolve direct NuGet packages.** Set an exact string version for an explicit pin, or JSON `null` to float a direct dependency. Fresh resolution selects the latest eligible stable direct version by default. Preview versions require `allowPrerelease: true`. NuGet resolves transitive constraints using its normal rules. Rivetline accepts exact version strings and `null` as recipe values. Conflicting constraints fail the build.

```json
{
  "packages": {
    "Example.Hosting": "1.0.0",
    "Example.Activities": null
  },
  "packageFeed": "./offline-feed"
}
```

**Import a baked inventory.** Provide a Nuplane 2.0 `packageInventory` and the local `packageFeed` containing each exact archive. Rivetline verifies identity and SHA-512 without resolving a new graph. Use this mode when your host already decides which dependencies it provides and which archives belong in the image.

The generated `nuplane.lock.json` and `profile-desired.json` files in the package staging context support Nuplane hosts. The consumer owns shell settings, compatibility decisions, and the choice of which staged files to copy.

## Lock behavior

| Request | Behavior |
| --- | --- |
| Omit the lock path | Fresh resolution writes `distribution.lock.json` in the output directory. If that path already exists, the build fails and asks for an explicit replay. |
| Give the path to an existing lock | Rivetline replays it and preserves its bytes. |
| Give a missing lock path without strict mode | Fresh resolution creates the named lock. |
| Use `--locked` or SDK `RequireLock: true` | An explicit, existing lock is required. |

The lock binds the recipe hash, target identity, platform, base reference, context hash, and exact package inventory. NuGet resolution also captures its restore lock. On replay, a missing archive, changed hash, or changed recipe or context stops the build. A newer or older package remains ineligible as a fallback.

NuGet's vulnerability audit is off, because an advisory published tomorrow must not stop the replay of today's lock. Scan the built image instead.

Version 1.6 also bakes the dependencies that the .NET SDK leaves out because its own framework carries them; a package loader needs them all. NuGet reports `NU1102` for such a package when an older lock lacks it.

A lock from before 1.6 therefore stops working when its recipe has such packages, or when its contract 1 base [shares its own projects](#host-packages). Delete the lock and resolve the recipe again.

To change inputs, write a new lock through a fresh build. Review the diff and retain the prior lock and receipt with their original artifacts.

## Host packages

Set `"useHostPackages": true` on a registry target with `packages` and either `nuGetConfig` or `packageFeed`. The SDK and CLI inspect a pinned platform manifest using Docker. They copy the dependency file from a stopped container without running the image. This requires registry access even during prepare and locked replay. Local base layouts and preselected inventories use the ordinary path.

Use labels under `io.valenceworks.image-profile.`. Set `contract` to `2`, `tfm` to the target framework and `deps` to the published file under `/app`, for example `/app/CShells.Host.deps.json`. Set `provided` to a comma-separated list of package IDs the host shares with extensions. Only the dependency file supplies versions. Contract 1 infers all package libraries from that file. From version 1.6 it also takes the host's own projects that `Nuplane:HostProvidedPackages` names in `appsettings.Production.json`, or else in `appsettings.json`, beside that file. A product that publishes those projects as packages would otherwise end up in the image twice.

NuGet gives a dependency that you don't name the lowest version its range allows. When you publish packages with your base image, that can be one without your latest fix. Set the label `versions` to a JSON file under `/app` that maps each package ID to the version for this image, for example `{"Example.Engine": "1.0.1"}`. Rivetline takes a dependency in exactly that version. The file adds no packages, and a version in the recipe wins. Rivetline reads this label from version 1.6.

Rivetline checks the declared versions against the graph, including transitive version ranges. Explicit roots remain in the image. Shared transitive packages stay in the NuGet lock and are omitted from the baked archives. The distribution lock records the supplied versions in `providedPackages`. Replay rejects changes to the host declaration or package graph.
