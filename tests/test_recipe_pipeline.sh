#!/usr/bin/env bash
# Prove the consumer workflow on real local Git pushes and an isolated registry.
set -euo pipefail

if [[ $# != 2 ]]; then
    echo "Usage: bash tests/test_recipe_pipeline.sh TOOL_FEED NEW_EVIDENCE_DIRECTORY" >&2
    exit 2
fi
export RIVETLINE_TOOL_FEED
RIVETLINE_TOOL_FEED=$(cd "$1" && pwd -P)
mkdir "$2"
export PIPELINE_PROOF
PIPELINE_PROOF=$(cd "$2" && pwd -P)
repo=$(git rev-parse --show-toplevel)
author="$PIPELINE_PROOF/author"
remote="$PIPELINE_PROOF/remote.git"
mkdir "$PIPELINE_PROOF"/{hooks,runs,registry-auth}

git init -q --bare --initial-branch main "$remote"
git -C "$remote" config core.hooksPath "$PIPELINE_PROOF/hooks"
git init -q --initial-branch main "$author"
git -C "$author" config user.name "Rivetline CI proof"
git -C "$author" config user.email "proof@example.org"
git -C "$author" config commit.gpgsign false
git -C "$repo" archive HEAD:examples/RecipePipeline | tar -xf - -C "$author"
git -C "$author" add .
git -C "$author" commit -qm "Add the locked distribution recipe"

export RIVETLINE_REGISTRY_NETWORK="rivetline-recipe-proof-$$-$RANDOM"
export RIVETLINE_REGISTRY_PLAINTEXT=1
export REGISTRY_DOCKER_CONFIG="$PIPELINE_PROOF/registry-auth"
registry_container="$RIVETLINE_REGISTRY_NETWORK"
runtime_ref=
cleanup() {
    if [[ -n $runtime_ref ]]; then
        docker image rm "$runtime_ref" >/dev/null 2>&1 || true
    fi
    docker rm -fv "$registry_container" >/dev/null 2>&1 || true
    docker network rm "$RIVETLINE_REGISTRY_NETWORK" >/dev/null 2>&1 || true
}
trap cleanup EXIT
docker network create "$RIVETLINE_REGISTRY_NETWORK" >/dev/null
docker run -d --name "$registry_container" --network "$RIVETLINE_REGISTRY_NETWORK" --network-alias registry \
    -p 127.0.0.1::5000 \
    docker.io/library/registry@sha256:478f5cb50b0be69cec368703677c25cfc92f69b47dc35ad0d79f797f461f00d2 >/dev/null
port=$(docker port "$registry_container" 5000/tcp)
registry_url="http://$port"
curl --silent --show-error --fail --retry 10 --retry-connrefused --retry-delay 1 "$registry_url/v2/" >/dev/null

cat > "$PIPELINE_PROOF/hooks/post-receive" <<'HOOK'
#!/usr/bin/env bash
set -euo pipefail
repo=$(git rev-parse --absolute-git-dir)
while IFS= read -r variable; do
    unset "$variable"
done < <(git rev-parse --local-env-vars)
while read -r _ revision ref; do
    [[ $ref == refs/heads/main ]] || continue
    run="$PIPELINE_PROOF/runs/$revision"
    mkdir "$run"
    git clone --quiet --no-checkout "$repo" "$run/checkout"
    git -C "$run/checkout" checkout --quiet --detach "$revision"
    if bash "$run/checkout/ci/build.sh" "$run/distribution" > "$run/build.log" 2>&1 &&
       bash "$run/checkout/ci/publish.sh" "$run/distribution" registry:5000/rivetline-proof "sha-$revision" \
           > "$run/published-images.txt" 2> "$run/publish.log"; then
        printf 'published\n' > "$run/result"
    else
        printf 'failed\n' > "$run/result"
        cat "$run/build.log" >&2
        if [[ -f $run/publish.log ]]; then
            cat "$run/publish.log" >&2
        fi
    fi
done
HOOK
chmod +x "$PIPELINE_PROOF/hooks/post-receive"

git -C "$author" push "$remote" main
good=$(git -C "$author" rev-parse HEAD)
run="$PIPELINE_PROOF/runs/$good"
distribution="$run/distribution"
test "$(cat "$run/result")" = published
test "$(cat "$distribution/repository-commit.txt")" = "$good"
test "$(wc -l < "$run/published-images.txt")" -eq 2
cmp "$author/distribution.lock.json" "$distribution/distribution.lock.json"
git -C "$run/checkout" diff --exit-code HEAD

case "$(docker info --format '{{.Architecture}}')" in
    aarch64|arm64) architecture=arm64 ;;
    x86_64|amd64) architecture=amd64 ;;
    *) echo "This runtime proof requires Linux ARM64 or AMD64 Docker." >&2; exit 1 ;;
esac
digest=$(python3 - "$distribution/build-receipt.json" "$architecture" <<'PY'
import json
import sys
with open(sys.argv[1]) as stream:
    target, = (item for item in json.load(stream)["targets"] if item["platform"] == "linux/" + sys.argv[2])
    print(target["imageManifestDigest"])
PY
)
runtime_ref="$port/rivetline-proof/greeting-$architecture@$digest"
docker pull --platform "linux/$architecture" "$runtime_ref"
actual=$(docker run --rm --pull never --network none --platform "linux/$architecture" "$runtime_ref" cat /proof.txt)
test "$actual" = "$(cat "$author/context/message.txt")"

# A bad archive must prevent publication of every target.
cp -R "$distribution" "$PIPELINE_PROOF/tampered"
printf 'tampered\n' >> "$PIPELINE_PROOF/tampered/greeting-amd64.oci.tar"
if bash "$author/ci/publish.sh" "$PIPELINE_PROOF/tampered" registry:5000/rivetline-proof tampered \
    > "$PIPELINE_PROOF/tampered-publish.log" 2>&1; then
    echo "Tampered OCI archive was accepted." >&2
    exit 1
fi
grep -q 'Receipt hash mismatch for greeting-amd64.oci.tar' "$PIPELINE_PROOF/tampered-publish.log"

# A stale lock must fail CI after a real push, without a receipt or a publish step.
printf 'Unreviewed context change\n' >> "$author/context/message.txt"
git -C "$author" add context/message.txt
git -C "$author" commit -qm "Change the image context without refreshing the lock"
git -C "$author" push "$remote" main
bad=$(git -C "$author" rev-parse HEAD)
failed="$PIPELINE_PROOF/runs/$bad"
test "$(cat "$failed/result")" = failed
grep -q 'assembly context changed since the distribution was locked' "$failed/build.log"
test ! -e "$failed/distribution/build-receipt.json"
test ! -e "$failed/published-images.txt"
for target in greeting-arm64 greeting-amd64; do
    for rejected_tag in "sha-$bad" tampered; do
        status=$(curl --silent --show-error --output /dev/null --write-out '%{http_code}' \
            "$registry_url/v2/rivetline-proof/$target/manifests/$rejected_tag")
        test "$status" = 404
    done
done

{
    printf 'Accepted push %s\n' "$good"
    printf 'Native linux/%s image ran by registry manifest digest and printed: %s\n' "$architecture" "$actual"
    printf 'Rejected stale-lock push %s and a tampered archive; no registry tags were created for either.\n' "$bad"
    printf 'Verified registry manifests:\n'
    cat "$run/published-images.txt"
} | tee "$PIPELINE_PROOF/result.txt"
