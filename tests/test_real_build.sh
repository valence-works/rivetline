#!/usr/bin/env bash
# Build a non-Elsa distribution using the packed SDK and run its replay in an empty image store.
set -euo pipefail

feed=$(cd "$1" && pwd)
mkdir "$2"
proof=$(cd "$2" && pwd)
version=$3
repo=$(cd "$(dirname "$0")/.." && pwd)
platform=$(docker info --format '{{.OSType}}/{{.Architecture}}')
case "$platform" in
    linux/aarch64|linux/arm64) platform=linux/arm64 ;;
    linux/x86_64|linux/amd64) platform=linux/amd64 ;;
    *) echo "This witness requires a native Linux ARM64 or AMD64 Docker engine." >&2; exit 1 ;;
esac
test "${EXPECTED_PLATFORM:-$platform}" = "$platform"
base=docker.io/library/alpine@sha256:49340b346798875b5592e5d420241f2f9cfba5f47e62ebb1446a1b34734e898f
docker_daemon=docker.io/library/docker@sha256:ff6bd2b68a433ad63bb88db1db2087d0e6d1a5a913b3ca42dfe3cb3bd6475881
mkdir "$proof/context"
echo 'Hello from the packed Rivetline SDK' > "$proof/context/message.txt"
revision=$(git -C "$repo" rev-parse HEAD)
jq -n --arg platform "$platform" --arg revision "$revision" --arg base "$base" '{
    schemaVersion: 1,
    source: {repository:"https://github.com/valence-works/rivetline", revision:$revision},
    targets:[{name:"greeting", platform:$platform, baseImage:$base, context:"context",
              assembly:{files:{"message.txt":"/proof.txt"}}}]
}' > "$proof/recipe.json"
python3 - "$feed" "$proof/NuGet.Config" <<'PY'
import sys
import xml.etree.ElementTree as ET
root = ET.Element("configuration")
sources = ET.SubElement(root, "packageSources")
ET.SubElement(sources, "clear")
ET.SubElement(sources, "add", key="build", value=sys.argv[1])
ET.SubElement(sources, "add", key="nuget.org", value="https://api.nuget.org/v3/index.json")
mapping = ET.SubElement(root, "packageSourceMapping")
ET.SubElement(ET.SubElement(mapping, "packageSource", key="build"), "package", pattern="ValenceWorks.Rivetline")
ET.SubElement(ET.SubElement(mapping, "packageSource", key="nuget.org"), "package", pattern="NuGet.Versioning")
ET.ElementTree(root).write(sys.argv[2])
PY

export NUGET_PACKAGES="$proof/packages"
project="$repo/examples/LocalConsumer/LocalConsumer.csproj"
dotnet restore "$project" --configfile "$proof/NuGet.Config" -p:RestorePackagesWithLockFile=false "-p:RivetlineVersion=$version"
dotnet run --project "$project" --no-restore -p:RestorePackagesWithLockFile=false "-p:RivetlineVersion=$version" \
    -- "$proof/recipe.json" "$proof/distribution"
lock="$proof/distribution/distribution.lock.json"
cp "$lock" "$proof/original.lock.json"
dotnet run --project "$project" --no-restore -p:RestorePackagesWithLockFile=false "-p:RivetlineVersion=$version" \
    -- "$proof/recipe.json" "$proof/replay" "$lock"
dotnet run --project "$project" --no-restore -p:RestorePackagesWithLockFile=false "-p:RivetlineVersion=$version" \
    -- --prepare "$proof/recipe.json" "$proof/prepared" "$lock"
prepared="$proof/prepared/targets/greeting/proof.txt"
cmp "$proof/context/message.txt" "$prepared"
test ! -e "$proof/prepared/build-receipt.json"
test "$(jq -er '.lockSha256' "$proof/prepared/prepare-receipt.json")" = "$(jq -er '.lockSha256' "$proof/replay/build-receipt.json")"
cmp "$lock" "$proof/original.lock.json"
receipt="$proof/replay/build-receipt.json"
archive="$proof/replay/greeting.oci.tar"
jq -e --arg platform "$platform" --arg base "$base" '
    .targets[0].platform == $platform and .targets[0].baseImage == $base
    and .targets[0].basePlatformDigest != ($base | split("@")[1]) and (.toolchain.buildKitVersions | length > 0)
' "$receipt" >/dev/null

python3 "$repo/tests/prepare_docker_archive.py" "$receipt" "$archive" "$proof/loadable.tar" rivetline-example:proof

name="rivetline-clean-${RANDOM}-$$"
docker pull --platform "$platform" "$docker_daemon"
docker create --privileged --network none --name "$name" --entrypoint dockerd "$docker_daemon" \
    --host unix:///var/run/docker.sock --storage-driver vfs --iptables=false --ip6tables=false \
    --ip-forward=false --ip-masq=false --bridge=none >/dev/null
trap 'docker rm -fv "$name" >/dev/null' EXIT
docker start "$name" >/dev/null
for attempt in $(seq 1 40); do
    if docker exec "$name" docker info > /dev/null 2>&1; then
        break
    fi
    sleep 1
done
test -z "$(docker exec "$name" docker image ls -aq)"
docker exec -i "$name" docker load < "$proof/loadable.tar"
config=$(jq -er '.targets[0].configDigest' "$receipt")
test "$(docker exec "$name" docker image inspect --format '{{.Id}}' rivetline-example:proof)" = "$config"
actual=$(docker exec "$name" docker run --pull never --rm --network none rivetline-example:proof cat /proof.txt)
test "$actual" = "$(cat "$prepared")"
printf '%s\n' "$actual" > "$proof/runtime.txt"
