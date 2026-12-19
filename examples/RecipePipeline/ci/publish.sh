#!/usr/bin/env bash
set -euo pipefail

if [[ $# != 3 || ! $2 =~ ^[a-z0-9][a-z0-9.:-]*/[a-z0-9._/-]+$ || ! $3 =~ ^[a-zA-Z0-9_][a-zA-Z0-9_.-]{0,127}$ ]]; then
    echo "Usage: bash ci/publish.sh ARTIFACT_DIRECTORY REGISTRY_HOST/REPOSITORY_PREFIX TAG" >&2
    exit 2
fi
output=$(cd "$1" && pwd -P)
prefix=$2
tag=$3
plan=$(mktemp)
trap 'rm -f "$plan"' EXIT

# Validate all files against the committed receipt before writing any registry tags.
python3 - "$output" > "$plan" <<'PY'
import hashlib
import json
import re
import sys
from pathlib import Path

output = Path(sys.argv[1])
receipt = json.loads((output / "build-receipt.json").read_text())

def verify_hash(path, expected):
    digest = hashlib.sha256()
    with path.open("rb") as stream:
        for chunk in iter(lambda: stream.read(1024 * 1024), b""):
            digest.update(chunk)
    if "sha256:" + digest.hexdigest() != expected:
        raise SystemExit(f"Receipt hash mismatch for {path.name}")

if receipt["schemaVersion"] != 1 or not receipt["targets"]:
    raise SystemExit("Expected a complete Rivetline v1 receipt.")
verify_hash(output / "distribution.lock.json", receipt["lockSha256"])
seen = set()
for target in receipt["targets"]:
    name = target["name"]
    digest = target["imageManifestDigest"]
    if (not re.fullmatch(r"[a-z0-9]+(?:-[a-z0-9]+)*", name) or name in seen
            or target["archive"] != f"{name}.oci.tar" or not re.fullmatch(r"sha256:[0-9a-f]{64}", digest)):
        raise SystemExit("Receipt contains an invalid target.")
    seen.add(name)
    verify_hash(output / target["archive"], target["archiveSha256"])
    print(name, digest, sep="\t")
PY

image=ghcr.io/regclient/regctl:v0.12.0@sha256:bca3e56b307cc7eaae19b9d804a32254f00a042aaa9eabca9b786ac137494100
docker_options=(--rm --user "$(id -u):$(id -g)" --mount "type=bind,source=$output,target=/artifacts,readonly")
regctl_options=()
auth_directory=${REGISTRY_DOCKER_CONFIG:-${DOCKER_CONFIG:-$HOME/.docker}}
if [[ -f $auth_directory/config.json ]]; then
    auth_directory=$(cd "$auth_directory" && pwd -P)
    docker_options+=(--mount "type=bind,source=$auth_directory,target=/docker-config,readonly" --env DOCKER_CONFIG=/docker-config)
fi
if [[ -n ${RIVETLINE_REGISTRY_NETWORK:-} ]]; then
    docker_options+=(--network "$RIVETLINE_REGISTRY_NETWORK")
fi
if [[ ${RIVETLINE_REGISTRY_PLAINTEXT:-0} == 1 ]]; then
    : "${RIVETLINE_REGISTRY_NETWORK:?Plaintext is for the isolated local registry only}"
    regctl_options+=(--host "reg=${prefix%%/*},tls=disabled")
fi

while IFS=$'\t' read -r name expected; do
    reference="$prefix/$name:$tag"
    docker run "${docker_options[@]}" "$image" "${regctl_options[@]}" image import "$reference" "/artifacts/$name.oci.tar"
    actual=$(docker run "${docker_options[@]}" "$image" "${regctl_options[@]}" image digest "$reference")
    if [[ $actual != "$expected" ]]; then
        echo "Registry digest mismatch for $reference" >&2
        exit 1
    fi
    printf '%s@%s\n' "${reference%:*}" "$actual"
done < "$plan"
