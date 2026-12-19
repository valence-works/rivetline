# Find images and features in Studio

## What works today

Use the [local Studio worker](studio.md#start-studio) for this guide. Catalog authoring needs a mounted [application profile](studio.md#application-profiles). For the Elsa example, start with the [Foundation Backend and Studio pair](studio.md#build-the-published-elsa-foundation-hosts-together).

| I need to… | Where to start | What to check |
| --- | --- | --- |
| Add Scheduling to Core | **Host pairs** → **Register host pair** → **Run on a schedule** → **Save as preset** | Review the registered pair and its existing mapping. Check the planned changes for Backend and Studio before building. |
| Reuse an existing capability | **Shared catalogs** → **Review import** | Check the publisher, version, digest and required contributions. Confirm a mapping exists for your host. |
| See what a package provides | **Contributions** → **Create contribution** → **Host mapping** → enable **Map to…** → **Discover from package sources** | Choose a connected feed, use **Find packages**, choose an exact version and select **Inspect package**. Include prereleases for preview feeds. |
| Build on a different host | **Base images** → **Register base image** | Copy the digest-pinned image reference from the publisher. Confirm host layout and platform support. |
| Publish an image | **Container registries** → **Add registry** | Configure the destination and credentials on the worker. Use [the publishing guide](studio.md#push-verified-images-to-a-container-registry) before pushing. |

An inspected package can offer **Use declaration** for an ACS contribution. **Resolve dependencies** shows package versions and sources before **Use reviewed packages** replaces the current selections. A package might supply only native features, only declarations, or neither. Studio reads JSON without loading assemblies. An archive alone cannot tell you which host should activate a feature.

## Proposed guided flow

The following screens are a design proposal. They describe the next steps beyond the local worker above.

1. **Find a base image** from the recipe. Choose Docker Hub, Azure Container Registry or another OCI registry. Start with anonymous public browsing or a read-only connection. For Docker Hub, enter a namespace. For Azure, sign in with Microsoft Entra, select a subscription and registry, or enter its login server. Where repository listing is unavailable, accept an exact repository path.
2. **Choose a version**. Show tags with platform coverage and resolve the selected tag to a digest. Show the index and matching platform digests, with an explicit review when a tag moves. Keep existing recipes pinned. Offer a second host when the profile supports one. Ask for push credentials only when publishing.
3. **Explore packages** from the recipe or a package source. Search a feed first and inspect a selected version on demand. Show declared contributions, native features, required packages and supported settings alongside the source and hash. Distinguish metadata supplied by the publisher from locally authored mappings.
4. **Use in this recipe**. Prefer an existing compatible capability or mapping. Otherwise prefill a contribution draft from the declaration and offer compatible host features. Mark any missing host mapping and show what information the publisher must supply. Never infer compatibility from a package name.
5. **Review changes**. For each host, show additions, removals, packages already provided by the base, and unmapped requirements. Link each change back to its source. Run the existing Keelchart review, then save an immutable preset version or build. Keep credentials outside presets, locks and images. Runtime feeds remain a separate opt-in.

Start with package inspection directly from **Package sources** and a link into the existing contribution editor. This reuses the trusted-feed checks and ACS metadata readers. Next add registry browsing and digest selection. A background index can wait until repeated searches across large feeds justify its storage, refresh and permission costs.

See [Docker Hub API](https://docs.docker.com/reference/api/hub/latest/), [Azure authentication](https://learn.microsoft.com/en-us/azure/container-registry/container-registry-authentication), [Azure repository and catalog permissions](https://learn.microsoft.com/en-us/azure/container-registry/container-registry-rbac-built-in-roles-overview), [NuGet search](https://learn.microsoft.com/en-us/nuget/api/search-query-service-resource).
