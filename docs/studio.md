# Rivetline Studio

Manage recipes, pinned base images, NuGet package sources, and image builds. Studio and its build worker use the same Rivetline SDK as the CLI.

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

Studio listens on loopback. The Compose worker has access to the selected Docker engine. Use this milestone on a trusted local workstation. Both services run from images built from the checkout. The sample uses the pinned [stock CShells Host release](https://github.com/valence-works/nuplane-image-builder/releases/tag/v0.1.0-preview.3), which is available for Linux AMD64 and ARM64.

Editions and build results persist in `.artifacts/studio-workspace` by default. Set `RIVETLINE_WORKSPACE` to choose another folder or `RIVETLINE_STUDIO_PORT` to choose another port. `docker compose down` stops Studio and its worker.

## Start with the Hello sample

1. In **Recipes**, select **Build Hello sample**. Studio uses the stock host and a locally packed Hello feature. The build page shows package verification, image assembly, and OCI verification.
2. Select **Open recipe**, then **Create variant**. Name the variant **Hello Base**, clear **Enable the Hello endpoint in the default shell**, and select **Save and build**.
3. Both images contain the same baked NuGet archive. Hello enables the feature in CShells and serves `/demo/hello`. Hello Base runs the same host with the feature disabled and returns HTTP 404 for that endpoint.
4. On the verified **Hello Base** build, choose **Download CI bundle**. Individual downloads are available for the OCI archive, lock, and receipt.

## Build from your own inputs

1. In **Base images**, register a CShells-compatible registry image with an `@sha256:` digest and declare its supported Linux platforms. Rivetline verifies the digest and platform during the build. Register a separate entry for a new digest.
2. In **Package sources**, connect a NuGet feed or mounted folder, or upload the `.nupkg` archives you want recipes to use. Include any dependencies the host does not already provide.
3. Select **Use in a recipe** from the base image or package source. Choose the remaining inputs, select one version per package, and use the Hello preset or supply your host's CShells settings as JSON.
4. Select **Create and build** to save the recipe and watch its progress. Find previous builds from the recipe or the **Builds** view.

Archiving a base image or package source removes it from new recipe selections. Existing recipes retain access to their pinned inputs. Archive a recipe to stop new builds while retaining its build history, or restore it to build again.

## Connect a package source

| What you have | Select in Package sources | How to connect |
| --- | --- | --- |
| A public NuGet feed | **Connect NuGet feed** | Enter its service index, such as `https://api.nuget.org/v3/index.json`. Use NuGet v3 by default or select v2 for a legacy service endpoint. |
| A private NuGet feed | **Connect NuGet feed** | Enter the HTTPS endpoint and the provider’s Basic authentication username and password or read token. Use **Update credentials** when rotating a token. |
| A folder of `.nupkg` archives | **Connect folder** | Mount the host directory into the worker, then enter a relative folder. Use `.` for the root of the mount. |
| Individual package archives | **Create upload source** | Add the `.nupkg` files through **Add package archive**. |

Feedz, Azure Artifacts, GitHub Packages, and registry proxies can use their NuGet endpoints and the provider’s supported Basic credentials. Interactive sign-in and provider-specific credential plugins are outside this connection flow. Read the provider’s instructions for choosing a token with package read access. [NuGet guidance for authenticated feeds](https://learn.microsoft.com/en-us/nuget/consume-packages/consuming-packages-authenticated-feeds)

For a folder outside the default `.artifacts/local-feeds` mount:

```bash
RIVETLINE_LOCAL_FEEDS=/absolute/path/to/nuget-archives docker compose up -d
```

The worker reads the mount without writing to it. Flat folders and hierarchical NuGet feeds work, including a network share already mounted on the Docker host. Choose **Use in a recipe**, search for a package or enter its exact ID, then select the version. Enable **Include prerelease versions** when needed.

The worker acquires the selected versions on the first build and retains their exact archive bytes for later builds. Use a new version if the package changes. Credentials live in the worker’s private volume. Workspace files and CI bundles contain no passwords or tokens. The CI bundle includes the acquired packages so replay can proceed without the original feed.

## Replay the second edition in CI

Extract the bundle into a checkout. It contains `recipe.json`, `distribution.lock.json`, the Dockerfile and shell settings, the exact sample package archive, and its SHA-512 inventory. On a runner with Rivetline, Docker, and an OCI-capable Buildx builder:

```bash
rivetline build --recipe editions/hello-base/recipe.json \
  --lock editions/hello-base/distribution.lock.json --locked \
  --output artifacts/hello-base
```

Use the platform shown in the Studio build and receipt. Commit the entire extracted bundle so the relative paths resolve in CI. To install the unpublished preview tool from source, use the local packaging and installation steps in the [Studio workflow](../.github/workflows/studio.yml).

That workflow starts the same Compose services in GitHub Actions, registers the base and uploads the package for the second edition, and downloads that edition’s bundle. It replays the bundle with the packed CLI outside Studio and verifies that the lock bytes, package hashes, and selected base digest match. It also checks the running images with networking disabled. Hello returns HTTP 200, and the locked replay of Hello Base returns HTTP 404. The workflow retains the bundle, receipts, and result.

## Workbench origins

Studio adapts the job progress and polling model, the theme controls, and the Hello feature from [Nuplane Image Builder at `db86fadd`](https://github.com/valence-works/nuplane-image-builder/tree/db86fadd92aea38d9d0711acade0e4205cb73fc2), copyright Valence Works, under the MIT license. Recipes are assembled and verified through Rivetline.
