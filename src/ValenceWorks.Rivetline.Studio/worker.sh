#!/usr/bin/env bash
set -euo pipefail

docker info --format 'Docker engine {{.ServerVersion}} · {{.OSType}}/{{.Architecture}}'
if ! docker buildx inspect "$BUILDX_BUILDER" >/dev/null 2>&1; then
    docker buildx create --name "$BUILDX_BUILDER" --driver docker-container \
        --driver-opt image=moby/buildkit:v0.35.1@sha256:baf6138eb8c37644800c7c913fba051e840ebb9ba13eaf92d92ef9a1712d0b4c
fi

exec dotnet ValenceWorks.Rivetline.Studio.dll "$@"
