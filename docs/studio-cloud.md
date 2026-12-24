# Rivetline Studio Cloud Preview

Choose **Create an account** to sign up with email and password or GitHub through Rivetline’s hosted sign-in page. Create a workspace to start from the stock CShells host, or import an existing Studio backup from **Backups**.

For your first workspace, Studio suggests a name such as **Sipke’s workspace** from your sign-in profile, or **My workspace** if no suitable name is available. You can edit it before selecting **Create workspace**. Invited members can see the name.

A workspace owns its recipes, base image pins, package sources, build history, and artifacts. Use the **Workspaces** menu to switch between them. Workspace owners can create a single-use invitation link. An invitation expires after 24 hours and grants the member access to that workspace after sign-in.

Studio Cloud Preview builds Linux AMD64 images. It supports the bundled Hello package, uploaded archives, and approved HTTPS package sources and base images. You can import the configuration of a local folder source, then upload its packages to use them on the hosted service. Backups can include private package files and approved dependency reviews. Reconnect private feeds after import. Build-time feed credentials and deployment-time Nuplane credentials are separate.

Run a recipe from Studio and download its verified OCI archive, lock, receipt, or CI replay bundle. See [Rivetline Studio](studio.md) for the recipe and build workflow.

## Connect a private NuGet feed

In **Package sources → Connect NuGet feed**, a workspace owner can choose a supported private provider, paste its NuGet v3 service index, and supply a username and a read token. Choose **Verify and connect**, then browse packages or use **Find exact ID**. The service index must be reachable over public HTTPS. The packages can stay private.

| Provider | Example service index | Read credentials |
| --- | --- | --- |
| [Azure Artifacts](https://learn.microsoft.com/en-us/azure/devops/artifacts/nuget/dotnet-setup?view=azure-devops) | `https://pkgs.dev.azure.com/org/project/_packaging/feed/nuget/v3/index.json` | A nonempty username and a short-lived Packaging Read token. Omit the project segment for an organization feed. |
| Feedz | `https://f.feedz.io/org/repo/nuget/index.json` | Use the download credentials shown by the provider for your repository. |
| [GitHub Packages](https://docs.github.com/en/packages/working-with-a-github-packages-registry/working-with-the-nuget-registry) | `https://nuget.pkg.github.com/owner/index.json` | Your GitHub username and a classic token with `read:packages`. |

For a private feature that uses public dependencies, connect **NuGet.org** separately. Open **Package sources → Set trusted dependency sources**. Assign your internal prefix (for example, `Contoso.*`) to the private source and `*` to NuGet.org. Studio pins each selected root to the source you selected. An exact or more specific rule wins over a catch-all. Map every internal prefix before resolving so internal names stay on the private source.

Select the feature and a [registered base image](#bring-a-base-image-from-docker-hub-or-azure-container-registry). Choose **Review dependencies**, check the resolved sources and versions, approve the package list, then save and build. The CI bundle includes the approved package bytes and any staged private image layers. Keep the bundle private. Locked replay uses the archived inputs without the original feed or registry credentials.

Studio stores private feed credentials in Azure Key Vault and checks the workspace, source ID and destination before use. NuGet restore uses an isolated temporary configuration on the web service. Credentials stay out of recipes, backups, Batch jobs, locks and replay bundles. Members with access to artifacts or backups can read included packages. **Update credentials** verifies a replacement before saving. **Disconnect feed** removes saved access while preserving previous reviews and builds. Revoke the original token at the provider. Reconnect after transferring a backup to another workspace.

## Bring a base image from Docker Hub or Azure Container Registry

1. As a workspace owner, open **Base images → Add from registry**. You can also start in **Explore → Images**.
2. Choose **Docker Hub · Public** for anonymous access. For private images, choose **Connect registry** or select an existing connection. Read access is enough.
   - For Docker Hub, enter your namespace, Docker ID and a read-only personal access token. Open private repositories by path.
   - For ACR, enter the login server (for example, `orders.azurecr.io`), an optional repository prefix, and a repository token name and password or service principal client ID and secret. Limit pull access to the repositories you need. The login server and image data must be reachable over public HTTPS. The repository can stay private.
3. Browse repositories and tags, or enter a path such as `team/backend` and a tag such as `1.2` or a full `sha256:` digest. **Look up** works with repository read access even when listing the entire registry is disabled.
4. Choose **Register base image**. Check the registry and Linux AMD64 digest, give the image a name and confirm that you can share its layers with the workspace. Select **Verify and register**. For a multi-platform tag, Studio pins the Linux AMD64 manifest. Moving the tag cannot change an existing recipe.
5. Choose **Create host definition** to save shell and package settings, or **Use in a recipe** for the standard layout. Repeat for each host. When designing an application, choose the saved images in **Define hosts**.

Use images you trust that already run Nuplane and CShells. Studio verifies the manifest and configuration at registration. It cannot infer your host's runtime behavior. Hosted builds accept standard OCI or Docker layers, up to 128 layers per image and 512 MiB of compressed registry images per build. Images with inherited `ONBUILD` instructions or externally hosted layers are unsupported.

The owner starts builds that need a workspace registry connection. Before queuing the job, Studio fetches the exact pinned manifests, verifies each layer size and digest, and stages local OCI layouts. The Batch worker needs no registry credentials. **Treat CI bundles and output images as private** because workspace members with download access can read the original layers.

A portable application bundle references your registry images by digest. Register the same digests in the receiving workspace before importing the application or its backup. Use **Update credentials** to rotate credentials. After removing a registry, connect it again, look up the same repository and digest, and select **Reconnect pull access**. To adopt a newer image, register its new digest and update your recipe or create a new application version.

## Create your own application

Open **Applications** in a workspace. **Base images & packages** lets you build a single image without installing an application. **Elsa 4 Foundation** appears as an optional starting point when the operator supplies it. Picking an application in one browser tab leaves other tabs on their current version.

1. As a workspace owner, open **Applications → Create application**. Give it a name, ID and version such as `1.0.0`.
2. Add a host for each image. Select the stock CShells host, a [registered image](#bring-a-base-image-from-docker-hub-or-azure-container-registry) or an operator-approved Linux AMD64 base. To reuse a host, save it first in **Host setup → Host definitions**. The runtime kind, shell and Nuplane directories must match the image.
3. Choose packages from a connected source, or enter features already present in the image. Studio inspects the packages and resolves dependencies. Only declare built-in features that the image actually provides.
4. Choose baseline features, map optional features to contributions and capabilities, and name the presets. Review each host and choose **Check and export**.
5. Download the bundle, then select **Review installation**. Confirm that you trust the contents and select **Install application**. Choose a template, save a recipe, review its image plan and approve the build.

Applications share workspace feeds, base images, reusable host definitions and build history. Each installed version has its own recipe list, preset and capability library, host mappings and recipe templates. Members can use installed versions. Owners can create, import, download, archive and restore them. **Create new version** copies an application designed here. It leaves existing recipes on their original version. Archives can be restored from **Applications**.

To transfer a version, use **Download bundle** and **Import bundle** in the receiving workspace. A bundle contains the checked release, including its packaged inputs. Treat it as private. Imported releases keep their published design and do not carry the original workspace's editable draft. A workspace backup covers shared resources and the selected version's recipes and local definitions. Install the matching bundle before restoring that backup.

Cloud accepts Designer bundles up to 256 MiB with the same trusted planner revision, approved image pins and generated copy-only build files. Authoring does not run your application. Readiness settings travel with the bundle for use on a local worker. Test your runtime separately.

## Review a catalog upgrade

As a workspace owner, open **Applications → Check for updates** on the version you want to compare. Opening the workspace does not query any feeds.

1. For each host, review the package IDs before choosing **Check versions**. Only the selected feed receives those IDs. Use a prefix for large catalogs or private package families. Each check covers at most 200 IDs. Stable releases are the default. Select **Include prereleases** for preview packages. Check **Unchecked packages** before assuming everything is current.
2. For an application designed here, select direct package updates from the original source and choose **Review selected updates**. Studio copies the design into a new version. Resolve dependencies again, check the host plans, then choose **Check and export → Review installation**. Changing a filter clears that host's selections.
3. For an imported catalog, choose a trusted source explicitly to look up feature providers. To upgrade, use **Compare bundle** with a newer publisher ZIP for the same application ID. A version lookup alone cannot reproduce the publisher's design.
4. Review the capability definitions and preset selections, even if the names stayed the same. For each host, check the base image, package versions and dependencies, features, grouping hints and contribution mappings. A grouping hint helps Studio suggest a capability. It does not enable a feature. Investigate any package whose bytes changed at the same version.
5. Check the ZIP digest with the publisher. If you trust the release, choose **Install alongside existing version**. Existing recipes, approvals and locks stay on the original version. Comparing plans does not build or run images.

### Upgrade one saved recipe

As a workspace owner, open the **original** installed application version and go to **Recipes**. Select **Upgrade available** beside a composition recipe to compare it with the newest active version of the same application. Search for `upgrade available` to find eligible recipes. You can also open a recipe and choose **Upgrade recipe**. Neither path changes the saved recipe.

1. Choose a destination if several versions are available. Studio checks the existing plan and matches its preset, capabilities and host mapping to the destination. It preserves overrides. If the hosts changed or a selection has no unambiguous match, choose another version or recreate the selection there.
2. Review each image. Expand the details to inspect changed packages, selected and required features, settings, assets and pinned image inputs. Investigate packages that changed bytes without changing version.
3. Choose a name and select **Save upgraded copy**. Studio rechecks both plans before saving. If something changed, compare again. A duplicate name cannot overwrite an existing recipe.
4. The copy opens as a draft in the destination. Choose **Review build** to approve its new plan before building. The original recipe and its history remain available in the original application version.

## Build Elsa Backend and Studio together

1. Go to **Applications → Elsa 4 Foundation → Open application**. Under **Explore → Foundations**, expand **Pinned images** for the approved Docker Hub references or choose **Inspect preset** to see the composition. There is no need to register individual images or connect a feed first.
2. Select **Create recipe** and name the recipe. Leave **Run on a schedule** off for Core or enable it for recurring starts and the Timer activity. **Explore → Capabilities** shows the effect of this choice.
3. Choose **Review recipe**. The reviewed Core profile contains 156 Backend packages and 2 Studio packages. Scheduling adds one Backend package. Expand **Technical details** to inspect versions, hashes and features for each host.
4. Choose **Save recipe → Review build → Approve and build**. Both Linux AMD64 images use one Preview build. If the plan has changed, review the new inputs before approving again.
5. On the verified build, download **Backend OCI** (`server.oci.tar`) and **Studio OCI** (`studio.oci.tar`). One receipt and one lock cover both images. **Download CI bundle** includes the recipe, packaged inputs, contexts and lock for replay.

A Preview build creates the archives without running or publishing them. A workspace owner can [publish both images](#publish-a-verified-image) from that build or promote the pair through a pipeline.

## From a first build to CI

Choose **Recipes → Customize Hello** for a first build without credentials. Once the build is verified, download its CI bundle and open **Replay in CI → Set up a build pipeline**. The [pipeline guide](studio.md#replay-a-studio-build-in-ci) covers GitHub Actions and Azure DevOps. Use a private repository that can hold the package files. Use the publishing instructions on the build to promote the original archives from your own runner.

The Azure Preview deployment requests a worker when you press **Build image**. Opening review does not start a VM in this configuration.

## Workspace connections

When the operator enables connections for your workspace, its **Owner** can manage and use them. Members can keep creating recipes and running builds. A member can see the published reference in build history but cannot browse linked repositories or registries, commit, publish, or change credentials.

### Work with Git

1. Open **Git repositories → Link repository**. Use an HTTPS clone URL such as `https://github.com/team/distributions.git` or `https://dev.azure.com/team/project/_git/distributions`. Choose an existing branch and folder, usually `recipes`.
2. Expand **Access token** for a private repository or to commit. Use a dedicated account with the smallest repository permissions required. Enter the username and token separately. Signing in to Studio with GitHub does not grant repository access.
3. Open or create a recipe file. [Edit image targets and packages visually](studio.md#edit-a-recipe-visually) or switch to **JSON** for advanced settings. Review the diff, destination and branch before **Commit and push**. A push can start the repository’s CI. If the branch changes, review the newer version with your draft before committing. Use a working branch for protected repositories.
4. To save the exact recipe from a verified build, use **Save recipe to Git** on the build. Studio checks the recipe against its receipt and creates a new file. Only that recipe is committed. Supply its context, lock and package inputs separately for [strict replay](studio.md#replay-a-studio-build-in-ci). Keep private inputs out of public repositories.

Studio reads the branch when you open or reload it. There is no background mirroring or automatic execution of files from a remote branch. To replace a Git token, unlink and reconnect the repository. Unlinking leaves remote files intact.

### Publish a verified image

1. Open **Connections → Container registries → Add registry**. Choose Docker Hub and enter a namespace, Docker ID and token, or choose Azure Container Registry and enter its public login server, scoped username and token. Grant read access for digest verification and write access to each intended repository. Azure private endpoints and custom registry hosts are outside this Preview.
2. Open **Builds**, select a verified Linux AMD64 build outside Trash and choose **Push to registry**. Select one registry. For a paired build, choose a separate repository for each image and a shared tag. For example, in the `demo` namespace, use `elsa-backend` and `elsa-studio` with the tag `preview-1`.
3. Review both destinations, check repository visibility and use **Check existing tags** before choosing **Push images**. A push can replace an existing tag. Studio verifies every archive hash against the receipt before it uploads anything. It then uploads each original image and checks the remote manifest digest. Publishing uses no new build credit or Batch VM.
4. Under **Registry push**, use **Copy pinned reference** for each verified image. Wait for all images to be verified before deploying the set.

Registry writes are separate. If a push fails or is interrupted, the build stays verified and an earlier image may already be available. Check the remote tags, then choose **Retry push**. For unchanged destinations, Studio first rechecks previously confirmed tags without uploading those images again. You can still copy a previously verified digest while its current tag is unconfirmed. If a confirmed tag moved or disappeared, review the registry or choose a fresh tag for the set.

After pending pushes finish, use **Update credentials** or **Remove** on the connection. Removal leaves published images intact.

### Operator configuration

Before downgrading to a single-image publisher, let active pushes finish and check that no build has a pending publication. Older publishers cannot process paired pushes or preserve confirmation history on retry.

Private feed connections default off. Set `Cloud__PrivateFeeds=true` (Bicep parameter `privateFeeds`) and include the workspace in `Cloud__ConnectionWorkspaces`. The built-in private providers accept only their managed v3 endpoints. Other trusted HTTPS endpoints require operator approval through `approvedFeeds`. Self-hosted workers keep their existing feed options.

Git sync, registry pulls and publishing default off. Enable them independently with `Cloud__GitSync=true`, `Cloud__RegistryBases=true` and `Cloud__RegistryPublishing=true`. Set `Cloud__ConnectionWorkspaces` to a comma-separated list of workspace UUIDs. An empty value permits no workspaces. Use `*` only when intentionally enabling every workspace. The corresponding app template parameters are `gitSync`, `registryBases`, `registryPublishing` and `connectionWorkspaces`. Allow pending pushes to finish before disabling publishing.

PostgreSQL stores the connection destination and ID. The hosted app uses managed identity to store credentials in Key Vault under separate Git, registry and feed names. Studio enforces workspace and owner boundaries in the application. The vault is shared across workspaces. Backups and CI bundles omit connections and credentials. Batch receives neither Git nor registry credentials. Disconnecting disables the saved credential in Studio. Revoke the original token at the provider when it is no longer needed.

## Prepare a worker during review

Open a saved recipe and select **Review build**. When predictive provisioning is enabled, Studio can reserve a new Azure VM while you check the recipe. **Build image** works immediately, even while the worker is starting. Review alone never submits a build task, uploads recipe inputs or consumes a build credit. Azure charges for the VM while it runs.

An available worker shows its reservation deadline in local time. Reopening the same review preserves the original deadline. Studio checks capacity again when you start the build. If the reservation expired or preparation was unavailable, Studio requests capacity at build time. An accepted reservation adds **Using the worker requested during review** to the build output.

## Preview limits

Hosted Studio loads the Entitlements feature at startup. If its policy is missing, the cloud host cannot start.

- Each account can own up to five workspaces. Joining someone else's workspace uses no ownership slot.
- Each workspace can have one queued or running build at a time and start up to three builds in a rolling 24-hour window. Failed and archived builds still count during that window.
- The 2 GiB workspace catalog limit counts shared packages at every installed path. Downloadable build artifacts are stored separately.

Studio checks ownership while holding the account lock and checks build capacity while holding the workspace lock. It checks the catalog size before uploading a replacement. The [local hosting modes](studio.md#hosting-modes) omit Entitlements.

## Azure layout

The public app runs in Azure Container Apps. PostgreSQL stores accounts, workspace memberships, invitations, and durable build records. The app uses the OIDC issuer and subject to identify a person, so accounts with the same email address remain separate. Azure Blob Storage stores the workspace catalog and build artifacts. Key Vault stores private feed credentials and protects the web session key ring.

To speed up navigation, each Studio replica can reuse the extracted catalog for read-only pages such as Capabilities and Contributions. Every request still checks workspace membership and takes the workspace lock. Studio checks the blob version (ETag) before reuse. A change forces a fresh download. If storage cannot confirm the version, Studio does not serve the cached copy. The composition review sends your selections in a POST and works in temporary storage without uploading the workspace. Edits use a separate working directory and a conditional upload.

When a workspace is larger than 4 MiB, Studio opens Recipes and the application library by reading the ZIP directory and the ranges containing metadata. It skips installed application bundles and their package archives. Composition reviews fetch the packages in the plan. Upgrade reviews do this for both versions. Custom host mappings can also require the full inventory for that host to check for conflicting or missing features. Studio checks every planned package against its pin on every review, including when it reuses files. Each range must match the same blob version. A cached set of files can serve a request only if it includes everything that request needs. Saves, downloads and builds still open a complete copy.

For plans with at least 64 package objects, Studio splits downloads across four readers at 16 MiB and up to six at 96 MiB. It counts only missing bytes when choosing readers. Each reader handles adjacent packages in archive order, with up to 4 MiB of read-ahead. Local copies are balanced separately and still require verification. Small plans use a single reader. An interrupted or inconsistent range read discards the partial snapshot.

Studio stores each distinct installed package once per workspace ZIP. A versioned index maps each SHA-512 digest to its installed paths. Two versions with the same package name and version but different bytes remain separate. When comparing catalogs, Studio can reuse verified bytes from the first version without fetching them again for the second. Restored paths are independent files with their own Unix permission bits. Publisher bundles stay byte-for-byte intact for download. This change is internal to cloud storage. Recipe locks, exported backups and local workspaces keep their existing formats.

During selective reviews of installed applications, Studio reuses successful Keelchart CLI output only within the same workspace snapshot. The key covers the exact bytes of the intent, catalog, preset, mappings, inventory, planner revision and standalone CLI files. A different CLI layout runs normally without reuse. Studio retains at most eight outputs totaling 4 MiB per snapshot. Each use parses a fresh copy. Studio still validates the hosts, packages and contexts and computes the approval from scratch. Saves and builds run the planner independently.

During a read-only review, Studio verifies each retrieved object against its SHA-512 content address. It can retain a private copy of those exact bytes and the digest with the workspace snapshot. On subsequent reviews it compares the entire local file with that copy before reusing the digest, even if the file size and timestamp are unchanged. Copies at separate paths require independent comparisons. Every pin is still checked against its own expected digest. Repeated checks of one path within a single locked request can reuse that request’s result.

The replica reserves up to 224 MiB in total for verified package bytes across all snapshots, including active requests. Files over 48 MiB, legacy packages and files that do not fit use normal SHA-512 verification. The verified bytes follow the same eviction, version and failure rules as their snapshot. This optimization never supplies bytes or digests to saves or builds.

The cache uses temporary disk space. Each replica retains up to eight idle catalogs totaling at most 1 GiB of extracted file content. Entries expire after three minutes without use and are swept every 30 seconds. Larger catalogs remain usable within the workspace limit and are extracted on demand.

The app prepares an immutable build input archive. It identifies the build in a PostgreSQL record and publishes that identifier to Service Bus. The dispatcher submits the job to Azure Batch. Batch creates a temporary pool with one VM for that job. Every job receives short-lived URLs scoped to its exact blobs. The Ubuntu HPC VM runs a host task that uses the preinstalled worker or loads the private worker archive into Docker and starts the bundled Rivetline SDK without the Studio app’s identity. Leave Batch container mode off for this pool. Enabling it requires a container image in the task definition and prevents the host launcher from running. The build downloads become available after the worker produces and verifies the distribution receipt.

### Measuring composition and upgrade reviews

Opening a saved composition from Recipes immediately shows the selections already loaded in the list. This snapshot is read-only. Studio refreshes workspace access and checks that the preset and host pair are available before offering actions. **Edit recipe** loads the capability and mapping choices on demand. **Review build** stays disabled until the current composition passes validation. A failed check can be retried without leaving the recipe. No preview grants approval or changes a lock.

To diagnose an opening, use the browser Performance panel or add `timings=1` to the page query **before** the hash, then open a recipe or compare an upgrade. Filter the console for `RecipeTiming`. These local measurements contain fixed operation and phase names and milliseconds. Studio sends no browser telemetry. Each opening records only its initial attempt. A later edit can supersede that attempt. A retry or a change of destination is a separate server request.

- `rivetline.recipe.*` and `rivetline.upgrade.*` measure from link activation, or from routing for a direct URL. `route`, optional `preview`, `overview` and `ready` are cumulative milestones. The overview has fresh data. Ready means the review action is enabled in the DOM. Neither measures screen paint. Manual recipes finish at `manual` without a composition request.
- `workspace`, `metadata`, `request` and `render` are individual durations. They cover workspace refresh, any preset and host lookups, the review through response parsing, and applying the result. A failure, unavailable recipe, navigation away or superseding edit can end the attempt before readiness. Compare one action at a time with the matching server events by operation and time window. Exclude ambiguous matches.

After Studio verifies workspace membership, each composition or upgrade review request emits one structured `ReviewTiming` event at Information level under `ValenceWorks.Rivetline.Studio.Cloud.ReviewTimings`. The owner check runs later, so an upgrade request from a member without owner access can produce `outcome=rejected`. Set that logging category to Warning to disable collection. The event contains the operation kind, outcome, durations and counts. It omits workspace, application, package and user identifiers, request data, file paths and error text. Timings stay out of responses, approvals and locks.

- `accessMs` measures workspace access checks before the review timer starts. It excludes earlier authentication middleware.
- `elapsedMs` runs from the membership check's completion through the workspace transaction. It excludes browser work, authentication and the membership lookup. A review of an upgrade includes both versions.
- `lockMs` covers acquiring a database connection, opening the transaction and waiting for the workspace lock. `snapshotMs` covers opening or revalidating the workspace after taking the lock. A missing value means the step did not finish or did not run.
- `plannerMs` covers Keelchart invocations including process startup. `pinHashMs` measures file reads and SHA-512 checks against package pins. `manifestMs` covers inspecting package metadata. `contextMs` covers snapshotting and projecting image contexts. `cleanupMs` covers removing temporary plan directories. `plans` counts process launches, `pins` counts pin hash computations and `contentHashes` counts content hash computations. `compareMs` and `comparisons` measure file comparisons against verified snapshot bytes, including mismatches that require a fresh hash. The corresponding `reusedPlans`, `reusedPins` and `reusedContentHashes` count work avoided. Add the actual and reused counts to compare equivalent workloads.
- `fetchMs` covers selective package retrieval, including verifying content addresses and making independent files. With packages already present, `fetches` is zero. For small workspaces a full restore may already have loaded all packages during `snapshotMs`.
- Inside `fetchMs`, `openWorkMs` measures opening readers and reading the index, `extractWorkMs` includes range reads and disk writes, `contentHashWorkMs` measures SHA-512 checks of retrieved or reused objects, and `copyWorkMs` measures file copies. These are cumulative reader times. Up to six readers overlap, so their sum can exceed elapsed time. The event does not measure network latency in isolation.

For a comparison, use the same recipe, destination and replica. After more than three minutes of workspace inactivity, open the upgrade directly. In a separate cold run open the recipe first, then its upgrade. Repeat immediately to measure reuse. Check `outcome=ok` and compare the same operation counts before interpreting the timings.

### Upgrading and rolling back catalog storage

The new web app reads both formats. On the next successful catalog write, it rebuilds the index from the complete workspace and drops unreferenced objects. Reads and hosted build submissions do not convert storage. Near the workspace limit or when the index would exceed 16 MiB, Studio falls back to the original format so that a previously valid catalog still fits and rollback stays possible. Keep old writers offline once conversion begins.

An operator can convert one workspace without editing a recipe. Run the following in the new cloud web container with the workspace GUID. Use `compact` for the upgrade. Before rolling back to a reader that only supports the original format, pause writes and use `expand` for each converted workspace.

```sh
dotnet ValenceWorks.Rivetline.Studio.dll rewrite-cloud-catalog "$WORKSPACE_ID" compact
dotnet ValenceWorks.Rivetline.Studio.dll rewrite-cloud-catalog "$WORKSPACE_ID" expand
```

The command takes the workspace lock, restores the replacement into temporary storage and checks paths, file hashes and Unix file permissions before uploading under the original ETag. Compaction skips a replacement that would not shrink the blob. Allow temporary disk for the expanded catalog and a second ZIP.

## Deploy

Use the [Azure templates](../deploy/azure). Use the same Azure environment origin in the Auth0 application’s allowed callback URLs and the Studio deployment. Its callback is `/signin-oidc`. Enable self-service signup on the database connection and enable the GitHub social connection for this application. The hosted login page can expose additional connections without changing the Studio identity or membership model.

Set the web application secret in Key Vault under `studio-oidc`. Publish the hosted container image to the instance’s private registry, pin its digest in the deployment, and provide the per-job Docker worker image archive in the private artifact container. The worker archive uses the local image name `rivetline-cloud-task:worker`.

Deploy `storage.bicep` and `platform.bicep` in the dedicated resource group. If PostgreSQL has no local capacity, set `postgresLocation` to an available EU region. The template supplies private DNS and VNet peering. Pass `databasePassword` through a secure parameter. Copy the platform output values into the `app.bicep` deployment parameters. Provide the Auth0 issuer, client ID, exact web image digest, and the blob name of the matching worker image archive. The platform template stores the database connection in Key Vault and assigns permissions to the application managed identity.

## Upgrade or roll back the hosted worker

The dispatcher selects the configured worker when it submits a job. Version 1.2 can accept Git-free recipes that a 1.1 worker cannot read. Pause new submissions and predictive reviews, drain existing jobs, then upgrade the worker archive and any gallery image before enabling the 1.2 web app. Use a new immutable blob name and a matching gallery version. Keep both versions available during rollout.

Before downgrading, pause submissions and reviews again. Keep the compatible dispatcher and worker running until the following query returns no rows and idle reservations have expired. Confirm the associated Batch jobs have finished before switching the web app and worker back together.

```sql
SELECT workspace_id, id, state FROM rivetline.builds WHERE state IN ('Queued', 'Running');
```

If an older worker already rejected an accepted build, restore the compatible deployment first. An operator can retry that exact input with [retry-worker-build.sql](../deploy/azure/retry-worker-build.sql). Confirm the failure was a worker mismatch, the original Batch task has stopped, the original `input.zip` still exists and there is no `output.zip`. Verify the SHA-256 of the archived recipe bytes against `document.hostedInput.recipeSha256`. Keep submissions paused during recovery.

```sh
psql -X -v workspace="$WORKSPACE_ID" -v build="$BUILD_ID" -v recipe="$RECIPE_SHA256" \
  -f deploy/azure/retry-worker-build.sql
```

Supply the full hash including `sha256:`. The script requires a matching failed, unarchived build and an idle workspace. It reuses the saved input, build ID and history. The dispatcher uses a fresh Batch job, which can incur compute costs. It verifies output against the original staged targets and recipe hash. Check the original build in Studio for the verified receipt. If the script reports no matching row, recheck the record before retrying.

## Enable the application library

Set the Bicep parameter `applicationLibrary` or the environment variable `Cloud__ApplicationLibrary` to `true`. The default is off. Supply a trusted Keelchart installation using `Cloud__PlannerRoot` (a directory with `cli/keelchart.dll` and `revision`). It defaults to the existing operator profile directory when configured. For a generic installation, supply just the planner and leave `Cloud__ApplicationProfile` unset. Keep the planner read-only. Workspaces cannot upload a planner. The existing Preview limits, source and base allowlists and isolated build workers continue to apply.

## Install a hosted application profile

The web operator can supply one trusted, read-only application profile alongside the stock host. Workspace members can select its capabilities. The web service runs the operator's Keelchart CLI and verifies the reviewed composition again before queuing the immutable inputs. A workspace backup cannot install or change that planner. Keep the profile and its executable files out of public images and source control.

For the Elsa example, first [stage the reviewed Keelchart pilot](studio.md#elsa-core-pilot). Set `EXAMPLE` to the [Foundation example directory](https://github.com/elsa-workflows/elsa-recipes/tree/db9e6a7b68ef187e29119bf8cfa5d32533e695f7/examples/foundation-core-scheduling) in a trusted checkout. Run these steps from the Rivetline root, with a fresh output directory and a private registry tag in `WEB_IMAGE`.

```bash
python3 "$EXAMPLE/prepare.py"
python3 examples/elsa-core/stage-foundation-pair.py \
  .artifacts/keelchart "$EXAMPLE" .artifacts/profile --hosted
cat src/ValenceWorks.Rivetline.Studio/Dockerfile deploy/azure/Dockerfile.profile | \
  docker buildx build --platform linux/amd64 --build-context profile=.artifacts/profile \
    -f - --tag "$WEB_IMAGE" --load .
```

Staging checks the Foundation source and both base pins against the [host contract](../examples/elsa-core/host-contracts/foundation/contract.json). The example prepares the pinned packages from the Elsa 4 Feedz index and NuGet.org. The private image sets `Cloud__ApplicationProfile=/opt/rivetline/profile`. Use the same profile step for subsequent web releases, or mount the trusted directory read-only and set this variable to its path. Omitting the setting keeps the standard cloud host without an application profile.

The [Preview template](../deploy/azure/app.bicep) lists the exact `approvedBaseImages` and `approvedFeeds` values. They map to indexed `Cloud__ApprovedBaseImages__0` and `Cloud__ApprovedFeedEndpoints__0` settings and subsequent indexes. Each image requires the full registry path and digest. A new tag or digest needs a new review. The hosted profile must use approved Linux AMD64 images with baked inventories. Keep stock image and manual feed registration separate from the profile.

For local verification, set `RIVETLINE_CHECK_PROFILE` to the staged directory and run `dotnet run --project tests/StudioChecks`. Set `RIVETLINE_CHECK_PROFILE_BUILD=1` to also assemble the pair with Buildx and verify the resulting archives and CI bundle.

## Configure faster Azure builds

These switches are independent and off by default. Local builds and the CLI are unchanged.

1. Produce the Linux AMD64 worker archive tagged `rivetline-cloud-task:worker` with the full Git SHA in the OCI revision label. Store it privately as `workers/<sha>.tar`.
2. Start a clean Gen2 Ubuntu HPC 22.04 VM with Docker and AzCopy. Give its temporary managed identity permission to read only that archive. Set `WORKER_REVISION` to the SHA, `WORKER_URL` to the unsigned HTTPS blob URL, and `BUILDKIT_IMAGE` to the digest-pinned image in [worker.sh](../src/ValenceWorks.Rivetline.Studio/worker.sh). Run [install-worker.sh](../deploy/azure/install-worker.sh) as root. Verify both image IDs and the Buildx version.
3. Revoke the temporary access, remove provisioning artifacts, clean cloud-init state, deprovision the guest and capture a [generalized Azure Compute Gallery image](https://learn.microsoft.com/en-us/azure/batch/batch-sig-images) in the Batch region. Use a private, versioned replica. Give the Studio Batch caller access to that image. Delete the temporary VM and disks after capture.
4. Set `workerGalleryImage` in the app template (environment variable `Cloud__WorkerGalleryImage`) to the full gallery version resource ID. The worker revision must match the configured archive name. Rebuild the gallery version when the worker or BuildKit pin changes. Clear this setting to return to the archive launcher.
5. Set `predictiveWorkers` (`Cloud__PredictiveWorkers`) to true for a dedicated single-pool Batch account. A review reserves at most one empty job across the service. Each workspace can start one reservation per ten minutes. A review is claimable for four minutes. Batch enforces a five-minute deadline on abandoned jobs, followed by pool deletion. An actual build takes priority over an idle reservation and may wait for Azure to release the pool. Claimed workers are never reused for subsequent builds.

Measure review-to-click time separately from click-to-receipt time. A faster click-to-receipt measurement can include work that moved earlier. Compare each with a similar build on the same VM size.
