# Quickstart

This example exercises the CLI with a small image. For a host that loads features from baked NuGet packages, see [Package a modular ASP.NET Core app](modular-apps.md).

Build a Linux container from a pinned Alpine base, then replay its lock. This example uses a local copy of the preview tool and downloads the base from Docker Hub.

## Prerequisites

- .NET 10 SDK.
- Docker Engine and Buildx with an OCI exporter, such as a `docker-container` builder.
- A shell, Git, and access to NuGet.org and Docker Hub for this example. Run the commands in Bash or Zsh.

## Pack and install the preview tool

```sh
work=$(cd "$(mktemp -d)" && pwd -P)
git clone https://github.com/valence-works/rivetline.git "$work/rivetline"
repo="$work/rivetline"
git -C "$repo" switch --detach 929b8230bd073c343dd4b07ce18ef14e405d0d4e

dotnet restore "$repo/Rivetline.slnx" --locked-mode
dotnet build "$repo/Rivetline.slnx" -c Release --no-restore
dotnet pack "$repo/src/ValenceWorks.Rivetline.Cli" \
  -c Release --no-build -o "$work/feed"

cat > "$work/NuGet.Config" <<EOF_CONFIG
<configuration>
  <packageSources>
    <clear />
    <add key="rivetline-local" value="$work/feed" />
  </packageSources>
</configuration>
EOF_CONFIG

dotnet tool install ValenceWorks.Rivetline.Cli \
  --version 0.1.0-preview.1 \
  --tool-path "$work/bin" \
  --configfile "$work/NuGet.Config"
```

Choose an existing OCI-capable builder, or create one for the walkthrough. The example uses BuildKit `v0.35.1` pinned by the digest used in [hosted CI](https://github.com/valence-works/rivetline/actions/runs/49617262633).

```sh
builder="rivetline-quickstart-$$"
docker buildx create --name "$builder" --driver docker-container \
  --driver-opt image=moby/buildkit:v0.35.1@sha256:baf6138eb8c37644800c7c913fba051e840ebb9ba13eaf92d92ef9a1712d0b4c
export BUILDX_BUILDER="$builder"
```

## Write one recipe and context

```sh
mkdir -p "$work/demo/context"
cd "$work/demo"
printf 'Hello from Rivetline\n' > context/message.txt
cat > context/Dockerfile <<'EOF_DOCKERFILE'
FROM rivetline-base
COPY message.txt /proof.txt
EOF_DOCKERFILE

platform=linux/arm64
# Use linux/amd64 instead when building on a native AMD64 runner.
revision=$(git -C "$repo" rev-parse HEAD)
cat > distribution.recipe.json <<EOF_RECIPE
{
  "schemaVersion": 1,
  "source": {
    "repository": "https://github.com/valence-works/rivetline",
    "revision": "$revision"
  },
  "targets": [
    {
      "name": "greeting",
      "platform": "$platform",
      "baseImage": "docker.io/library/alpine@sha256:49340b346798875b5592e5d420241f2f9cfba5f47e62ebb1446a1b34734e898f",
      "context": "context"
    }
  ]
}
EOF_RECIPE
```

The example records the pinned Rivetline source revision used for the walkthrough. For a real distribution, use the consumer repository and exact revision that produced the recipe and context. Paths in the recipe are relative to the recipe file.

## Build and replay

```sh
rivetline="$work/bin/rivetline"

"$rivetline" build --recipe distribution.recipe.json --output ./first-build

"$rivetline" build \
  --recipe distribution.recipe.json \
  --lock ./first-build/distribution.lock.json \
  --locked --output ./replay
```

The first build creates `distribution.lock.json`, `greeting.oci.tar`, and `build-receipt.json`. Replay keeps the supplied lock bytes intact and writes a new archive and receipt under `replay`. Review the receipt before handing off any archive. On failure, a directory can contain a lock or partial artifacts without a success receipt.

The [native SDK witness](https://github.com/valence-works/rivetline/blob/929b8230bd073c343dd4b07ce18ef14e405d0d4e/tests/test_real_build.sh) demonstrates importing from an empty Docker image store. It adds Docker import metadata to a copy for compatibility with the classic image store and keeps the original OCI archive intact.

If you created a builder for this walkthrough, remove it when finished.

```sh
docker buildx rm "$builder"
```

Continue with [recipes and locks](recipe-and-lock.md), or learn how to [call the SDK](sdk.md).
