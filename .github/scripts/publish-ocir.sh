#!/usr/bin/env bash
set -euo pipefail

layout=${1:?OCI layout required}
digest=${2:?proven image digest required}
namespace=${OCIR_NAMESPACE:?OCIR_NAMESPACE is required}
revision=${GITHUB_SHA:?GITHUB_SHA is required}
regions=(sa-saopaulo-1 eu-frankfurt-1 us-sanjose-1)

[[ $digest =~ ^sha256:[0-9a-f]{64}$ && $revision =~ ^[0-9a-f]{40}$ ]] || exit 2
jq -e --arg digest "$digest" '.manifests | length == 1 and .[0].digest == $digest' "$layout/index.json" >/dev/null

stage_region() {
  local repository=$1 actual config
  oras copy --from-oci-layout "$layout@$digest" "$repository:$revision"
  actual=$(oras resolve "$repository:$revision")
  if [[ "$actual" != "$digest" ]]; then
    echo "::error::Unexpected digest $actual for $repository:$revision, expected $digest" >&2
    return 1
  fi
  config=$(oras manifest fetch-config "$repository@$digest")
  jq -e --arg revision "$revision" '.architecture == "arm64" and .os == "linux" and .config.Labels["org.opencontainers.image.revision"] == $revision' <<< "$config" >/dev/null
  echo "Verified $repository@$digest"
}

promote_region() {
  local repository=$1 actual
  oras tag "$repository@$digest" main
  actual=$(oras resolve "$repository:main")
  [[ "$actual" == "$digest" ]]
}

run_regions() {
  local operation=$1 region pid failed=0
  local -a pids=()
  for region in "${regions[@]}"; do
    "$operation" "$region.ocir.io/$namespace/terrascale/terrascale" &
    pids+=("$!")
  done
  for pid in "${pids[@]}"; do
    wait "$pid" || failed=1
  done
  return "$failed"
}

run_regions stage_region
run_regions promote_region
echo "Verified $revision at $digest in ${regions[*]} in ${SECONDS}s" >> "${GITHUB_STEP_SUMMARY:-/dev/null}"
