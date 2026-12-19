#!/usr/bin/env bash
set -euo pipefail

resolve=false
if [[ ${1:-} == --resolve ]]; then
    resolve=true
    shift
fi
if [[ $# != 1 || -z ${RIVETLINE_TOOL_FEED:-} ]]; then
    echo "Set RIVETLINE_TOOL_FEED to the NuGet tool source, then run: bash ci/build.sh [--resolve] OUTPUT" >&2
    exit 2
fi

mkdir -p "$1"
output=$(cd "$1" && pwd -P)
cd "$(dirname "$0")/.."
commit=$(git rev-parse HEAD)

scratch=$(mktemp -d "${TMPDIR:-/tmp}/rivetline-pipeline.XXXXXX")
scratch=$(cd "$scratch" && pwd -P)
builder_created=false
cleanup() {
    if "$builder_created"; then
        docker buildx rm "$BUILDX_BUILDER" >/dev/null 2>&1 || true
    fi
    rm -rf "$scratch"
}
trap cleanup EXIT

export DOTNET_CLI_HOME="$scratch/dotnet"
export NUGET_PACKAGES="$scratch/packages"
export DOTNET_CLI_TELEMETRY_OPTOUT=1
export DOTNET_NOLOGO=1

# Trust only the configured tool feed. Keep feed and credential configuration outside the artifacts.
python3 - "$scratch/NuGet.Config" <<'PY'
import os
import sys
import xml.etree.ElementTree as ET

config = ET.Element("configuration")
sources = ET.SubElement(config, "packageSources")
ET.SubElement(sources, "clear")
ET.SubElement(sources, "add", key="rivetline", value=os.environ["RIVETLINE_TOOL_FEED"])
ET.ElementTree(config).write(sys.argv[1], encoding="utf-8", xml_declaration=True)
PY
dotnet tool restore --configfile "$scratch/NuGet.Config"

if [[ -z ${BUILDX_BUILDER:-} ]]; then
    export BUILDX_BUILDER="rivetline-recipe-$$-$RANDOM"
    docker buildx create --name "$BUILDX_BUILDER" --driver docker-container \
        --driver-opt image=moby/buildkit:v0.35.1@sha256:baf6138eb8c37644800c7c913fba051e840ebb9ba13eaf92d92ef9a1712d0b4c >/dev/null
    builder_created=true
fi

if "$resolve"; then
    dotnet tool run rivetline -- build --recipe distribution.recipe.json --output "$output"
else
    dotnet tool run rivetline -- build --recipe distribution.recipe.json \
        --lock distribution.lock.json --locked --output "$output"
    cp distribution.lock.json "$output/distribution.lock.json"
fi
test -s "$output/build-receipt.json"
printf '%s\n' "$commit" > "$output/repository-commit.txt"
