#!/usr/bin/env bash
# Run as root on a clean, disposable Ubuntu HPC image builder. Grant its system
# identity read access only to the immutable worker archive, never tenant data.
set -euo pipefail
: "${WORKER_URL:?}" "${WORKER_REVISION:?}" "${BUILDKIT_IMAGE:?}"
[[ "$WORKER_REVISION" =~ ^[0-9a-f]{40}$ && "$BUILDKIT_IMAGE" =~ @sha256:[0-9a-f]{64}$ ]]
[[ "$WORKER_URL" = https://*/artifacts/workers/"$WORKER_REVISION".tar ]]
stage=$(mktemp -d)
trap 'rm -rf "$stage"' EXIT
export AZCOPY_AUTO_LOGIN_TYPE=MSI AZCOPY_LOG_LOCATION="$stage" AZCOPY_JOB_PLAN_LOCATION="$stage"
timeout 180 azcopy copy "$WORKER_URL" "$stage/worker.tar" --from-to=BlobLocal --check-md5=FailIfDifferent --log-level=ERROR --output-level=essential </dev/null
docker load -i "$stage/worker.tar"
worker=rivetline-cloud-task:worker
test "$(docker inspect -f '{{index .Config.Labels "org.opencontainers.image.revision"}}' "$worker")" = "$WORKER_REVISION"
docker pull "$BUILDKIT_IMAGE" --platform linux/amd64 --quiet
docker run --rm --pull=never --entrypoint docker "$worker" buildx version
docker run --rm --pull=never --entrypoint dotnet "$worker" --version
docker image inspect --format 'installed {{.Id}}' "$worker" "$BUILDKIT_IMAGE"
