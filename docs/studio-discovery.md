# Find images and features in Studio

Open **Explore** in [local Studio](studio.md#start-studio). Start with an image if you know the host, a package if you know its ID, a feature if you want to assemble a new capability, or a capability if you know what the application should do. Browsing leaves your recipes unchanged.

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

## Start a recipe with several packages

If manual composition is enabled, open **Explore → Packages**. Choose a feed and check the packages you want. Search and paging preserve your selection within that source. Use **Versions → Use this version** for a specific pin. Expand the selection count to review or remove items.

Select **Create recipe from selection**. The guide carries the source, IDs and exact versions into a draft. Choose a base and platform, then review the recipe. Studio keeps your choices separate for each source while you switch between them in Explore or within the draft. Only the active source supplies your direct selections. Leaving the page or reloading it clears unsaved changes.

### Trace a dependency

Use **Resolve dependencies with NuGet** to include the required archives. Studio enables it by default for a new recipe from a NuGet feed. Choose the framework your base host expects. Configure [trusted package sources](studio.md#review-a-private-package-and-its-public-dependencies) to let NuGet use other feeds for dependencies.

Choose **Review recipe** and filter by package name, role or source. Open a dependency to see one shortest path from a selected package, all immediate parents with their version constraints, and the archive’s SHA-512 hash. A package you selected directly still shows the other packages that require it. The list shows up to 20 results per page. **Approve resolution** covers the entire result across all pages and filters.

If NuGet cannot find a dependency, select **Set trusted dependency sources** on the failed review, check the package ID or prefix against its feed, save the rules, then select **Review dependencies**. This keeps your package selections. For a version conflict, use **Back** and select compatible package versions. Existing approvals keep their archived bytes until you explicitly resolve and approve a new set.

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
| Combine features from different packages | **Explore features** opens the matching profile package or preselects the inspected version for dependency review. |
| Define a contribution | **Open in contribution editor** carries over the package. Use a declaration if present, choose the host features and resolve dependencies. Review package versions and sources before accepting the mapping. |

If a profile pins different bytes for the same package version, check the selected feed and publisher before proceeding. Studio skips that suggestion. An exact package match is still just one input to the composition review.

## Review a suggested capability

Open **Capabilities → Suggest capabilities** with an application selected. In hosted Studio, use a custom application as a workspace owner.

1. Choose **Multiple hosts** and search for a behavior such as `User tasks`. Expand the explanation to see which features, packages and versions each host contributes.
2. Choose **Review**. If the exact set of contributions is already **In library**, choose **Inspect** to see it or **Customize** to start a separate capability.
3. Name the capability. Uncheck a contribution to leave it out, or choose **Adjust features** to add or remove individual features. Review the updated plan for each host, including any dependencies that remain necessary.
4. Choose **Approve and save** once the plan validates. This saves the capability and any new declarations to the library. Existing recipes stay unchanged. Choose **Create recipe** or **Create preset** to use it.

The confidence label explains why Studio grouped the features. Expand it to compare the hosts, contributions, package versions and group IDs. Confidence describes the grouping only. Dependency and host validation still run separately.

| Confidence | Evidence |
| --- | --- |
| High | Verified features declare a common group ID, or the contributions exactly match a capability in the library. |
| Medium | Studio found a complete mapping or inferred a group from matching names and, for unmapped features, package families. |
| Low | A feature stands alone without a mapping or ID, a mapping has inconsistent declarations, or there are competing choices. Review the features manually. |

In Application Designer, choose **Suggest capabilities** in an empty capability at **Map capabilities to hosts**. **Add to draft** fills in editable mappings. Review them before exporting the application.

### Declare related features in a package manifest

A package author can add `capabilityGroupId` to an individual feature’s `extensions` in the host manifest, such as `elsa-package.json`. This example shows one feature inside `features`.

```json
{
  "id": "Example.AssignWork",
  "displayName": "Assign work",
  "extensions": {
    "cshellsFeatureName": "AssignWork",
    "capabilityGroupId": "example.user-tasks"
  }
}
```

Give the Studio inbox feature the same `example.user-tasks` ID as the Backend feature. Studio suggests **User tasks** even when the features have different names and come from unrelated package families. Search for the ID to find the suggestion. Each feature can declare one ID, so a package can contribute to multiple capabilities.

Use a publisher prefix to avoid collisions. IDs are case-insensitive, up to 128 characters, with dot-separated segments. Start each segment with an ASCII letter or digit and use ASCII letters, digits, hyphens or underscores for the rest. Punctuation is significant. Studio ignores malformed IDs.

Studio groups verified IDs first. Features without a valid ID retain the existing name-based matching rules. Studio ignores host and role suffixes such as `Studio` and `Runtime` when comparing behavior names. For unmapped features it also checks the package family, so `Reports.Export.Runtime` and `Reports.Export.Studio` can pair. A name match never pulls an untagged feature into a declared group.

Existing contribution mappings stay intact. If only some features in a mapping declare an ID, or their IDs disagree, Studio presents the mapping separately for review. A group ID neither declares a dependency nor enables a feature. Use **Adjust features** to change the proposal before approval.

## Start with suggested contributions

Select an installed application, then open **Explore → Capabilities → Suggest contributions**. In hosted Studio, use a custom application as a workspace owner. You can also start from a package in **Explore → Packages** or an existing selection in **Explore → Features**.

1. Search for a behavior such as `user tasks`. Studio groups suggestions by host and package version. Expand the technical name to see required features and public switches.
2. Select behaviors on Backend and Studio. **Show selected** keeps your choices together across searches and hosts. When a known mapping spans several available features, **Select all** lets you review the group together.
3. Choose **Review contributions**. Check the names and decide which mappings to reuse. Studio proposes a new declaration when no existing mapping fits your selection. Selecting a broader mapping can add features, settings or files.
4. Name the capability and check the plan for each host. **Create capability** saves the validated definitions together. **Create recipe** starts with that capability selected. Review and save the recipe separately.

Suggestions use compatible, optional features from verified package manifests. An Elsa 4 package can supply `elsa-package.json` alone. Studio does not need `acs-contributions.json`. A suggestion is a starting point for review. Only the application author can determine which host behaviors belong together. Built-in and manually declared features remain available through the regular editor.

When designing a new application, Studio can flag a root file such as `elsa-package.json` if the configured file is missing. Choose **Use elsa-package.json**, then **Discover features** again to check that convention on all hosts. At **Map capabilities to hosts**, choose **Suggest contributions** inside a capability. **Add to capability** fills the draft with editable host mappings. Check required assets and settings before exporting.

## Understand automatic dependencies

When you discover a pinned host, Studio reads its single shell and feature map with CShells. Discovery checks the map and reports missing named values in shell configuration. It keeps the original profile intact. Feature availability and settings that depend on the final catalog still need verification on the target host.

New workspaces use CShells 0.0.36 for both inspection and the stock host. A shell can declare `"Values": {"Route": "demo"}` and use `"$value:Route"` for its routing path. Studio keeps the reference in the exported settings. The stock host resolves it during startup.

Studio follows each selected feature’s required features on the same host. It includes their pinned provider packages and follows the reviewed NuGet dependency graph. A feature supplied by the base image needs no additional package. Optional requirements remain optional. Studio does not activate the rest of a capability just because it shares a package.

In **Review host plan**, expand **Automatically included** to see each new requirement, what requested it and which package provides it. Expand **Added packages** for the complete package change. For example, Elsa’s **Reusable Graph release verification** requires **WorkflowReleaseRuntime**, which requires **WorkflowReleaseVerification**, which needs **WorkflowReleaseTransport**. Two pinned release packages provide those three features.

Studio checks the catalog during discovery, application import and package review. Findings for unused features can be reviewed without selecting them. The worker checks the actual selection again before saving or building.

- For a missing primary-host provider, choose **Find package**, select the source and **Scan packages**. Review one compatible provider, resolve the package set and choose **Use reviewed packages**. Returning to the feature list keeps your selection. Additional hosts use the application’s pinned inventory and require an updated bundle.
- If two packages provide the same feature, choose one in the package list and resolve again. For cycles or version mismatches, use a corrected compatible package. For conflicting features, remove one selection or choose a narrower mapping.
- **Remove requesting feature** returns to the remaining selections. **Back to features** lets you adjust them yourself.

A successful review verifies declared requirements. Runtime smoke checks can still uncover dependencies that authors omitted from manifests.

## Create a capability from features

Open **Explore → Features** on a local worker with an [application profile](studio.md#application-profiles). Studio lists the primary host and any additional hosts enabled by the application. Use **Filter by host** to narrow the list. It reads package metadata without loading assemblies. Browsing does not scan every archive on your connected feeds.

1. Search for a behavior, package, setting or mapped contribution. Expand a package name to see the host feature ID, requirements and package hash. **Enabled** means the baseline already includes the feature.
2. Select features across searches and pages. **Selected only** shows the full selection. For example, with the [Elsa Core starter](../examples/elsa-core/README.md), select **Kernel Activities Scheduling** and **Workflows Runtime User Tasks and Forms API**.
3. Choose **Review selection**. Name the capability, for example **Scheduled handoffs**. Check **Timer activity** and **Task inbox and forms API**. The first supplies the scheduling assembly. The second requires **Wait for a user task**, which sets `ActorUserTaskWaits` on a different feature. The server changes and the Studio target stays at its baseline.
4. Review the suggested contributions. Studio prefers a mapping whose direct features are all selected. Check **View existing mapping** for additional settings and files. A wider mapping explicitly lists the extra features. Without a match, Studio suggests a new contribution for that feature. Open **Edit declaration and mapping** to adjust the identifier, description, public Boolean settings and eligible assembly. New declarations share the capability version.
5. Check the combined host plan, including dependencies, packages, settings and files. **Back to features** lets you adjust the selection. Resolve identifier conflicts or planner errors before saving. For custom requirements between contributions, use the contribution editor first.
6. Choose **Create capability**. Studio validates the same plan again and saves the capability and new contributions together. Select **Create recipe** or **Create preset** to use it immediately. Existing recipes stay unchanged. Review and test application behavior before release.

### Create a capability for two hosts

With a [multi-host profile](studio.md#multi-host-capabilities), **Explore → Features** lets you select features from several hosts in the same review. This example assumes a compatible Elsa Core application with the optional User Tasks packages available and support for the Create User Task activity. The older server-only starter has a different inventory.

1. Search for `UserTask`. Select the following three features. You can also use **Browse feed**, enable prereleases and choose **Scan packages**. Expand each matching result and check **Include on Backend** or **Include on Elsa Studio**.

   | Target | Feature | Purpose |
   | --- | --- | --- |
   | Backend | `UserTasksRuntime` | Pause a workflow and resume it after a response |
   | Backend | `WorkflowsRuntimeKernelUserTasksApi` | Serve tasks and forms |
   | Elsa Studio | `UserTasksStudio` | Show the inbox, reusable forms and task editor |

2. From the feed, choose **View selection**. Choose **Review selection** and name the capability **User Tasks**. Reuse matching contributions when available. When creating the runtime contribution for a Backend that loads separate activity assemblies, open **Edit declaration and mapping** and stage `Elsa.UserTasks.dll`. The host must recognize the activity version.
3. Check both host plans. On the paired Core example, Keelchart adds the archive persistence feature as a dependency. The Backend gains `Elsa.UserTasks` and Studio gains `Elsa.Studio.UserTasks`. The API and persistence packages are already part of Core.
4. Choose **Create capability**. In **Presets → Create preset**, select **Elsa Core** and check **User Tasks**. Clear it to compare the original hosts, then select it again and save the preset. Create a recipe, review both hosts and approve the build.
5. Start both images with the Backend configured for sign-in and Studio pointed at it. Open **User tasks**, submit a response and verify the corresponding workflow branch ran once.

After a publisher saves this mapping, recipe authors only need the **User Tasks** checkbox. A server feature name alone cannot identify its intended client.

### Browse features across a feed

Choose **Browse feed** in **Explore → Features** to see declarations for other runtimes alongside the current host.
Select a source, optionally filter by package name and turn on **Include prereleases** for preview feeds.
Choose **Scan packages** to inspect and cache the latest listed version of each package in up to 25 pages
(500 packages). Stop at any time. A partial result lists inspection issues or asks you to narrow the package filter.
Search the results by feature, category or package and filter by runtime. Expand a row to compare its full manifest ID,
host feature name, requirements, package version and hash. Different packages can reuse a host feature name.

**Include on** appears when the feature, runtime, manifest ID, package ID, version and SHA-512 match a staged host package. For other primary-host packages, **Review package** opens dependency review and checks the inspected hash. An additional host needs an updated application inventory before it can use a new package version.
Runtime support alone does not establish compatibility with the pinned host. Browsing leaves the host’s inventory
and your existing selection intact. **Back to host** returns to the current selection.

### Include a package from a connected source

Choose **Add packages**. Select exact versions from one source and choose **Resolve packages**. Dependencies can come from other trusted sources according to the workspace rules. Studio uses the versions and archives that are already in the application, so those packages need no source rule. Check each version, source and SHA-512 before choosing **Use reviewed packages**. You can combine these features with the mounted inventory. A new mapping from an external package includes the entire reviewed package graph, even if you select only one feature. Keep the root selection small.

To change the graph, open **Add packages** again. Keep the same bytes for previously selected features or remove them first. If a package needs another version than the application contains, Studio refuses it. Choose a compatible version. A package without a compatible feature manifest can still be used in a manual recipe.

The profile determines the primary host and the available targets. For a separately registered host pair, use its own reviewed mappings. A successful plan checks composition. It cannot certify application behavior or infer a matching user interface for a server API.

### Where publishers should put metadata

Keep the technical facts in the package that implements the feature. Generate the manifest from the module at pack time. The [Elsa profile](../examples/elsa-core/application.json) reads `elsa-package.json` at the archive root. Studio uses schema version `1.0`, the package identity, stable feature IDs, `extensions.cshellsFeatureName`, display text, runtime compatibility, required feature dependencies and public Boolean settings. Keep secrets out of the manifest.

Keep product choices in a versioned publisher catalog. A contribution describes a behavior, a capability groups behaviors and a preset selects a starting composition. Their host mappings choose concrete features, packages, settings and files for a particular host revision. A publisher can optionally ship portable declarations in a root `acs-contributions.json` array without host bindings. The contribution editor can import those declarations. The feature browser suggests reuse from known mappings and leaves new behavior names open for review.

## Start from a capability

With an application profile installed or mounted, open **Capabilities** and search by feature, host, contribution or package. Inspect the profile's reference capability, registered pairs and saved capabilities. For an unmapped contribution, choose **Map to host**. For a mapped one, choose **Use in capability**. **Shared catalogs** lets you review imports from other publishers.

For the Foundation example, search for `Scheduling`, find **Run on a schedule** for the registered pair and select **Create recipe**. Name the recipe and review the plan for both Backend and Studio. Approve the reviewed composition, build and check both images in the receipt. Download the bundle to replay its lock with the [CLI](quickstart.md).

## Availability

The local worker supports registry browsing and package inspection. Host feature discovery and capability authoring require an [installed application bundle](studio.md#application-bundles) or mounted profile. In Cloud Preview, Explore uses the workspace's available bases and package sources. Registry discovery and application profile authoring remain local.
