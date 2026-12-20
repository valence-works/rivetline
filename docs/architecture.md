# Architecture

The CLI and C# SDK share one distribution builder. One request covers every named target in the recipe.

For a modular ASP.NET Core app, the distribution build prepares a local NuGet feed. The app’s startup integration uses that feed to load assemblies and enable features. See [Package a modular ASP.NET Core app](modular-apps.md) for the Dockerfile and runtime responsibilities.

```mermaid
flowchart LR
    CLI[".NET tool"] --> SDK["C# distribution builder"]
    Caller["Embedded .NET caller"] --> SDK
    Recipe["Recipe, context, optional lock"] --> SDK
    SDK --> Inputs["Resolve or verify inputs"]
    Inputs --> Buildx["Assemble each target with Buildx"]
    Buildx --> OCI["Verify OCI manifests, config and layers"]
    OCI --> Receipt["Commit one distribution receipt"]
```

## Build flow

1. **Read and stage.** Rivetline reads the recipe and any supplied lock, snapshots the assembly context, and establishes the complete target list.
2. **Resolve or verify.** A fresh build uses NuGet for package dependency resolution or verifies a consumer-supplied baked inventory. It records exact package versions, archive hashes, and base references in the lock. A replay checks the supplied lock against the recipe and inputs. A package mismatch stops the build before Docker assembly.
3. **Assemble.** Buildx runs each target’s Dockerfile with the selected base and verified package context. For a Nuplane host, the Dockerfile copies selected archives into an image directory that Nuplane treats as a local feed. Build steps run with networking disabled. Package restore and remote base lookup may need access to the configured sources.
4. **Verify.** Rivetline checks the output OCI descriptors, manifest, config, layers, declared sizes and digests before marking the distribution complete.
5. **Commit.** A successful build writes one OCI archive per target and atomically creates `build-receipt.json` after verification and workspace cleanup. Treat archives without the receipt as incomplete.

## What the receipt binds

- The application ID, version, input content hash, optional Git revision, recipe hash and lock hash.
- The Rivetline build version, .NET SDK, Buildx, selected builder, and reported BuildKit worker versions.
- The platform and selected platform-specific base digest for each target.
- The staged package inventory and SHA-512 archive hashes.
- Each OCI archive’s file name and SHA-256, image manifest digest, and image config digest.

The recipe or SDK caller may supply a Git reference. A declared revision alone cannot prove which files produced the images. See [application and Git](recipe-and-lock.md#application-and-git) for the hash inputs. Verify a receipt’s hashes when moving artifacts and bind the independently verified outputs to the consumer’s release record.

## Responsibilities

| Your product or platform | Rivetline |
| --- | --- |
| Select capabilities, host settings, and compatible targets. | Resolve or verify the declared package inputs and assemble the named artifacts. |
| Run acceptance tests and decide what ships. | Verify OCI integrity and commit the distribution receipt. |
| Publish, deploy, promote, or roll back. | Supply portable archives and the digests needed to hand them off. |

A lock preserves selected inputs. Rebuilds can differ at the byte level due to layer grouping, timestamps, or toolchain differences. For promotion, move the exact artifacts already qualified by their digests.
