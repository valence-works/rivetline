# Find images and features in Studio

Open **Explore** in [local Studio](studio.md#start-studio). Start with an image if you know the host, a package if you know its ID, or a capability if you know what the application should do. Browsing leaves your recipes unchanged.

## Find a base image

1. Open **Images**. For public Docker Hub repositories, enter an organization or username such as `elsaworkflows` and choose **Browse repositories**. Select a repository and tag, or enter both under **Open a repository** and choose **Look up**. Leave the tag empty to browse tags.
2. For the Elsa example, look up `elsaworkflows/elsa-foundation-host` at `4.0.0-preview.3397`. Check the image digest and the separate Linux AMD64 and ARM64 digests against the publisher's record. Studio saves the immutable reference. Moving the tag later cannot change the saved base.
3. Choose **Register base image**, confirm the platforms and give the base a recognizable name. Confirm the application supports the host layout. An image manifest alone cannot establish compatibility.
4. Choose **Create recipe** on the saved image to start a single-host recipe. For a paired assembly, register the [Foundation Backend and Studio pair](studio.md#build-the-published-elsa-foundation-hosts-together) and use its capability as described below.

### Connect another registry

Choose **Connect registry**, select a provider and continue.

| Provider | What to enter |
| --- | --- |
| Docker Hub | Organization or username, plus a username and access token for private reads. Repository browsing lists public repositories. Open private repositories directly by path. |
| Azure Container Registry | Copy the registry login server from the Azure portal. Supply a service principal client ID and secret with read access. Enter a repository prefix if needed. |
| Other OCI registry | Enter a registry host without a scheme or path, an optional namespace and any required credentials. |

After saving, browse repositories or look up a known repository. Some accounts can pull without permission to list repositories. If browsing fails, enter the path directly. Azure connections use the login server you supply. Studio does not enumerate Azure subscriptions.

The local worker protects saved credentials. BuildKit needs its own pull access for private bases. Publishing requires separate write permission and an explicit [push action](studio.md#push-verified-images-to-a-container-registry).

## Find out what a package provides

In self-hosted Studio, [connect a mounted folder](studio.md#browse-a-mounted-folder) to explore packages on your worker. **Connected** means the worker could read the folder. If it becomes unavailable, check the mount and permissions, then choose **Retry search**.

For mounted folders and uploads, the totals count distinct package IDs, their versions and prerelease versions across the source. Search and paging only change the rows. If all matches are prereleases, **Show prerelease packages** keeps your search and reveals them. An empty folder and a search with no matches have separate messages.

1. Open **Packages**, choose a source or **Connect feed**, and search by ID or wildcard such as `Elsa.*`. Enable **Include prerelease versions** for preview feeds.
2. Select a package ID to inspect the displayed version. For another version, choose **Versions**, select the version and choose **Inspect package**.
3. Check the source, SHA-512, declared ACS contributions and host feature requirements. The worker reads bounded JSON metadata without loading package assemblies. An [application profile](studio.md#application-profiles) supplies the host manifest convention. A package can declare contributions, host features, both or neither.
4. Choose the next step that fits your goal.

| Goal | Action |
| --- | --- |
| Bake this package into a manual recipe | **Create recipe** carries over the source, ID and exact version. Review the resolved dependencies before building. |
| Reuse an existing mapping | **Review mapping** shows the profile's plan. **Use capability** starts a recipe with that capability selected for the matching host or host pair. The suggestion requires a matching ID, version and SHA-512 in the profile mapping. |
| Define a contribution | **Open in contribution editor** carries over the package. Use a declaration if present, choose the host features and resolve dependencies. Review package versions and sources before accepting the mapping. |

If a profile pins different bytes for the same package version, check the selected feed and publisher before proceeding. Studio skips that suggestion. An exact package match is still just one input to the composition review.

## Start from a capability

With an application profile installed or mounted, open **Capabilities** and search by feature, host, contribution or package. Inspect the profile's reference capability, registered pairs and saved capabilities. For an unmapped contribution, choose **Map to host**. For a mapped one, choose **Use in capability**. **Shared catalogs** lets you review imports from other publishers.

For the Foundation example, search for `Scheduling`, find **Run on a schedule** for the registered pair and select **Create recipe**. Name the recipe and review the plan for both Backend and Studio. Approve the reviewed composition, build and check both images in the receipt. Download the bundle to replay its lock with the [CLI](quickstart.md).

## Availability

The local worker supports registry browsing and package inspection. Host feature discovery and capability authoring require an [installed application bundle](studio.md#application-bundles) or mounted profile. In Cloud Preview, Explore uses the workspace's available bases and package sources. Registry discovery and application profile authoring remain local.
