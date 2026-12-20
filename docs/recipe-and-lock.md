# Recipes and locks

A recipe declares what to build. A distribution lock records the resolved inputs for every target. The build receipt records which artifacts a completed run produced.

## Recipe fields

The root object has `schemaVersion: 1`, a `source` with an HTTPS `repository` and an exact Git `revision` or `"git"`, and a non-empty `targets` array. Use a unique lowercase target name for each output. Each target has a Linux `platform` such as `linux/amd64` or `linux/arm64`.

| Target field | Purpose |
| --- | --- |
| `name`, `platform` | Select the output name and the Linux platform. |
| `baseImage` | A registry image reference. Prefer a digest for reviewed inputs. |
| `baseLayout` | Optional path to a local OCI image layout. Pair it with a base image reference pinned by digest. |
| `context` | Input directory. Provide a Dockerfile or a declarative assembly plan. |
| `packages` | Optional direct NuGet package IDs and version selections. |
| `nuGetConfig` | Explicit NuGet configuration for package resolution. Use this or `packageFeed`. |
| `packageFeed` | Local directory containing NuGet archives. Also supplies the files for `packageInventory`. |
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

### Load local images

`--load` requires Skopeo and Docker. It imports the verified archives after all targets build and reads back each Docker configuration digest before committing the success receipt. Use `--tag target=repository:tag` once per custom tag. Defaults use the target name and first 12 revision characters. Use distinct tags on shared daemons. Import can replace those local tags and a failed multi-image import can leave earlier tags in Docker. Require a successful receipt before using them. No registry push is performed.

SDK callers can set `Revision`, `Load` and `Tags` on `DistributionBuildRequest`. The original constructor and file-based recipe API remain compatible.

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

To change inputs, write a new lock through a fresh build. Review the diff and retain the prior lock and receipt with their original artifacts.
