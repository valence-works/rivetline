# Recipes and locks

A recipe declares what to build. A distribution lock records the resolved inputs for every target. The build receipt records which artifacts a completed run produced.

## Recipe fields

The root object requires `schemaVersion: 1` and a non-empty `targets` array. The `application` and `source` fields are optional. Use a unique lowercase target name for each output. Each target has a Linux `platform` such as `linux/amd64` or `linux/arm64`.

| Target field | Purpose |
| --- | --- |
| `name`, `platform` | Select the output name and the Linux platform. |
| `baseImage` | A registry image reference. Prefer a digest for reviewed inputs. |
| `baseLayout` | Optional path to a local OCI image layout. Pair it with a base image reference pinned by digest. |
| `context` | Path to a directory with a Dockerfile and assembly inputs. |
| `packages` | Optional direct NuGet package IDs and version selections. |
| `nuGetConfig` | Explicit NuGet configuration for package resolution. Use this or `packageFeed`. |
| `packageFeed` | Local directory containing NuGet archives. Also supplies the files for `packageInventory`. |
| `packageInventory` | Optional path to an already selected Nuplane 2.0 inventory. Use with `packageFeed` and omit `packages`. |
| `allowPrerelease` | Enable prerelease package versions. Defaults to false. |
| `targetFramework` | Framework for NuGet resolution. Defaults to `net10.0`. |

Paths in the recipe are relative to the recipe file. Keep the output and lock outside the input directories. Use a trusted Dockerfile and context. The Dockerfile uses a single `FROM rivetline-base` and Docker’s bundled frontend. Rivetline supplies the selected base and makes verified staged archives available in the named `rivetline-packages` build context. The Dockerfile decides which files land in the image.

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

If you have a Git reference, add a root-level `source` with an HTTPS `repository` and a full lowercase 40- or 64-digit hexadecimal `revision`. Omit credentials, query strings and fragments. The SDK also accepts a [caller-supplied checkout](sdk.md#application-and-git) for builds from a connected repository. No Git client is required for a standalone SDK build.

Older tools that require `source` and reject unknown fields cannot read these new recipes. Use the CLI from the same revision as Studio for local testing. Existing version 1 recipes and their locks remain valid.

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
