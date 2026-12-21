# Rivetline documentation

Rivetline builds Docker images for modular ASP.NET Core apps. Use its .NET tool or C# SDK to bake a chosen set of NuGet packages into a host image. At startup, Nuplane loads assemblies from the baked feed and CShells enables the features configured for each shell.

The same builder can assemble one or more Linux images from a recipe. It captures the selected inputs in a distribution lock, verifies the exported OCI archives, and writes one receipt when the whole build succeeds.

The SDK and .NET tool share a [version and release process](publishing.md). The quickstart uses an isolated local feed so you can test the exact checkout before publication.

## Start here

| Guide | What it covers |
| --- | --- |
| [Studio](studio.md) | Create a recipe, review a preset and export a CI bundle. |
| [Find images and features](studio-discovery.md) | Find package declarations, host mappings and pinned images. |
| [Cloud Preview](studio-cloud.md) | Understand the hosted workspace and its limits. |
| [Quickstart](quickstart.md) | Pack the tool locally, build a small image, and replay the generated lock. |
| [Modular ASP.NET Core apps](modular-apps.md) | Bake a NuGet feed into your image and configure startup with Nuplane and CShells. |
| [Recipes and locks](recipe-and-lock.md) | Specify targets, Linux platforms, base images, package sources, and locked replay. |
| [Use the C# SDK](sdk.md) | Embed the builder, retain the lock and receipt, and handle failures and progress. |
| [Architecture](architecture.md) | Follow the inputs through NuGet, Buildx, OCI verification, and the final receipt. |
| [CI and troubleshooting](ci-and-troubleshooting.md) | Qualify outputs, diagnose failures, and promote the exact archives that passed. |

The SDK and .NET tool use the same builder. Choose the tool for shell scripts or CI, and use the SDK when a .NET application owns the build job.

## What you can build

- **An application pair.** Name a server and UI image in one recipe. Give each its own base, context, and package inventory, then test the resulting images together. Elsa Core is an example of this pattern.
- **Editions from one app.** Bake a messaging package into an edition of your app and enable its feature in shell settings. Lock and qualify each edition as its own image.
- **An embedded build worker.** Call the SDK from a .NET application, retain the returned lock with the build record, and use the receipt to identify the outputs. The hosted [non-Elsa SDK example](https://github.com/valence-works/rivetline/actions/runs/49617262633) demonstrates this path on native Linux AMD64 and ARM64.

See [CI and troubleshooting](ci-and-troubleshooting.md#qualification-status) for the scope of the Elsa evidence and the producer cutover hold.

## Feature freeze

As of 21 December 2026, private NuGet feeds complete the current Studio Preview scope. Keep new features on hold until the product owner reopens the roadmap. Continue fixes, security work, usability improvements within existing journeys, documentation and verification. Record where customers get stuck before proposing additions.
