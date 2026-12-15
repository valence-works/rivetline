# Rivetline Studio

Build two editions of the same modular ASP.NET Core app, then replay an exported edition in CI. Studio and its build worker use the same Rivetline SDK as the CLI.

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

## Build Hello and create a second edition

1. Select **Build Hello**. Studio uses the stock host and a locally packed Hello sample feature. Watch the build through package verification, image assembly, and OCI verification.
2. Select **Duplicate edition** and name the copy **Hello Base**. Clear **Enable the Hello feature**, then select **Build edition**.
3. Open either edition to see its build history. Both images contain the same baked NuGet archive. The first edition enables the feature in CShells and serves `/demo/hello`. The second runs the same host with the feature disabled and returns HTTP 404 for that endpoint.
4. On the verified **Hello Base** build, choose **Download CI bundle**. The build also offers the OCI archive, lock, and receipt individually.

The milestone exposes the stock base and bundled package source. Both editions can choose either platform. The configured Buildx builder needs to support the selected platform.

## Replay the second edition in CI

Extract the bundle into a checkout. It contains `recipe.json`, `distribution.lock.json`, the Dockerfile and shell settings, the exact sample package archive, and its SHA-512 inventory. On a runner with Rivetline, Docker, and an OCI-capable Buildx builder:

```bash
rivetline build --recipe editions/hello-base/recipe.json \
  --lock editions/hello-base/distribution.lock.json --locked \
  --output artifacts/hello-base
```

Use the platform shown in the Studio build and receipt. Commit the entire extracted bundle so the relative paths resolve in CI. To install the unpublished preview tool from source, use the local packaging and installation steps in the [Studio workflow](../.github/workflows/studio.yml).

That workflow starts the same Compose services in GitHub Actions, creates both editions, and downloads the second edition’s bundle. It replays the bundle with the packed CLI outside Studio and verifies that the lock bytes, package hashes, and selected base digest match. It also checks the running images with networking disabled. Hello returns HTTP 200, and the locked replay of Hello Base returns HTTP 404. The workflow retains the bundle, receipts, and result.

## Workbench origins

Studio adapts the job progress and polling model, the theme, and the Hello feature from [Nuplane Image Builder at `db86fadd`](https://github.com/valence-works/nuplane-image-builder/tree/db86fadd92aea38d9d0711acade0e4205cb73fc2), copyright Valence Works, under the MIT license. Recipes are assembled and verified through Rivetline.
