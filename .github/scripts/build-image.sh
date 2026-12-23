#!/usr/bin/env bash
set -euo pipefail

arch=${1:?architecture required}
runtime="$RUNNER_TEMP/runtime"
layout="$RUNNER_TEMP/terrascale-oci"
mkdir "$runtime"
cp -a "$RUNNER_TEMP/publish" "$runtime/out"
bash scripts/prepare-image.sh "$runtime"
echo "$arch publish cache hit: ${CACHE_HIT:-false}" >> "$GITHUB_STEP_SUMMARY"
du -sh "$runtime/"{deps,out} >> "$GITHUB_STEP_SUMMARY"
podman build \
  --platform "linux/$arch" \
  --format oci \
  --timestamp 0 \
  --file ./Dockerfile \
  --build-arg PUBLISH_STAGE=scratch \
  --build-context "published=$runtime" \
  --build-arg "TS_SENTRY_RELEASE=terrascale@${GITHUB_SHA}" \
  --build-arg "TS_BUILD_TIME=$(git log -1 --format=%ct "$GITHUB_SHA")" \
  --label "org.opencontainers.image.source=https://github.com/${GITHUB_REPOSITORY}" \
  --label "org.opencontainers.image.revision=${GITHUB_SHA}" \
  --tag localhost/terrascale:build \
  "$runtime"
podman push --format oci --compression-level 1 --digestfile "$RUNNER_TEMP/image.digest" localhost/terrascale:build "oci:$layout"
digest=$(cat "$RUNNER_TEMP/image.digest")
[[ $digest =~ ^sha256:[0-9a-f]{64}$ ]]
jq -e --arg digest "$digest" '.manifests | length == 1 and .[0].digest == $digest' "$layout/index.json"
podman image rm localhost/terrascale:build
image=$(podman pull --quiet "oci:$layout")
[[ $(podman image inspect --format '{{.Digest}}' "$image") == "$digest" ]]
echo "image=$image" >> "$GITHUB_OUTPUT"
echo "digest=$digest" >> "$GITHUB_OUTPUT"
