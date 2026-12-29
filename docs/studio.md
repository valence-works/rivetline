# Rivetline Studio

Manage recipes, pinned base images, NuGet package sources, and image builds. Studio and its build worker use the same Rivetline SDK as the CLI.

Looking for a base image, package feature or host mapping? See [Find images and features](studio-discovery.md).

## Start Studio

From the Rivetline checkout, with a running Docker engine and Docker Compose:

```bash
docker compose up --build -d
```

Open [http://127.0.0.1:5187](http://127.0.0.1:5187). For a Docker engine with a custom Unix socket, point Compose at the active socket:

```bash
export DOCKER_SOCKET="$(docker context inspect --format '{{.Endpoints.docker.Host}}' | sed 's|^unix://||')"
docker compose up --build -d
```

Studio listens on loopback. The Compose worker has access to the selected Docker engine. Use this milestone on a trusted local workstation. Both services run from images built from the checkout. The sample uses the pinned [stock CShells Host release](https://github.com/valence-works/cshells/tree/main/host), which is available for Linux AMD64 and ARM64.

New workspaces pin CShells Host 0.0.36. Existing recipes retain their workspace's original digest. Restore a backup into an empty workspace to keep its stock host. Studio refuses to mix built-in digests. To upgrade explicitly, register `ghcr.io/valence-works/cshells-host@sha256:a04eab6fbe45d1c0b8c68b24513324d20648b5abe5f389b9ecb90b1538eec059` and select it for the recipe. Studio keeps the startup settings while you switch hosts. Choose **Baked packages only** to remove them explicitly. For older startup-enabled images, replay the original exported bundle or select the new host. Studio now writes only the startup policy and uses the executable in the base image.

Editions and build results persist in `.artifacts/studio-workspace` by default. Set `RIVETLINE_WORKSPACE` to choose another folder or `RIVETLINE_STUDIO_PORT` to choose another port. `docker compose down` stops Studio and its worker.

## Hosting modes

Studio uses CShells to discover compiled C# features and order their dependencies once at startup. Each process runs one mode with one ASP.NET Core service provider. Compose starts the local web app and worker separately so only the worker needs Docker access.

| Process | Startup setting | Features |
| --- | --- | --- |
| Local web app | Default | `Studio.Local` serves the UI and forwards API calls to the worker |
| Local worker | `RIVETLINE_STUDIO_WORKER=true` | `Studio.Worker` adds local builds to `Studio.Core` |
| Catalog service | `RIVETLINE_CATALOG_HOST=true` | `Studio.Catalog` serves shared catalogs independently |
| Hosted web app | `Cloud__Enabled=true` | `Studio.Cloud` requires `Studio.Core` and `Studio.Entitlements` |

Enabling more than one mode in a process stops startup. The `run-cloud-build` command still runs a single prepared job outside the web host. The [Preview limits](studio-cloud.md#preview-limits) apply only to hosted Studio. The local Docker experience, SDK and CLI require no plan or billing service.

The hosting features live in [Hosting](../src/ValenceWorks.Rivetline.Studio/Hosting). The [Entitlements feature](../src/ValenceWorks.Rivetline.Studio/Entitlements/EntitlementsFeature.cs) owns the policy. Workspace access, trusted sources, platform support and backup safety remain responsibilities of the host and workspace.

Run `dotnet run --project tests/StudioChecks` to check the feature combinations and quota boundaries. For the cloud startup and concurrency checks, set `RIVETLINE_CHECK_DATABASE` to an Npgsql connection string for a disposable PostgreSQL database named `rivetline_checks` on `127.0.0.1`. The checks create the Studio schema and sample records. Studio CI runs both sets of checks.

### Optional worker features

Set the following variables in the Compose project’s `.env` file. The local worker selects these CShells features independently at startup. The hosted app and standalone catalog ignore these switches.

| Feature | Environment variable | Default | What it enables |
| --- | --- | --- | --- |
| `Studio.GitSync` | `RIVETLINE_GIT_SYNC` | `false` | [Link a Git repository](#work-with-recipes-in-git), read recipes and commit edits |
| `Studio.RegistryPublishing` | `RIVETLINE_REGISTRY_PUBLISHING` | `true` | Connect and browse registries, push verified images and use **Build & Push** |
| `Studio.ApplicationBundles` | `RIVETLINE_APPLICATION_BUNDLES` | `true` | [Create, review and install application bundles](#application-bundles) |
| `Studio.RuntimeValidation` | `RIVETLINE_RUNTIME_VALIDATION` | `true` | Run an optional readiness check when the active application profile defines one |

For example, to work from Git and leave image publishing and runtime checks to CI, use these settings in `.env`.

```dotenv
RIVETLINE_GIT_SYNC=true
RIVETLINE_REGISTRY_PUBLISHING=false
RIVETLINE_RUNTIME_VALIDATION=false
```

Finish any active jobs before applying changes. Run `docker compose up --build -d` and refresh Studio. Disabled features have no worker endpoints, and Studio hides their actions. Saved connections and previous build results remain available on disk. A restart marks unfinished pushes and checks as interrupted and never retries a push automatically.

You can still create recipes, register base images by digest, build locally and download OCI archives, receipts, locks and CI bundles with all four features disabled.

## Recipe templates

A template is a named starting point for the recipe wizard. It refers to a preset, registered host pair or base image. Changing a template leaves saved recipes, package locks and build approvals intact.

### Choose what appears in Create recipe

1. Open **Administration → Recipe templates**. On a local worker, the operator can manage the list. In a cloud workspace, this requires the owner role.
2. Select **Add template**, choose an input, and enter a name and a short description. Each input has one card. You can also select **Use as recipe template** on a preset to add it or edit its existing card.
3. Check **Recommend and preselect this template** to make it the default selection. The arrows control display order independently. With no available recommendation, the first visible card is selected.
4. Use **Shown** to hide a card. You can remove a workspace addition from its **Edit** dialog. Hide a host default to keep it out of the wizard.
5. Turn off **Allow starting from scratch** to hide the manual entry point. Keep at least one usable card when doing this. **Preview** shows the first step of the real wizard without starting a recipe.

Changes save immediately. If another administrator changes the list, reload before editing again. Unavailable inputs stay out of the wizard. Restore an archived image or reconnect its matching profile and pinned inputs to bring a card back.

### Configure templates on the host

A fresh installation offers Hello and manual creation. An application-specific installation can supply its own [application profile](#application-profiles). With no `items` setting, Studio uses the installed bundle’s templates or discovers the mounted profile, registered host pairs and saved presets. Set `items` to an ordered array for a curated list. The Hello sample is controlled separately.

For example, save this as `templates.json` to start with the stock CShells host and your own packages. Connect a package source before creating a recipe.

```json
{
  "recipeTemplates": {
    "includeSamples": false,
    "allowManualComposition": true,
    "allowWorkspaceTemplates": true,
    "items": [
      {
        "baseImage": "00000000-0000-0000-0000-000000000000",
        "name": "Team service",
        "description": "Choose the packages to bake into our CShells host.",
        "recommended": true
      }
    ]
  }
}
```

```bash
RIVETLINE_RECIPE_TEMPLATES="$PWD/templates.json" docker compose up -d --build --force-recreate worker
```

Compose mounts this file read-only on the worker. The [default file](../examples/recipe-templates.json) leaves automatic discovery on. For a directly hosted worker or cloud web app, use the `RecipeTemplates` configuration section or set `RIVETLINE_RECIPE_TEMPLATES` to a file path inside the process. Restart after changing host configuration.

Choose exactly one reference per item.

| Field | Value |
| --- | --- |
| `baseImage` | A registered image ID or its full registry reference pinned by SHA-256. The all-zero ID selects the stock host. |
| `preset` | The active profile's preset ID or a saved preset key such as `team.reports@1.0.0` |
| `pair` | The ID of a registered host pair matching the active application profile |

Profile-based presets and host pairs currently require the local worker. Cloud workspaces can use base images and the optional sample. A template only references existing inputs. Supplying a name does not install an application or import packages.

Set `includeSamples` to `false` to remove Hello from the new-recipe choices and shortcuts. Set `allowManualComposition` to `false` to require a starting point in the wizard. Set `allowWorkspaceTemplates` to `false` to prevent administrators from adding cards beyond the host list. They can still change presentation, visibility, order and recommendation. These settings curate the creation experience. Feed and image permissions, existing recipes and build policies remain independent.

## Create and edit recipes

In an empty workspace, **Recipes** offers a guided [Hello sample](#start-with-the-hello-sample), [package discovery](studio-discovery.md#find-out-what-a-package-provides) and a link to [Git repositories](#work-with-recipes-in-git) when those features are available. Choosing a starting point leaves the workspace unchanged until you save.

1. Open **Recipes → Create recipe**. Pick a starting point and choose **Continue**. The available [recipe templates](#recipe-templates) depend on the host and workspace. When manual creation is enabled, choose **Choose your own base image and packages**.
2. Name the recipe. For a preset, select optional capabilities. Expand **Preview images and packages** to see how the selection affects the hosts. For a manual recipe, choose the base, platform, source and packages. Startup downloads are opt-in.
3. Choose **Review recipe**. Check each image or approve the resolved NuGet graph when prompted. **Back** keeps your changes while you stay in the guide. **Save recipe** opens the overview. Saving alone never builds or publishes an image.
4. Choose **Review build** on the overview to check the plan before starting a build. Use **Edit recipe** to change it, then **Save changes** or **Cancel**. **More actions** lets you create a variant or move the recipe to Trash.

On smaller screens, open **Menu** to navigate. **Library → Host setup** groups host definitions, host pairs, host mappings and shared catalogs. **Administration → Connections** groups package sources and container registries. The available sections depend on the workspace. The theme switch in the top bar remembers your light or chalkboard preference in this browser.

### Save a recipe while dependencies are unresolved

Choose **Save draft** while editing a manual recipe or after a failed dependency review. Each image still needs a base, platform, source and at least one selected package. Studio keeps the selected versions, target framework, startup and shell settings, and approvals that still match their images. You can leave **Resolve dependencies with NuGet** on.

Open the **Draft** in **Recipes**. Images marked **Needs review** block building the entire recipe, including **Build & Push**. Choose **Review dependencies** to retry, or **Edit recipe** to change the inputs. If a dependency has no source rule, [find missing packages](#find-missing-packages-for-one-image). Approve each outstanding review and choose **Save changes**. **Review build** then becomes available. Existing builds keep their original inputs and results.

### Build several images from one manual recipe

Open **Recipes**, select an existing manual recipe and choose **Edit recipe → Add image**. You can also add images while creating a new recipe. Studio keeps the first image’s settings and suggests a name from the recipe name.

1. Give each image a unique output name, such as `backend` or `studio`. On the overview, choose **Edit studio** to focus on that image. Switch to **backend** to check its inputs. Switching keeps your edits in memory and shows the approval state of each image. **Back to recipe** returns to the shared name and image list. Save the whole recipe to keep your changes after leaving the page.
2. Choose a pinned base, platform, package source and at least one package for each image. Configure dependency resolution, startup packages and shell settings separately for each host. Manual images use the standard CShells host layout. For custom paths or capability mappings, use [Application Designer](#create-an-application-from-base-images-and-feeds).
3. Select **Review recipe** and approve each requested NuGet resolution. Save the recipe, then select **Review build → Build 2 images** for a pair. **Remove** affects only the draft until you save it. Previous builds keep their original outputs.
4. Download the two OCI archives, one shared lock and one build receipt. The CI bundle replays the full recipe. When local registry publishing is enabled, **Build & Push** offers a separate repository for each image.

Workspace backups use schema version 3 when they contain drafts, version 2 for named images without drafts, and version 1 otherwise. Older readers reject newer formats to protect unresolved dependencies and additional images. Studio imports all three versions.

## Application bundles

Use **Administration → Application** to add an application to a generic local Studio. An application ZIP carries its own templates, presets, capabilities, contributions, host mappings, package archives and build contexts. A base can travel inside the ZIP as an OCI layout or be referenced by an immutable registry digest. Installing leaves your manual recipes, connections and build history in place.

### Create an application from base images and feeds

Use an empty [local worker with a trusted planner](#prepare-a-generic-local-worker). A workspace can have one installed application. You can check and download a design without installing it. If you already have an installed application or a prepared folder, use **Create bundle**.

#### Save and reuse a Nuplane + CShells host

A base image is the starting container. A **host definition** tells Studio how that container expects to receive packages and shell configuration. A single application can use several definitions, for example an API and a web front end. You can manage the library on a local worker with application bundles enabled, even before connecting the planner.

1. Open **Library → Host setup → Host definitions → Create host definition**. Give the host a name. Studio suggests an ID and runtime kind. Change the runtime kind if your packages declare a different one.
2. Select your Linux platform and a base image. You can use **Stock CShells Host**, choose a saved image or paste a repository pinned with `@sha256`. Use **Find an image in a registry** to look up a digest. The image must already run Nuplane and CShells.
3. For the stock image, keep the defaults under **Shell and package locations**. For a custom host, match the shell name, location of `shells.json`, Nuplane profile directory, package folder, baked feed name and desired package file. Paths are relative to the image root.
4. Select **Choose inputs**. Select a package source and exact versions, or leave package selection for later. For dependencies on other feeds, configure [trusted package sources](#review-a-private-package-and-its-public-dependencies) first. Use **Features built into the image** for features already in the base.
5. Studio reads compatible CShells feature names from the package manifest. For a package without that file, expand **Packages without a feature manifest** and enter its exact CShells feature names. These are declarations you supply. Studio never loads the assembly to check them. Test the built image.
6. Studio includes transitive dependencies by default. If your pinned image already supplies a library, expand **Dependencies supplied by the base image → Review dependencies**. Check only the exact versions the base provides. Studio omits that branch of the dependency graph and retains shared packages needed by other paths. A different resolved version requires another review. Changing the base, platform or package selection clears these choices.
7. Optionally add an HTTP readiness check. Choose **Review definition**, give the library entry a name, then **Save host definition**.
8. Select **Use in application** on a clean worker with a trusted planner. In **Hosts**, you can add another saved host with **Use definition**. Choose distinct IDs and names. The hosts share one platform and manifest filename, and the application can check one readiness endpoint. Continue through the [application designer](#design-from-scratch) to select capabilities, review presets and download the bundle. Git is optional.

For example, the stock host can run the [Hello package](../examples/StudioHello). Choose `Nuplane.ImageBuilder.Examples.Hello` version `0.1.0-preview.2` from your source with prereleases shown. Enter `Hello` under **Packages without a feature manifest**. With the stock image used in this repository, mark `CShells.AspNetCore.Abstractions 0.0.31` as supplied by the base. Leave **Hello** unchecked on **Baseline**, then map it to a contribution in a **Greeting** capability. The extended preset serves `GET /hello` with the stock shell defaults. Confirm your own base contains compatible assemblies before reusing this selection.

Open a saved entry to **Edit definition**, **Duplicate** or **Move to Trash**. You can also select multiple entries in the list and restore them from Trash. The designer takes a copy and resolves packages again. Changing a definition leaves installed applications, existing recipes and downloaded bundles unchanged. A workspace backup carries the editable definitions. An application bundle carries the assembled configuration for its recipient.

For hosts that need custom build instructions or additional startup files, use a [known image](#start-with-a-known-image). Those operator-managed definitions remain read-only.

#### Design from scratch

Open **Administration → Application → Design from scratch**. The designer writes the application profile, Keelchart declarations, host contexts and recipe for you. It works with images that read CShells configuration and a baked Nuplane directory. You need to know which paths and runtime kinds the images use. Generated hosts load whole packages through Nuplane. If a host needs a DLL copied separately, supply a profile with a primary host context that copies those assets.

1. **Application** — Name the application, confirm its suggested ID and version, and select a Linux platform. You can complete the entire wizard without Git.
2. **Hosts** — Add up to 16 hosts. Each host produces one image. Select a saved base or paste its pinned registry reference. Set the runtime kind to match the package metadata and choose the primary host. Under **Shell and package locations**, match the shell name, directories, baked feed name, package folder and desired file to the image. Paths start at the image root and omit the leading slash.
3. **Inputs** — Set the manifest filename used by your packages. Choose a source per host, browse packages and select exact versions. Use **Manage package sources** in a separate tab and **Refresh sources** to add connections without leaving the designer. Configure trusted rules for transitive packages. You can also list features already present in an image by their exact CShells names. The optional readiness check targets one HTTP endpoint. **Discover features** registers new image pins and resolves packages for .NET 10. Connections and pins remain if you cancel.
4. **Baseline** — Select features to enable in every preset. Leave at least one feature available for a capability. Review package versions and sources by host. A listed built-in feature is your declaration about the image. Verify its behavior at runtime.
5. **Mappings** — Name a capability, such as **Order processing**. Add one contribution for **Accept orders** on the API host and another for **View orders** on the web host. Select the corresponding features on each host. Each mapping includes the reviewed transitive packages it needs. Use **Add capability** for independent choices such as **Auditing**.
6. **Presets** — Name the baseline and the preset that adds the first capability. Both become recipe templates. If you defined more capabilities, use **Add preset** to offer combinations such as **Orders with auditing**.
7. **Review** — Check the hosts, image digests, package changes and mappings. If you have [linked repositories](#work-with-recipes-in-git), you can select a branch for this application under **Build record**. **Check and export** records the selected branch’s current commit, runs the planner and verifies the ZIP. A disconnected branch or a failed lookup stops export until you choose another branch or clear the selection. A host definition can also supply its own source. **Download bundle** saves a portable copy. **Review installation** installs those same bytes after confirmation. Create a recipe from a template and approve its host changes before building.

Open a completed build and look under **Build record** for the application ID, version, [content hash](recipe-and-lock.md#application-and-git) and any Git reference. The Git selection records a snapshot at export. It does not publish the design or follow later changes to the branch. A portable bundle keeps the URL and commit without storing Git credentials. Manual recipes outside an application use their recipe ID and a version derived from the content hash. An older installed bundle may require a new composition review when Studio adds its identity to the build recipe.

The wizard keeps your choices while you use **Back**. Download the bundle before reloading or leaving. The ZIP contains the selected package inventory, including optional packages. It excludes feed credentials. Share it only where you have permission to redistribute those packages. Keep registry access available to pull the digest-pinned bases.

After installing a Designer bundle, use **Explore → Features** to create more contributions. Studio follows the package dependencies reviewed for each host, even on a different machine. For example, selecting a web feature adds its shared library to the web image and leaves the API unchanged. If an older Designer bundle lacks this information, its existing presets still work. Discover the packages again in the Designer and export a new bundle before creating contributions from optional packages.

For a disposable local check, run `python3 tests/test_studio_custom_application.py http://127.0.0.1:5187` with Playwright available to Node. It creates a private test feed, installs an application and checks a shared dependency across two hosts. Add `--build` to build three Linux ARM64 image pairs. The test packages contain synthetic metadata for assembly checks.

#### Start with a known image

Choose **Create application** under **Start with a known image** when the application needs specialized startup files, assembly destinations or build instructions. The worker matches an image digest to an operator-supplied host definition. Studio reads feature declarations directly from verified packages. It never executes a package to discover its features.

#### Walkthrough for Elsa 4

1. Open **Administration → Application → Create application**. Under **Pinned base image**, paste the published Foundation image below or select it from your saved images. Choose **Find compatible hosts**.

   ```text
   docker.io/elsaworkflows/elsa-foundation-host@sha256:ee76cc5d39274a05951f27869e5a05efef380b20e667e2bb604e822e99e575af
   ```

2. Check the Server and Elsa Studio targets. The companion image is `docker.io/elsaworkflows/elsa-studio-foundation@sha256:15ae3dd1d2029883b9be0a5c4b276a6de2736266f888ee34e64ac545756b6565`. Choose one Linux platform for both. Keep **Connect public feed** for [Elsa 4 Preview](https://f.feedz.io/elsa-workflows/elsa-4/nuget/index.json) and [NuGet.org](https://api.nuget.org/v3/index.json), or select trusted mirrors with the same package bytes. **Connect and discover** saves the connections and images. These remain available if you cancel. The first download takes longer than subsequent checks.
3. Review what each host already includes. Enter **Scheduling** as the capability. Name the first Server contribution **Recurring workflow starts**. Select `StandaloneTriggersApi`, `StandaloneScheduleTriggerAuthoring` and `PreparedStandaloneScheduleTriggers`. Under **Enable public settings**, select `PreparedStandaloneStarts` for `WorkflowsRuntimeKernelOptionalHttpHosting`.
4. Choose **Add contribution**. Name it **Timer activity** on Server. Search for `KernelActivitiesScheduling`, select it and include `lib/net10.0/Elsa.Activities.Scheduling.dll`. The two contributions use one extra package. Studio stays unchanged.
5. Choose **Define presets**. Use **Elsa 4**, `elsa-4` and `1.0.0`. Name the baseline preset and template **Elsa Core** and the extended ones **Elsa Core + Scheduling**. Review both hosts. Server starts with 156 packages and adds one for Scheduling. Studio has two. Both presets use the same Foundation pair.
6. Select **Check and export**, then **Download bundle**. Studio verifies both plans and the ZIP through its import checks. **Review installation** lets you install those same bytes on the current worker. To test portability, open another generic Studio with the same planner revision and [import the ZIP](#import-and-try-a-bundle). The destination needs registry access for the pinned bases. It needs no package feeds or authoring definition to build the included presets.

This example creates a baseline and a derived preset. You can add further capabilities and preset combinations in the designer. After installation, choose **Create bundle** to include later library changes. The ZIP includes the selected packages and host settings. Review redistribution rights and the readiness settings before sharing it. Feed credentials remain on the worker.

#### Host definitions for other applications

The local worker image contains [the reference compatibility data](../examples/elsa-core/host-contracts/foundation). The UI remains generic until an exact digest matches. Operators can replace the built-in directory with a read-only mount at `/host-contracts` or set the worker's `RIVETLINE_HOST_CONTRACTS` to a different mounted directory. Use one subdirectory per definition. Treat the definition and its host files as trusted build inputs. If no definition matches, choose **Design from scratch** for a conventional host, use a manual recipe or ask your operator to supply a definition. Additional hosts can accept mappings when the definition supplies their runtime, shell, baked feed name and desired filename in the host’s `options`. Changing the definition or planner during authoring requires a new lookup.

### Create a bundle in Studio

Open **Administration → Application → Create bundle** on a local worker with a [trusted planner](#prepare-a-generic-local-worker). You can use an installed or mounted application, or start with a publisher’s prepared input folder. You can do the entire packaging step in the browser.

1. **Application** — Name the application and choose a lowercase identifier and a three-part version. For example, use `elsa.core` and `1.1.0`. Studio suggests the next patch version of an installed application. Open **Customize the profile** to change the baseline name, host labels, capability instructions and contribution descriptions for this export.
2. **Contents** — Select the host pairs and saved presets. For Elsa, keep **Elsa Core** and the **Elsa Foundation · Backend and Studio** pair. If you already have **Elsa Core + Scheduling**, keep it selected. Otherwise choose **Add preset**, start from **Elsa Core**, enable **Include Scheduling** and name the preset **Elsa Core + Scheduling**. To share a customized recipe, choose it under **Start from** and give the resulting preset an identifier and version. Studio preserves its host pair and parent versions. It leaves the original recipe and build approvals alone.
3. Under **Additional library items**, select any other portable capabilities, contributions and host mappings. Studio includes the dependencies of selected presets automatically. A binding that relies on a workspace feed review needs packaged host inputs before it can travel. To share the host’s optional smoke test, review the profile environment and enable **Include the runtime readiness check**. This option starts off because the values will travel in the ZIP.
4. **Templates** — Select the starting points recipients should see, edit names and descriptions, arrange them with the arrows and choose a recommendation. Unchecking a template keeps the underlying preset or pair in the application. Sample templates and manual composition follow the recipient’s host policy.
5. **Export** — Choose **Prepare bundle**. Studio packages the pinned inputs, opens the result in an isolated workspace and runs the import checks. Review the host details and choose **Download bundle**. Save the ZIP before preparing another one or restarting the worker. Use **Back** to change a selection. If somebody changed the source in the meantime, reopen **Create bundle** to refresh it.

For a first bundle on a generic worker, select a prepared profile folder or its parent containing `profile/` and `pairs/<pair-id>/`. **Add another host pair** also accepts a separate prepared pair directory. The folder picker reads the profile and recipe metadata locally. Studio transfers the selected inputs when you choose **Prepare bundle**. A prepared profile supplies the [application conventions](#application-profiles), ACS declarations, pinned packages, contexts and any embedded OCI layouts. The wizard creates the bundle manifest. It requires the actual build inputs even on a clean worker.

Check the contexts, packages and configuration for private material before sharing. Workspace feed credentials, Git and registry connections, build history and the planner executable stay out of the bundle. This is separate from a workspace backup or a locked CI build. Preparing an export never installs the result or publishes an image.

### Import and try a bundle

1. Choose an application ZIP from a trusted publisher and select **Review bundle**. A new workspace also has an import link under **Recipes → Create recipe**.
2. Check the templates and contributions. Expand each host group to see the platforms, package counts, base digests and any recorded Git revision. **Bases included** means that the bundle contains local OCI layouts. **Registry access needed** means that the builder will fetch the pinned bases at build time.
3. Compare the ZIP digest in **Bundle details** with the digest you received from the publisher. A checksum detects changes to the archive. It cannot authenticate the publisher. The bundle can contain Dockerfiles, packages, startup configuration and readiness settings. Only install inputs you trust.
4. Choose **Discard** to leave the workspace unchanged, or confirm that you trust the publisher and choose **Install application**. You can reopen a pending review until the worker restarts. Installation activates the whole application in one step. It does not start a build or publish an image.
5. Choose **Create recipe**, select a template, customize it, review each host and save. Choose **Review build → Approve and build** to produce the OCI archives, distribution lock and receipt. **Recipe templates** lets you change labels, order and visibility. An explicit host template list takes precedence over bundle defaults.

A worker supports one application. A mounted profile or existing application definitions prevent replacement. Use another clean workspace for a different application. Keep the application ZIP alongside your workspace backups. To move workspaces, install the same application first, then import the backup. The backup carries user selections and definitions separately from the application files.

### Compare a catalog update locally

After installing a bundle, open **Application → Check for updates**. Choose a trusted feed per host and review the package IDs before selecting **Check versions**. Only those IDs are sent to the chosen feed. Use **Include prereleases** for preview packages. Version checks are optional and do not change the installed package set.

Use **Compare bundle** to check a newer ZIP for the same application ID. Studio verifies the candidate in a temporary workspace. Review package and dependency changes, CShells features, capability grouping hints and mappings per host. For example, a Nuplane package update can add a grouping hint while the enabled CShells features stay the same. Verify the ZIP digest with the publisher before trying the new version on a separate clean worker. The original workspace stays on its installed release. [Hosted workspaces](studio-cloud.md#review-a-catalog-upgrade) can keep both versions side by side.

### Prepare a generic local worker

The operator supplies the trusted Keelchart planner once. Use a published CLI from a reviewed ACS checkout matching the revision required by the publisher. The planner mount contains only `cli/` and `revision`. The application ZIP cannot install or replace the planner. The local worker uses the same planner for imported and mounted profiles.

If you have the reviewed planner directory from a publisher or from staging a profile, set `TRUSTED` to that directory. Use fresh folders for this example.

```bash
export RIVETLINE_KEELCHART="$PWD/.artifacts/planner"
export RIVETLINE_WORKSPACE="$PWD/.artifacts/application-workspace"
export RIVETLINE_COMPOSITION_PAIRS="$PWD/.artifacts/application-pairs"
mkdir -p "$RIVETLINE_KEELCHART" "$RIVETLINE_WORKSPACE" "$RIVETLINE_COMPOSITION_PAIRS"
cp -R "$TRUSTED/cli" "$TRUSTED/revision" "$RIVETLINE_KEELCHART/"
docker compose -p rivetline-applications up --build -d
```

Open [Application](http://127.0.0.1:5187/#/applications). Keep these settings for subsequent Compose runs. Set `RIVETLINE_APPLICATION_BUNDLES=false` to disable local bundle creation and installation. Existing installations remain usable. Cloud Studio does not expose these endpoints.

### Package an application

For automated packaging, use the script below. For an interactive export, see [Create a bundle in Studio](#create-a-bundle-in-studio).

The [packaging tool](../examples/pack-application.py) accepts a descriptor, a prepared profile, a new output path and optional `--pair` directories. The [Elsa descriptor](../examples/elsa-core/bundle.json) uses the existing Studio preset and template contracts. Each preset supplies the same composition choices as **Save as preset**. Template references use the profile preset ID, an exact saved preset key or the name of a pair directory. Keep the capability model in the application's ACS declarations.

For the Elsa 4 Linux ARM64 reference, prepare the [Core inputs](#elsa-core-pilot) and [Foundation pair](#build-the-published-elsa-foundation-hosts-together) in a publisher checkout. You can skip the Compose startup steps there. The example uses Keelchart revision `4a983cc25de987364993d1dc23cd019b575ccc88`. Keep private conformance evidence and package archives within their distribution permissions.

```bash
python3 examples/pack-application.py \
  examples/elsa-core/bundle.json .artifacts/keelchart \
  .artifacts/elsa-4-arm64.rivetline.zip \
  --pair .artifacts/composition-pairs/elsa-foundation
shasum -a 256 .artifacts/elsa-4-arm64.rivetline.zip
```

The example supplies **Elsa Core** and **Elsa Core + Scheduling** with embedded bases. The **Elsa Foundation · Backend and Studio** template uses a separate pair pinned to published registry images. Scheduling adds recurring starts and the Timer activity to the Backend. The Studio target retains its own package inventory.

The packer includes the declared contexts, local package directories, optional layouts and composition declarations. Check those directories for secrets before packaging. The worker limits both transfer and expanded contents to 2 GiB and accepts up to 10,000 ZIP entries. It checks declared file hashes, the planner revision, ACS plans, package hashes, contexts and embedded base images in a temporary directory. Each template must refer to an included preset or host pair. The current profile supports one editable target and one reference capability. The remaining targets keep their pinned inputs.

To exercise a full browser round trip with Playwright, use a **disposable** generic worker. The first test creates a bundle from the prepared Core and Foundation folders. The second installs it and saves a recipe. Append `--build` to the second command to build both images locally.

```bash
node tests/test_studio_bundle_creation.cjs http://127.0.0.1:5187 .artifacts/studio-export.zip \
  .artifacts/keelchart .artifacts/composition-pairs/elsa-foundation
node tests/test_studio_application_bundle.cjs http://127.0.0.1:5187 .artifacts/studio-export.zip
```

## Application profiles

Studio loads one optional `application.json` from an [installed bundle](#application-bundles) or from the operator’s mounted Keelchart inputs. Without a profile the worker supports manual recipes, the Hello sample, build downloads and registry publishing. The SDK and CLI consume ordinary recipes and locks.

The [example profile](../examples/elsa-core/application.json) names a baseline intent and one reference intent, the primary target, display names, contribution descriptions, package manifest conventions, and an optional readiness check. The pinned planner inputs supply the capability, feature graph, settings, package versions and asset pins. The recipe supplies platform and package paths. Targets other than the primary stay fixed unless the profile explicitly allows [multi-host capabilities](#multi-host-capabilities). Studio supports CShells contexts and Nuplane package inventories. It does not run code from shared catalogs.

Readiness is opt-in. The worker starts the specified target with networking disabled and uses the image’s curl to check a loopback HTTP endpoint. The worker generates temporary values for `{random}` and `{rsa}`. Never store real credentials in a profile. The browser receives target conventions and the readiness target. Probe environment values stay on the worker. Recreate the worker after changing the profile.

The editor API uses `includeReference`, `settingOverride`, `includeSettings`, `includeAssets` and `assemblyPackages`. The v1 serializer preserves the original field names in saved files, backups and shared declarations so that existing approval hashes and catalog digests remain valid.

For a separate review-only test, run `python3 tests/stage_sample_profile.py .artifacts/keelchart/cli .artifacts/reports`. Use the resulting directory as `RIVETLINE_KEELCHART` in a fresh workspace. This fixture uses one AMD64 target with a host-provided CSV feature and a placeholder base index. Run `node tests/test_studio_profiles.cjs <reports-studio-url> <unconfigured-studio-url>` with Playwright available.

### Customize a published Elsa Essentials release

Stage a published Elsa Essentials image to switch its features on or off in Studio and build your own Server image. You need Docker 28 or later with Buildx, the .NET 10 SDK, Python 3 and a [Keelchart](https://github.com/valence-works/keelchart) clone that contains the revision pinned in [the staging script](../examples/elsa-essentials/stage.py). The script reads the features, packages and settings from the image, so a later release needs no edits here.

```bash
VERSION=4.0.0-preview.4000
python3 -B examples/elsa-essentials/stage-published.py /path/to/keelchart "$VERSION" ".artifacts/essentials-$VERSION"
RIVETLINE_KEELCHART="$PWD/.artifacts/essentials-$VERSION" \
  RIVETLINE_WORKSPACE="$PWD/.artifacts/essentials-customers" docker compose up --build -d
```

Add `--platform linux/arm64` for ARM64. Create a recipe from **Elsa Essentials**, choose the features, then review, approve and build it. Use the published Elsa Studio image of the same release beside the Server.

**Move to a newer release.** Run the same commands with the new version and the same workspace. Saved recipes keep their feature choices. Review and approve each recipe again before you build it.

**Run the image.** It stores all data in PostgreSQL. Set `ConnectionStrings__Elsa` to the database. The image also contains the development settings of Elsa Essentials, such as the demo administrator. Set `ASPNETCORE_ENVIRONMENT=Production` and supply the Elsa production settings and migrations for a real deployment. Set `CShells__Shells__default__Features__FoundationIdentityOpenIddict__ConnectionString` too, because the production settings point it to a SQLite file. **Validate runtime** has no network, so it starts the image on SQLite.

**Add a package.** Connect the feed that holds the package. In the package source rules, assign `Elsa.*` to the Elsa feed and `*` to NuGet.org. Then [include the package](studio-discovery.md#include-a-package-from-a-connected-source) in a capability and select that capability in the recipe. Choose the package version that was published with your Elsa release. Studio refuses a package that needs another version than the image contains.

A feature that stores data uses SQLite unless you select a provider, because the PostgreSQL settings of the image only cover its own features. Set the provider when you run the image, for example `CShells__Shells__default__Features__ConnectionsEntityFrameworkCore__Provider=PostgreSql`.

Run `python3 -B tests/test_studio_published.py http://127.0.0.1:5187` on an isolated workspace to review, build and start a customized image.

### Multi-host capabilities

A capability can group contributions for different hosts. Each contribution maps to one host in the application preset. For example, a single **User Tasks** checkbox can add a workflow activity and an API to the Backend and an inbox to Studio. See [Create a capability for two hosts](studio-discovery.md#create-a-capability-for-two-hosts) for the authoring steps.

Application publishers opt in by adding the following field to `application.json`. This example uses a target named `studio` in `targets`, the preset and the recipe. Use the exact shell name and Nuplane feed name from the target.

```json
{
  "additionalTargets": {
    "studio": {
      "runtimeKind": "elsa.studio",
      "shell": "Default",
      "feedName": "studio-core-packages",
      "desiredFile": "desired.json"
    }
  }
}
```

- Give each mapped target a distinct host ID. Stage its baseline packages and approved optional archives under the target's recipe feed. Put optional pins in that host's `available` inventory and include their feature declarations. Keep optional features and packages out of the starting shell, desired list and lock.
- Use the profile's manifest convention and the matching runtime kind. Verify the package dependency closure against the intended host. Additional targets accept staged archives only. Separate package reviews and assembly extraction are available on the primary target.
- Keep the target's `shells.json` in its context. Studio writes the selected shell features, the Nuplane lock and either `desired.json` or `profile-desired.json` next to the target package directory. If an additional host has no changes, Studio retains its original context bytes.
- Regenerate the planner input pins when updating the inventory. Changing the extra target conventions changes the application pin. Existing profiles that omit the field keep their previous pins. A separately registered host pair continues to use its own reviewed mappings.

Each selection goes through one Keelchart plan and a single approval covering all contexts. The build returns one distribution lock and receipt with a separate OCI archive for every target. A readiness probe checks its configured target. Test cross-host behavior against both running images.

### Logical connections and application requirements

The Elsa Essentials template can also offer Decisions and leave the choice of databases to the deployment. It uses the [same published image and prerequisites](#customize-a-published-elsa-essentials-release), and downloads the Decisions packages from the public Elsa feed. [decisions.json](../examples/elsa-essentials/decisions.json) pins them for `4.0.0-preview.4000`. For a later release, the script takes the versions that the image lists in `/app/package-versions.json`, and names any package that the release no longer has.

```bash
VERSION=4.0.0-preview.4000
python3 -B examples/elsa-essentials/stage-published.py /path/to/keelchart "$VERSION" .artifacts/essentials-decisions --decisions
RIVETLINE_KEELCHART="$PWD/.artifacts/essentials-decisions" \
  RIVETLINE_WORKSPACE="$PWD/.artifacts/essentials-decisions-workspace" docker compose up --build -d
```

The [Elsa workflow](../.github/workflows/elsa.yml) runs this example on PostgreSQL every day with the newest Elsa preview, on AMD64 in Development mode.

Add `--platform linux/arm64` for ARM64. Use a fresh output directory and a separate workspace. [The profile](../examples/elsa-essentials/application.json) supplies the application identity, category, provider, connection type, roles and initial logical name. Keelchart resolves the active consumers from the pinned catalog and mappings.

Profiles with logical connections need Keelchart `93bd0a0` or later. Studio relies on it to reject an active store that has no connection. Earlier planners report that build as ready and omit the connection from the export. Restage a mounted profile with the new planner. An installed application bundle is tied to its planner revision, so the publisher must package it again and you must install it in a clean workspace.

To test planning, builds and downloads without Elsa, stage **Synthetic approvals** with `python3 -B examples/elsa-essentials/stage.py /path/to/keelchart NEW_DIRECTORY`. It uses a scratch image and has no application runtime.

1. Create a recipe from **Elsa Essentials** and select **Route purchase approvals**. Under **Integrations**, Workflows and Decisions share `primary`.
2. To split them, open **Customize connections**, add `secondary` and assign it to Decisions. Choosing **Use default** clears an override. Selecting a name explicitly keeps it pinned even if it matches the default. Removing a consumer with an override requires an explicit reset or restoring that consumer.
3. Review and save the recipe. Review the build and approve it. A changed assignment requires a fresh approval even when the image inputs are identical.
4. Open the verified build and download **application-requirements.json**, also at the root of the CI bundle. The worker asks Keelchart to bind the reviewed plan to each receipt’s platform and image manifest digest. The bundle preserves the frozen inputs under `composition/`. This file applies only to the image digests it lists. A locked replay can produce a different digest, so the [generated pipeline](#replay-a-studio-build-in-ci) writes a new file for the images it builds.

Build readiness and deployment readiness are separate. The export describes logical requirements. Supply physical resources, environment bindings and credentials in deployment tooling.

For the Elsa image, a deployment maps each logical connection to an Elsa persistence resource. Always set `DefaultResource`, because the image names no provider for the workflow and decision stores.

```bash
ASPNETCORE_ENVIRONMENT=Development
Elsa__Persistence__EntityFramework__Migrate__Policy=AutoMigrate
ConnectionStrings__Elsa="Host=...;Database=elsa;..."
Elsa__Persistence__DefaultResource=primary
Elsa__Persistence__Resources__primary__Provider=PostgreSql
Elsa__Persistence__Resources__primary__ConnectionName=Shared
ConnectionStrings__Shared="Host=...;Database=approval;..."
# Only when Decisions uses the connection "secondary"
Elsa__Persistence__Resources__secondary__Provider=PostgreSql
Elsa__Persistence__Resources__secondary__ConnectionName=Separate
ConnectionStrings__Separate="Host=...;Database=decisions;..."
CShells__Shells__default__Configuration__Elsa__Persistence__Bindings__DecisionsEntityFrameworkCore=secondary
```

`ConnectionStrings__Elsa` sets the database for sign-in, secrets and Studio preferences. The requirements file does not list those stores.

- **Keep Workflows on the default resource.** Its single slot covers five Elsa stores that must move together. To separate the two, set `DefaultResource` to the connection of Workflows and bind Decisions to the other one.
- **Check `/health/ready`, not only the container.** When a binding names an unknown resource, Elsa creates no tables and the check returns 503, but the container can keep running. The log says `resource-not-found`.
- **Production needs more settings.** These layouts are tested in Development mode only. See **Run the image** under [Customize a published Elsa Essentials release](#customize-a-published-elsa-essentials-release).

Run `python3 -B tests/test_studio_integrations.py http://127.0.0.1:5187 --build` on an isolated example workspace to verify both configurations and compare each export with its receipt and bundle. Add `--output NEW_DIRECTORY` to save the images and their requirements. With the published Elsa image, `python3 -B tests/test_elsa_essentials.py NEW_DIRECTORY` then runs them on PostgreSQL in both layouts. It needs Skopeo. Omit `--build` for review checks only. Run `node tests/test_studio_integrations.cjs http://127.0.0.1:5187` with Playwright for the editor checks. Both tests create workspace records.

## Build the published Elsa Foundation hosts together

The **Host pairs** page registers a reviewed set of ACS declarations, pinned base images, context files and package archives mounted by the worker operator. Both hosts must match the targets in the mounted application profile. For this example, mount the Elsa Core profile and use the existing Keelchart pilot for its planner and Scheduling declarations, and the [Foundation Core + Scheduling example](https://github.com/elsa-workflows/elsa-recipes) for the published package and base pins. Prepare the example's `archives/`, `inputs/` and `backend/profile-activities/` before staging.

```bash
python3 examples/elsa-core/stage-foundation-pair.py \
  .artifacts/keelchart \
  /path/to/elsa-recipes/examples/foundation-core-scheduling \
  .artifacts/composition-pairs/elsa-foundation
docker compose up --build -d
```

1. Open **Library → Host setup → Host pairs**. Verify the Backend and Studio digests and choose **Register host pair**. Studio checks the existing ACS Scheduling mapping against these exact inputs.
2. Name the recipe, select **Run on a schedule**, then choose **Review recipe → Save recipe**. On the overview choose **Save as preset**, supply a name and version, and save it. Reopen the preset from **Application presets** to make a recipe from it.
3. Save the new recipe and choose **Review build** to inspect both hosts. Backend receives the Scheduled starts and Timer features, mapped package, and assembly. Studio keeps its own pinned package inventory.
4. Choose **Approve and build**. A successful build has two OCI archives (`server.oci.tar` for Backend and `studio.oci.tar` for Studio), one lock and one receipt.

The example targets Linux ARM64. Its CI bundle includes the baked archives, reviewed contexts and lock. CI needs registry access for the remote base digests. A reviewed pair can also specify local OCI layouts. Preset exports reference the pair by ID and fingerprint. On another worker, mount and register the same pair before importing its preset. Workspace backups include the registration record. The receiving worker needs the same mounted inputs to review or build it.

## Work with recipes in Git

For Azure Preview, see [workspace connections](studio-cloud.md#workspace-connections). The steps below cover self-hosted Studio.

Enable Git sync on a local Compose worker.

```bash
RIVETLINE_GIT_SYNC=true docker compose up --build -d
```

1. Open **Git repositories → Link repository**. Paste the HTTPS clone URL, choose an existing branch and enter the recipe folder. For Azure DevOps, use the HTTPS URL form without the `user@` portion. The folder defaults to `recipes`. Clear it to browse the repository root.
2. For a private repository, expand **Access token** and supply the Git username and a repository-scoped token. Use read access to browse and write access to push. Studio stores the credential with its local Data Protection keys.
3. Open an existing `recipe.json` or `*.recipe.json`, or select **New recipe file**. **Use as template** copies a recipe into a new draft. The editor works with the same Rivetline JSON your pipeline reads.
4. Select **Review and commit**. For an existing file, check **Changed fields** for additions, removals and changed values. Object key order and formatting are ignored in this view. Arrays are compared by position. Expand **Recipe contents** to inspect the exact text. Confirm the branch and file, then choose **Commit and push**. A push updates only that file. Use a working branch if your repository requires a pull request before merging.
5. If the branch advances, Studio keeps your draft and retrieves the latest revision. Review the remote changes, merge them into your draft manually, and choose **Use latest as editing base**. For a new file, check that the path is available. Review the commit again before pushing. Use **Compare with latest** or **Check latest branch** to repeat the check.

To save the recipe from a successful build, open **Builds**, select a verified build and choose **Save recipe to Git**. Select a linked branch or connect one. Studio checks the recipe against its receipt and shows the exact JSON used for the build. Choose an unused path and select **Review and commit → Commit and push**. This action always creates a new file.

**Only the recipe is committed.** Before running the [CI replay](#replay-a-studio-build-in-ci), extract the CI bundle and provide its matching lock, contexts, inventory, package archives and any local base layouts beside the recipe. Check permissions before storing private files. The sample pipeline expects `recipes/distribution/recipe.json`. Adjust the pipeline paths if you choose a different location. Preserve the original file bytes, including line endings, for strict replay.

Studio reads the branch when you open or reload it. Your repository remains the source of truth. GitHub Actions or Azure DevOps can run on pushes using the existing pipeline. Check the recipe's lock after modifying build inputs. The Git editor works on standalone recipe files. The repository still supplies the referenced contexts, inputs, and CI configuration. Use the Studio build bundle to obtain those files for a composed host pair.

The Compose worker accepts HTTPS clone URLs on `github.com`, `gitlab.com`, `bitbucket.org` and `dev.azure.com` by default. Set `RIVETLINE_GIT_HOSTS` to a comma-separated list of trusted hosts or host-and-port endpoints for self-hosted Git. This milestone covers the local worker. To replace a token, unlink and reconnect the repository. Workspace backups omit Git connections and tokens. Reconnect them on the receiving worker. A future local-clone mode can use a folder explicitly mounted into Studio running on your own machine.


### Edit a recipe visually

Choose an **Image target** to edit its name, Linux platform, base image and context folder. Studio suggests compatible pinned workspace bases. **Add target** gives you another output in the same recipe. Paths are relative to the recipe in Git. Adding a target does not create its context folder.

Expand **NuGet packages** to set a configuration file, add package IDs and pin versions. A blank version is stored as JSON `null` for fresh resolution. Enable **Include prereleases** for preview pins or to allow floating packages to select a preview. Existing offline inventories have separate inventory and feed fields. Edit curated sources, assembly steps and source provenance in **JSON**.

**Visual** and **JSON** share one draft. Switching views alone keeps the original text. A visual edit can reformat the file and change the recipe hash. Check **Recipe contents** before committing. Unsupported documents stay in JSON, and verified build exports remain read-only. Changing the recipe does not update its lock.

## Elsa Core pilot

In Azure Preview, use [Explore → Foundations](studio-cloud.md#build-elsa-backend-and-studio-together) for the hosted Linux AMD64 profile. The steps below describe local staging.

If the pilot is already staged, copy `examples/elsa-core/application.json` into the existing staged directory and recreate the worker. Keep the existing planner, declarations and recipe intact.

The optional pilot targets Linux ARM64. It needs a trusted checkout of Application Capability Specification (ACS) containing the revision pinned in [the staging script](../examples/elsa-core/stage.py), the matching Core conformance evidence directory with extracted `bundles/stock` and `bundles/scheduled`, Python 3, Git and the .NET 10 SDK. Without these inputs, Studio offers Hello and manual authoring.

From the Rivetline checkout, set `ACS` and `EVIDENCE` to those two directories and run

```bash
python3 examples/elsa-core/stage.py "$ACS" "$EVIDENCE"
docker compose up --build --force-recreate -d
```

The script publishes the pinned Keelchart CLI, checks both reference recipes and locks, then stages the Core inputs and the single extra Scheduling archive in `.artifacts/keelchart`. Only the worker mounts this directory, read-only at `/keelchart`. Treat its contents as trusted executable code. To stage another copy, pass `--output` with a fresh directory outside the Docker build context and set `RIVETLINE_KEELCHART` to that directory before recreating the worker.

1. In **Recipes**, select **Create recipe**. Choose **Elsa Core → Continue**. Name the recipe and check **Run on a schedule**. Recurring workflow starts and the Timer activity share one additional Server package. Elsa Studio stays unchanged. Set the interval when authoring the workflow. No additional connection is needed.
2. Select **Review recipe** to inspect what changes. Expand **Technical details** for package versions, hashes, features, dependencies, settings and the plan. **Back** returns to the choices. Choose **Save recipe** when ready.
3. Choose **Review build → Approve and build**. A verified build offers **Server OCI**, **Elsa Studio OCI**, a lock, a receipt and a CI bundle. The [ordinary locked replay](#replay-a-studio-build-in-ci) uses the bundled bases and archives without installing Keelchart.

In the recipe editor, **Advanced** lets you override the Scheduling package, Server features and the prepared-start setting. Explicit choices survive capability changes. **Automatic** clears one override and **Reset overrides** clears all of them. A conflict can be saved as a draft and must be resolved before building. The two reference builds cover Core and Core with Scheduling using automatic settings. Custom combinations require their own runtime checks. For other bases, packages or feeds, use **Choose your own base image and packages** on the first step.

### Shared catalogs

Use **Shared catalogs** to search exact versions. Choose **Review import** to see the source, dependencies, full declaration and SHA-256. **Import version** adds a local snapshot. Preset imports include their base chain, capabilities, contribution definitions and mappings. Existing recipes stay pinned. To use a newer release, explicitly import that version and select it while authoring a recipe. A different definition under an existing identifier and version is a conflict, even across catalogs.

To publish, first save a local capability or preset. Choose **Publish** on its card, select the destination, review what will be shared and confirm. The destination accepts each kind, identifier and version once. Check all included names, descriptions and mappings before publishing. The public catalog allows anonymous reads. The private catalog requires a bearer token. Both require publisher credentials for writes.

The pilot supports the same staged Elsa Core revision at both ends. Additional packages travel as root IDs, exact versions and a fingerprint of package identities and hashes. The reader chooses a trusted local source for missing graphs. Studio checks the resolved graph and runs Keelchart before import. Archives, credentials, feed locations, workspace review IDs, build approvals and recipe history stay local. Importing does not build or start an image.

#### Run the local catalogs

With the Core pilot staged, start a publisher and optionally a separate reader. These examples use isolated workspaces. Keep your existing Docker socket and builder settings.

```sh
RIVETLINE_WORKSPACE=./.artifacts/catalog-author \
  docker compose -p catalog-author -f compose.yaml -f compose.catalogs.yaml up --build -d

RIVETLINE_WORKSPACE=./.artifacts/catalog-reader RIVETLINE_STUDIO_PORT=5189 \
  RIVETLINE_CATALOG_PROJECT=catalog-author \
  docker compose -p catalog-reader -f compose.yaml -f compose.catalog-reader.yaml up --build -d
```

Open [the publisher](http://127.0.0.1:5187/#/catalogs) or [the reader](http://127.0.0.1:5189/#/catalogs). The optional catalog service exposes [the public index](http://127.0.0.1:5188/public) on loopback. Change the port with `RIVETLINE_CATALOG_PORT`. It has its own data volume and generates separate publisher and reader credentials in dedicated volumes. Protect these volumes. Only the local Docker operator should control them. The service has no Docker socket or Studio workspace. Stop the reader before the publisher with the same project and Compose files. Removing volumes deletes the catalogs and their credentials.

To test both workspaces, run the following against disposable data. The test publishes versions, imports them, checks access and conflict handling, and resolves a package from two independent feeds. Add `--evidence "$EVIDENCE"` to build and compare the Scheduling reference lock.

```sh
python3 -B tests/test_studio_sharing.py http://127.0.0.1:5187 http://127.0.0.1:5189 http://127.0.0.1:5188
```

#### Connect another catalog

Mount a protected directory from outside the Docker build context with `RIVETLINE_CATALOGS`. Its `connections.json` is an array of connections. Use unique IDs, HTTPS endpoints and a secret supplied by the catalog operator for private reads or writes. Omit the token for a public reader. The worker reads this file per request and never returns tokens to the browser. The following example is illustrative.

```json
[
  { "id": "public-library", "name": "Library", "access": "public", "url": "https://catalog.example.org/public", "canPublish": false },
  { "id": "internal", "name": "Internal", "access": "private", "url": "https://catalog.example.org/private", "token": "REPLACE_WITH_OPERATOR_TOKEN", "canPublish": true }
]
```

This small pilot protocol uses `GET` at the configured URL for an array of `{ kind, key, name, digest }` entries. The key is `id@version` and the digest is lowercase SHA-256 of the UTF-8 document bytes. `GET` and create-only `PUT` at `/{kind}/{key}` read and publish the exact `keelchart/catalog-entry-1` document. Kinds are `preset` and `capability`. Preserve the original serialized bytes. Requests use a 2 MiB limit, bearer authentication where configured and no redirects. Deploy remote services behind HTTPS with appropriate access controls. The local service is intended for development.

### Browse the local catalog

To try a populated catalog, [import the optional Elsa Core starter backup](../examples/elsa-core/README.md). It adds three example presets and nine capabilities to a worker with matching staged inputs.

Open **Library → Presets** to explore Elsa Core or **Library → Capabilities** to explore Scheduling. Search by name, identifier, package or feature. Select an entry's name for its full page or **Inspect** for the drawer. The related entry links let you check compatibility without leaving your search.

**Create recipe** starts with Core. Starting from the capability page also selects **Run on a schedule**. If you have an active Core recipe without Scheduling, **Add to existing recipe** opens a preview with its existing overrides. Review any conflicts in **Advanced**. Choose **Save changes** to apply the selection or **Cancel** to discard it.

The pilot lists the worker's pinned local definitions. Hello remains available from **Recipes**. Without the pilot, both catalog pages offer setup guidance and a link back to the editor.

### Create and map a contribution

1. Open **Library → Contributions**. Choose **Create contribution**, or **Make a copy** to start with an existing declaration and its mapping. Give the behavior a name, stable identifier, version and description. Under **Required contributions**, choose exact versions of any prerequisites.
2. Save just the declaration, or select **Map to Elsa Core Server**. An unmapped declaration stays visible in the picker. Choose **Create host mapping** to attach an implementation later. Each version accepts one Core mapping. Make a copy to revise it.
3. Filter **Server features** by name or package. Select the direct features. Studio includes the owning add-on package and Keelchart computes required features. Expand **Additional packages**, **Boolean settings** or **Activity assemblies** as needed. Check the preview and save.
4. Choose **Use in capability**. Combine the mapped contribution with any other compatible entries. The saved capability includes the required declarations and mappings so existing plans retain their exact versions.

**Required contributions** lists behavior dependencies. For example, a task inbox API can require the ability to wait for a task. Studio follows those references when assembling the capability. Keep package dependencies in NuGet and feature dependencies in the host metadata.

**Import declaration** accepts one JSON object from **Export declaration**. Choose **Download example JSON** for a starting file. Import prerequisite declarations first. A local prerequisite uses an exact key such as `team.task-waits@1.0.0`. The declaration fills the form. Choose host mappings and review packages separately.

```json
{
  "id": "order-reminders",
  "version": "1.0.0",
  "title": "Send order reminders",
  "description": "Notify a customer about an outstanding order.",
  "requires": []
}
```

To start without a file, choose **Choose a host feature** and search by feature or package. Select a feature to suggest a name, identifier and description in a blank form. Rewrite the name in terms a recipe author will recognize.

#### Discover packages

The default scope covers the staged Server inventory. **Discover from package sources** searches one active source at a time. Choose a feed, folder or upload source, enter a package ID or pattern, choose whether to include prereleases, then select an exact version. **Inspect package** reads metadata without loading assemblies. Studio reads Elsa 1.0 feature descriptors from `elsa-package.json` and can prefill a declaration from an optional `acs-contributions.json` at the archive root. The latter is a Studio pilot convention, a JSON array of exported declarations. Feature names alone have no portable meaning.

Choose **Resolve dependencies** to use the existing NuGet source rules. Review the exact graph and choose **Use reviewed packages**. This resets the native selections and adds the reviewed graph to this mapping. Core rejects conflicting package pins and feature identities. A matching activity assembly must have the package name and live under `lib/net10.0`. Metadata and planning alone cannot establish runtime behavior.

A preset export includes contribution snapshots. For contributions backed by additional NuGet reviews, transfer the workspace backup with its reviews and archives to the destination first. The preset JSON alone does not carry package bytes.

### Create a local capability

1. In **Library → Capabilities**, choose **Create capability** to start blank, or **Recreate Scheduling** to start with both contributions selected.
2. Set a name, check the suggested identifier and enter an exact version such as `1.0.0`. Search the catalog and select one or more mapped contributions. Expand **Feature details** and **Capability declaration** to see how those choices affect the plan.
3. When you select both, Keelchart should produce the same Server and Elsa Studio targets as built-in Scheduling. The preview compares those targets before building. The new capability keeps its own identity and inclusion reasons.
4. Choose **Save capability**. In the catalog, inspect the saved version, start a recipe or preview the change on an existing Core recipe. Local capabilities are also available while deriving a preset. Select a different identifier or version to save another definition. A recipe can select one version of each identifier.

Each recipe pins its selected declarations. A preset export includes the local capabilities it needs. Importing it restores those capabilities on a compatible worker and rejects conflicts. Workspace backups include the entire local capability catalog.

**Export plan** downloads a ZIP with Keelchart's intent, catalog, mappings, inventory and Core preset. Extract it to a private directory and run `dotnet /path/to/keelchart.dll plan intent.json` there to reproduce the plan independently of Studio. Profiles with logical connections also include `application.json`. For those, run `dotnet /path/to/keelchart.dll requirements application.json` instead. The export contains planning metadata only. For a locked image replay, use the verified build's CI bundle.

### Recreate Scheduling from blank declarations

Use **Create contribution** twice with your own identifiers and enable the Core mapping for each.

| Behavior | Server features | Additional selection |
| --- | --- | --- |
| Recurring starts | `StandaloneTriggersApi`, `StandaloneScheduleTriggerAuthoring`, `PreparedStandaloneScheduleTriggers` | Set `PreparedStandaloneStarts` on `WorkflowsRuntimeKernelOptionalHttpHosting` to True. |
| Workflow timers | `KernelActivitiesScheduling` | Include `Elsa.Activities.Scheduling.dll` in Activity assemblies. |

In **Create capability**, select only your two new declarations. The reference comparison should report matching targets. The plan includes one added package, four direct features and four dependencies.

### Override the built-in Scheduling host mapping

1. Open **Library → Host setup → Host mappings**. Choose **Recreate Scheduling** to start with the built-in choices. Set a name, identifier and exact version.
2. Select the pinned Scheduling package for both contributions. For recurring starts, select the three required features and enable `PreparedStandaloneStarts`. For Timer, select `KernelActivitiesScheduling` and include the Timer assembly. **Other Server features** lists additional features by name and owning package.
3. Review the generated mapping and dependencies. Keelchart plans both targets. Studio compares the rules as well as both targets with built-in Scheduling, so a misplaced feature cannot pass just because the combined plan looks right.
4. **Save mapping** creates an immutable workspace version. Choose **Create recipe** beside it or select it under **Advanced → Host mapping** in a Core recipe. Inspect the capability to see the selected rules. Presets can inherit or override the selection. Preset exports and workspace backups include the mapping.

The reference override applies to the built-in Scheduling contributions on Elsa Core Server. The staged inventory supplies the package and feature identities. Studio verifies the package and reads the activity hash from its assembly. Only the supported setting and activity destination are available. The built-in mapping remains the default.

### Save and reuse a local preset

Choose **Library → Presets → Create preset** to start with the mounted application baseline. Select capabilities, review the target summary and choose **Save preset**. Filtering keeps your selections across searches. Each saved version is a reusable recipe starting point.

You can also work from an existing recipe or preset.

1. Open a new or existing Elsa Core recipe, choose capabilities and expand **Preview images and packages → Save as preset**. Studio uses the current editor selections, including unsaved changes. It leaves the recipe alone. Give the preset a name, check the suggested identifier and enter an exact version such as `1.0.0`. You can leave out your changes to **Advanced** to retain the base defaults.
2. In **Application presets**, choose **Create recipe** on the saved version. Edits belong to the new recipe. Review and approve it as usual before building.
3. Choose **Derive preset** on Elsa Core or a local version. Make changes in the same editor and select **Save preset**. For example, uncheck **Run on a schedule** to remove inherited Scheduling. The child records its exact parent and the changes. Clearing an inherited Advanced override returns it to Automatic. Use **Inspect** to see the chain, resulting choices and original definitions.
4. Choose **Export** on a local preset, then **Import preset** in another Studio workspace using the same staged Core pilot. The JSON file contains the selected version and its ancestors. Studio validates them before adding any. Identical versions are reused. Different contents at the same identifier and version stop the import.

Versions are immutable. Derive a new one to revise a preset. Existing recipes keep their selections. The local JSON format (`rivetline/local-preset-1`) is scoped to the Core pilot. The file contains metadata and composition choices only. It carries no build approvals, credentials, package archives, images or planner binaries. Use the description for non-sensitive text. Workspace backups also include local presets.

### Inspect Core and Scheduling

Select **Inspect** beside **Elsa Core** or **Run on a schedule** while editing or reviewing a recipe. You can inspect Scheduling before selecting it. The drawer previews the effect of adding or removing it with your current overrides. The implementation details describe the original preset and the selected Scheduling mapping.

Expand **Features** or **Packages** under Server or Elsa Studio to search the inventory. Select an item to see why it is included. Follow **Requires** or **What depends on this?** to explore the declared feature relationships in either direction. A package lists the active features it supplies. This pilot inventory has no NuGet dependency graph.

Use **Back** to retrace your steps, **Close** or Escape to resume editing, or **Open full page** to inspect the same item in a new tab. Standalone pages show the reference composition. Unsaved choices stay in the editor. Expand the definitions to see the original preset, capability catalog and host mapping.

### Review and verify the pilot

Studio sends the choices to `POST /api/composition-reviews`. The worker runs Keelchart, applies the result to a copy of the Core inputs and returns a digest covering the choices, plan, target contexts, recipe and planner revision. Before queuing a build, Studio repeats the review against the staged inputs and checks that the saved recipe and approval still match. The existing builder receives a paired Rivetline recipe. Manual recipes retain their usual NuGet resolution and approval flow.

The CI bundle includes the composition inputs, plan and review under `composition/`. Keep the bundle private with the source packages. Workspace backups preserve the choices. To review or build an imported Core recipe, install the matching application bundle or mount the same profile on the destination worker.

To compare both builds with the headless controls, use an isolated Studio workspace. This opt-in test creates recipes and builds, compares both target contexts and the exact lock bytes, and verifies the downloads. Omit `--build` for the authoring and validation checks alone.

```bash
python3 -B tests/test_studio_keelchart.py http://127.0.0.1:5187 "$EVIDENCE" --build
```

For a read-only browser check, run `node tests/test_studio_catalog.cjs http://127.0.0.1:5187` with Playwright and Chromium available. Set `CHROME_PATH` to use an existing Chrome executable. To exercise the existing-recipe picker, include a saved Core recipe without Scheduling in the test workspace.

To check persistence, inheritance, conflicts and cross-workspace import, use two isolated workspaces with the same pilot. The test creates presets and recipes and restores a backup. Include `--evidence` to build from the imported preset and compare the Scheduling lock.

```bash
python3 -B tests/test_studio_presets.py http://127.0.0.1:5187 http://127.0.0.1:5188 --evidence "$EVIDENCE"
python3 -B tests/test_studio_capabilities.py http://127.0.0.1:5187 http://127.0.0.1:5188 --evidence "$EVIDENCE"
python3 -B tests/test_studio_mappings.py http://127.0.0.1:5187 http://127.0.0.1:5188 --evidence "$EVIDENCE"
python3 -B tests/test_studio_contributions.py http://127.0.0.1:5187 http://127.0.0.1:5188 --evidence "$EVIDENCE"
```

The capability check also runs Keelchart directly from the exported plan. Use `--planner /path/to/keelchart.dll` if you staged the CLI outside the default directory.

### Validate Server startup (optional)

In a saved Core recipe, expand **Added to Core** to see multiple added packages and versions. Select a timestamp in **Build history** to open that build. On a verified build, choose **Validate runtime** to start a check or **Run again** to replace its last result. You can leave the page during a check.

Only run images you trust. This executes the built Server code on the worker's Docker engine. The worker checks the archive hash, loads the image by digest and starts a temporary container without network access, published ports or host mounts. It generates disposable development credentials. The check requires a Docker image store that supports OCI import and manifest IDs. The image may stay in Docker's local cache after the container is removed.

A pass means the Server returned HTTP 200 from `/health/ready` within 60 seconds of startup. It does not exercise workflows, Elsa Studio, production credentials or external services. A failed check leaves the verified artifacts, lock, receipt and downloads intact. Correct the recipe and build again for a different composition.

To exercise the UI with trusted local builds, give the browser test a verified, ready Core build with multiple added packages and optionally a second build that fails activation. It runs the checks and updates their latest results.

```sh
node tests/test_studio_runtime.cjs http://127.0.0.1:5187 READY_BUILD_ID [FAILING_BUILD_ID]
```

## Follow a build

Open **Builds**, select a build and expand **Build output** under **Build status**. Studio shows the latest 64 events in local time. Scroll up to read an earlier event or return to the bottom to follow new events. **Copy output** copies the displayed lines.

Cloud builds show when Studio requests a worker, when the task starts and when Studio collects the image and receipt. SDK phases appear as the worker reports them. A zero worker exit code alone does not mean the downloads are ready. Wait for **Verified**. Older builds without recorded events show their saved status.

Studio records known progress events, target names and exit codes. Raw tool output can contain private feed credentials or signed storage links, so Studio excludes it from this view.

## Start with the Hello sample

1. In an empty workspace, select **Recipes → Customize Hello**. In an existing workspace, select **Create recipe → Hello sample → Continue**. Name the recipe, then choose **Review recipe → Save recipe → Review build → Build image**. Studio uses the stock host and a locally packed Hello feature. The bundled package is available through the Hello workflow. The **Package sources** catalog is reserved for sources you add.
2. Select **Open recipe**, then **More actions → Create variant**. Name the variant **Hello Base**. Choose **Edit recipe → Startup and shell settings**, clear **Enable the Hello endpoint in the default shell**, then select **Save changes → Review build → Build image**.
3. Both images contain the same baked NuGet archive. Hello enables the feature in CShells and serves `/demo/hello`. Hello Base runs the same host with the feature disabled and returns HTTP 404 for that endpoint.
4. On the verified **Hello Base** build, choose **Download CI bundle**. Individual downloads are available for the OCI archive, lock, and receipt.

## Build from your own inputs

1. In **Base images**, register a CShells-compatible registry image with an `@sha256:` digest and declare its supported Linux platforms. Rivetline verifies the digest and platform during the build. Register a separate entry for a new digest.
2. In **Package sources**, connect a NuGet feed or mounted folder, or upload the `.nupkg` archives you want recipes to use.
3. Select **Use in a recipe** from the base image or package source. Choose the remaining inputs. Under **Packages to bake**, select one version per package. In **Startup and shell settings**, use the Hello preset or supply your host's CShells settings as JSON.
4. Choose **Review recipe** and approve the resolution if prompted. Choose **Save recipe**, then **Review build** to start a build. Find previous builds from the recipe or the **Builds** view.

Use the checkboxes in **Recipes**, **Base images**, **Package sources**, or **Builds** and choose **Move to Trash** to delete several items at once. The header checkbox selects matching rows. Changing the search keeps your selections, and the confirmation lists every selected item. You can also choose **Delete** from an item's details.

To delete an uploaded package version, open the upload source, choose **Versions** beside its package, then select the version and choose **Delete version**. Remote feeds and mounted folders are managed at their source. Studio can move their connection to Trash.

Existing recipes retain the inputs they already reference, including approved package graphs. Fresh dependency resolution skips deleted package versions. If a trusted source is in Trash, restore it or update the source rules before resolving again. Deleting a recipe keeps its build history. A build in Trash can finish and keeps its artifacts, which become downloadable again on restore.

In **Trash**, select any combination of items and choose **Restore selected**. The header checkbox selects matching rows and changing the search keeps your selections. Use **Restore** on a row to bring back just that item. If the source of a deleted package version is also in Trash, select both to make the version available for new recipes.

In the local Studio, select items in **Trash** and choose **Delete permanently**, or choose **Empty Trash** to review every item, including items hidden by search. The confirmation lists the items and their stored contents, along with anything that will stay in Trash and why. Items in use by remaining recipes, queued or running builds, or dependency rules stay available to those references. Permanent deletion applies to the local workspace. Copies you've already exported and packages in remote or mounted feeds are managed separately.

## Connect a package source

| What you have | Select in Package sources | How to connect |
| --- | --- | --- |
| A public NuGet feed | **Connect NuGet feed** | Enter its service index, such as `https://api.nuget.org/v3/index.json`. Use NuGet v3 by default or select v2 for a legacy service endpoint. |
| A private NuGet feed | **Connect NuGet feed** | Enter the HTTPS endpoint and the provider’s Basic authentication username and password or read token. Use **Update credentials** when rotating a token. |
| A folder of `.nupkg` archives | **Connect folder** | In self-hosted Studio, browse the worker’s feed mount, open the folder you want and give the source a name. |
| Individual package archives | **Create upload source** | Add the `.nupkg` files through **Add package archive**. |

Feedz, Azure Artifacts, GitHub Packages, and registry proxies can use their NuGet endpoints and the provider’s supported Basic credentials. Interactive sign-in and provider-specific credential plugins are outside this connection flow. Read the provider’s instructions for choosing a token with package read access. [NuGet guidance for authenticated feeds](https://learn.microsoft.com/en-us/nuget/consume-packages/consuming-packages-authenticated-feeds)

### Browse a mounted folder

In self-hosted Studio, open **Explore → Packages → Connect folder** or use **Connections → Package sources → Connect folder**. Start at **Mount root**, select a subfolder, or choose **Enter path** if you know its relative location. The picker shows the number of `.nupkg` files directly in the current folder. Select **Connect folder** to include its subfolders too.

The worker reads folders on the machine running Docker. Compose mounts `.artifacts/local-feeds` at `/feeds` by default. To use a different host directory, set `RIVETLINE_LOCAL_FEEDS` when you start Compose.

```bash
RIVETLINE_LOCAL_FEEDS=/absolute/path/to/nuget-archives docker compose up -d
```

Compose mounts that directory read-only. For example, selecting `team` connects `/feeds/team` to `/absolute/path/to/nuget-archives/team`. Studio saves only `team` with the source. It skips symbolic links. A network share works if it is already mounted on the Docker host.

**Explore → Packages** shows the worker path and the host path supplied by Compose. A relative host path is relative to the Compose project. If you override the volume mapping, match the worker’s `RIVETLINE_FEED_MOUNT_LABEL` to the host folder or leave it empty to hide the host path. This label is for display only. Anyone with access to local Studio can browse the mount, so mount only the directory you want to share.

Studio Cloud offers NuGet feeds and uploads. You can import the relative location of a mounted source in a backup, but you cannot browse or connect to a server folder there.

### Browse packages

Open the source to browse its packages, or choose **Use in a recipe** to select several packages at once. Search by name or use case-insensitive ID patterns such as `Elsa.Activities.*` or `MyPackage.?`. The browser shows up to 20 results at a time. **Select page** adds the visible packages at the versions shown. Use **Versions** to choose a different pin. Your selections carry across pages, searches, and changes to the prerelease filter.

Remote browsing follows the feed's search order and what it makes available. For wildcard searches Studio filters the feed’s results by package ID. Continue to the next page if Studio has more results to check. **Find exact ID** also works when a package is missing from browse results or a feed offers only exact lookup.

For recipes that supply their own inventory, the worker acquires the selected versions on the first build and retains their exact archive bytes for later builds. Include all required archives for these recipes. Credentials live in the worker’s private volume. Workspace files and CI bundles contain no passwords or tokens.

## Review a private package and its public dependencies

1. Connect the private feed and NuGet.org in **Package sources**. Open **Set trusted dependency sources**. Give the private feed a pattern such as `Contoso.*` and NuGet.org the default pattern `*`. Use exact IDs for exceptions. A source may have multiple rules. A package that matches a private rule must be available from that feed. [NuGet Package Source Mapping](https://learn.microsoft.com/en-us/nuget/consume-packages/package-source-mapping)
2. Open the private feed and select **Use in a recipe**. Find the private package and choose an exact version. **Resolve dependencies with NuGet** is on by default for a new recipe started from a NuGet feed. Choose the target framework of your base host, such as `net10.0` for the supplied stock host.
3. Select **Review recipe**. Check the names, versions, sources, and the packages that brought in each dependency. A missing dependency or conflicting version stops resolution. Fix the source rule or choose a compatible root version, then review again.
4. Select **Approve resolution → Save recipe**, then **Review build → Build reviewed packages**. The build uses the archives you approved. The review shows the full graph that Studio will bake. Selecting a package leaves its CShells feature activation up to your startup settings.
5. From the verified build, select **Download lock** or **Download CI bundle**. The bundle includes the recipe, pinned base image as an OCI layout, exact direct and transitive archives, hashes, and the reviewed source provenance. The recipe and bundle contain no feed URLs or credentials.

Trust rules apply to future resolutions across the workspace. An approved recipe keeps the same package graph when builds are repeated. Select **Resolve again** to review a fresh graph. Review again when you change the selected roots, source, base image, platform, or target framework.

If a baked feature fails to appear after NuGet resolves its dependencies, check [how the host shares CShells contracts](modular-apps.md#author-a-cshells-feature-package). Both startup modes use the executable in the pinned base image.

### Find missing packages for one image

If dependencies have no source rule, **Review recipe** names the affected image and offers **Find missing packages** inside its card. Studio checks the image’s package source first. Select any additional feeds you trust and Studio will try them in the order shown. When available, **Connect NuGet.org** adds that feed to the workspace and includes it in this search. Selected feeds can see the package IDs they receive. Set rules for private package names before searching.

The search respects existing rules, including a default `*` rule. If a mapped package is missing, check its assigned source or version. Studio keeps the selected versions and resolves transitive dependencies for this image only. Check the versions, sources and dependency paths, then **Approve resolution** and save the recipe. This pins the reviewed archives without changing workspace rules or startup feeds.

## Allow additional packages at startup

**Baked packages only** is the default. The stock host starts from the local package archives and strict lock embedded in the image. No NuGet feed is needed at startup.

For a recipe using the stock CShells Host, choose **Allow additional packages at startup** under **Startup packages**. Pick a connected HTTPS NuGet v3 feed and select **Allow feed** to reuse its connection details. For a private feed Studio should never contact, choose **Add deployment feed** and enter its service index. Choose or name the exact package IDs and versions to request. Enable any features they supply under **Configure shell features**.

For a private feed, enter an environment variable name such as `RIVETLINE_FEED_PRIVATE`. Supply its value through the deployment’s secret configuration. Nuplane accepts `username:password` or a bare read token. Studio stores the name of the variable in the image configuration. The build, OCI image, and replay bundle receive no credential values. [Nuplane feed credentials](https://github.com/valence-works/nuplane/blob/0.0.15/docs/wiki/Usage-Guide.md#feed-credentials)

For example, after exposing the secret as `RIVETLINE_FEED_PRIVATE` in the deployment environment:

```bash
docker run --rm -p 8080:8080 --env RIVETLINE_FEED_PRIVATE your-image:tag
```

Nuplane resolves the requested packages against the chosen feeds with the baked lock enforced. It records the combined graph in `/app/.nuplane/startup.lock.json`, then loads it under strict locking. Startup fails if it cannot restore the additional graph or preserve the baked pins. Additional packages and their dependencies are downloaded at deployment and are excluded from the image’s distribution lock. CI can still replay the image build offline from the exported bundle.

## Compare verified builds

On **Builds**, select two verified builds of one recipe and choose **Compare selected**. The newer build opens with the selected baseline. You can bookmark that comparison or choose another baseline. Search by recipe, platform, status, build ID or lock hash. Each build's **Inputs and toolchain** shows the recorded source, builder versions, lock and target digests. The elapsed time includes the queue when the build has a recorded completion event.

Open the newer build and expand **Compare builds**. Choose an earlier verified build of the same saved recipe by time and short ID. Studio reads the stored receipts. It ignores failed builds and items in Trash. Cloud history covers the most recent 100 active builds for the recipe.

Start with the saved recipe settings, including changes to the Hello endpoint, startup packages and capabilities. Studio flags changes to custom shell settings without showing their contents. Check the lock hash, toolchain, source revision and each target’s base image and package versions. The comparison flags changed package bytes even when the version is the same. A matching image manifest can have different OCI archive checksums. Use the verified manifest digest when promoting an image.

## Push verified images to a container registry

For Azure Preview, see [workspace connections](studio-cloud.md#workspace-connections). The steps below cover self-hosted Studio.

1. In self-hosted Studio, open **Administration → Connections → Container registries → Add registry**. Pick a provider and give the connection a name.
2. For **Docker Hub**, enter your username or organization as the namespace, then your Docker ID and access token. For **Azure Container Registry**, enter the login server (such as `myteam.azurecr.io`), a service principal client ID and its secret. For **Other OCI registry**, enter the HTTPS host and optional port without a scheme or path. The worker must trust its certificate. Grant read access for digest verification and write access for uploads.
3. On the recipe’s final build button, open the arrow and choose **Build & Push**. You can also use **Push to registry** on a verified build.
4. Choose a registry and select **Browse repositories** for each target, or enter a name directly. Studio adds the configured namespace to each name. Docker Hub lists only public repositories here. Enter private names directly, as you would for a registry that restricts listing.
5. Enter a shared tag and review the full references and repository visibility. **Check existing tags** looks up each destination without writing to it. An unconfirmed tag may already exist if the account lacks read access. Tags can change after the check. Choose a fresh tag to avoid replacing an existing release, then confirm the push.

The main Build action stays local. Studio checks every archive against the receipt before uploading and confirms each remote manifest digest. A failed push leaves the verified build available. Earlier targets may already be published. Check the per-image results, use **Update credentials** if needed, and select **Retry push** to publish again without rebuilding. Studio records the most recent attempt and never automatically resumes an interrupted push.

Registry connections are local to the Studio instance. The worker encrypts credentials in its credentials volume. Protect that volume because it also holds the encryption keys. Register destinations again after moving a workspace. Backups and CI bundles omit connections and credentials. Removing a registry leaves published images intact.

After a push, **Copy pinned reference** gives you the verified repository and digest for each confirmed image, for example `registry.example.org/team/backend@sha256:…`. A target without a confirmed digest has no copy action.

## Replay a Studio build in CI

For a single-platform build, open **Replay in CI → Set up a build pipeline** on the verified build. Choose GitHub Actions or Azure DevOps and download the YAML.

1. Extract **Download CI bundle** under `recipes/distribution/` in a private repository. Review the included packages and contexts before committing. Preserve exact file bytes, including line endings. Commit any `.gitkeep` files so Git keeps empty package feeds. For an older bundle with an empty locked package list, recreate the target’s missing `packageFeed` directory and add an empty `.gitkeep` there. A recipe saved from Studio's Git editor still needs the other files from the bundle.
2. Save the YAML as `.github/workflows/rivetline.yml` or `azure-pipelines.yml`. Adjust the working directory and artifact path together if you use another folder. Select a matching runner with Docker and Buildx. For Azure ARM64, supply your own Linux ARM64 pool.
3. Commit both to the default branch. Run the workflow manually under **Actions**, or create an Azure pipeline from the existing YAML and run it. The pipeline checks the exact lock hash, installs CLI 1.2.0 from NuGet.org, replays all targets and saves the images, receipt, lock and Git revision. Refresh the pipeline checksum after a reviewed lock change.

For a recipe with [logical connections](#logical-connections-and-application-requirements), the pipeline also builds Keelchart at a pinned commit, binds the reviewed plan to the new receipt and saves **application-requirements.json** with the images. This needs `git`, `jq` and access to GitHub. The YAML pins the approved plan, so download it again after changing a connection, even when the lock stays the same.

Build-only pipelines do not publish. To promote the original Studio build, download its archives, receipt and lock into one directory and use [the publishing script](../examples/RecipePipeline/ci/publish.sh) with a signed-in Docker client on your own runner. A replay may have a different manifest digest.

### Run the CLI yourself

Use **Download CI bundle** on a verified build. **Copy replay command** copies the locked build command for runners that have `rivetline` on their path.

Extract the entire bundle. On a runner with .NET 10, Docker and an OCI-capable Buildx builder, install the [CLI from NuGet.org](https://www.nuget.org/packages/ValenceWorks.Rivetline.Cli/1.2.0) into a dedicated directory and run it from the extracted bundle.

```bash
dotnet tool install ValenceWorks.Rivetline.Cli --version 1.2.0 --tool-path ./tools
./tools/rivetline build --recipe recipe.json \
  --lock distribution.lock.json --locked \
  --output replay
```

Use the platform shown in the Studio build and receipt. For an offline runner, preinstall the tool and cache the BuildKit image. Check whether the bundle includes its base images. Hello and other recipes using a preassembled inventory may still need registry access to fetch their pinned base.

The [Studio workflow](../.github/workflows/studio.yml) builds two Hello editions and runs the images with networking disabled. It also resolves a private root and two public dependencies, then stops the feeds. It replays the downloaded bundle with the packed CLI and network-disabled BuildKit, checks the original lock bytes, package hashes and base digest, and rejects a tampered archive.

See [Studio Cloud Preview](studio-cloud.md) for the hosted workspace experience and Azure deployment.

## Back up or move a workspace

Open **Backups** and select **Download workspace backup**. The ZIP captures reusable host definitions, custom base image pins, package sources, recipes and their startup and shell settings, trusted dependency source rules, stored package archives, and the approved package graphs used by recipes. It preserves deleted catalog items, package versions, and recipes for restore in Trash. Backups made by a local operator or cloud owner also contain workspace template preferences. An owner import restores those preferences if the destination has no saved template settings. The destination host retains its own configuration.

In the destination Studio, open **Backups**, choose the ZIP and select **Import backup**. Studio verifies the package archives before applying the import. Identical items are reused. Conflicting items get an **(imported)** copy with its references intact. The destination keeps an existing trusted source policy if it differs from the backup. A new workspace adopts the saved rules.

Backups can contain private package files and recipe text. Store them where those inputs are normally kept. Studio’s saved feed credentials, external mounted folders, build history and OCI artifacts stay with the original instance. Reconnect any private feeds with **Update credentials** and restore folder mounts as needed. Backups are limited to 2 GiB and recipes using bundled inputs need compatible built-in versions on the destination.

## Workbench origins

Studio adapts the job progress and polling model, the theme controls, and the Hello feature from [Nuplane Image Builder at `db86fadd`](https://github.com/valence-works/nuplane-image-builder/tree/db86fadd92aea38d9d0711acade0e4205cb73fc2), copyright Valence Works, under the MIT license. Recipes are assembled and verified through Rivetline.
