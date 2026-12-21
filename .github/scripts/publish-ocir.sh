#!/usr/bin/env bash
set -euo pipefail

operation=${1:?operation required}
layout=${3:-}
digest=${2:?proven image digest required}
namespace=${OCIR_NAMESPACE:?OCIR_NAMESPACE is required}
revision=${GITHUB_SHA:?GITHUB_SHA is required}
regions=(sa-saopaulo-1 eu-frankfurt-1 us-sanjose-1)

[[ $digest =~ ^sha256:[0-9a-f]{64}$ && $revision =~ ^[0-9a-f]{40}$ ]] || exit 2
case "$operation" in
  stage)
    jq -e --arg digest "$digest" '.manifests | length == 1 and .[0].digest == $digest' "${layout:?OCI layout required}/index.json" >/dev/null
    ;;
  promote) ;;
  *) exit 2 ;;
esac

verify_region() {
  local repository=$1 actual config
  if [[ "$operation" != promote ]]; then
    oras copy --from-oci-layout "$layout@$digest" "$repository:$revision"
  fi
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
  local function_name=$1 region pid failed=0
  local -a pids=()
  for region in "${regions[@]}"; do
    "$function_name" "$region.ocir.io/$namespace/terrascale/terrascale" &
    pids+=("$!")
  done
  for pid in "${pids[@]}"; do
    wait "$pid" || failed=1
  done
  return "$failed"
}

run_regions verify_region
if [[ "$operation" != stage ]]; then
  previous=$(oras resolve "${regions[0]}.ocir.io/$namespace/terrascale/terrascale:main" 2>/dev/null || true)
  [[ $previous =~ ^sha256:[0-9a-f]{64}$ ]] || previous=
  echo "previous=$previous" >> "${GITHUB_OUTPUT:-/dev/null}"
  run_regions promote_region
fi
echo "Verified $revision at $digest in ${regions[*]} in ${SECONDS}s" >> "${GITHUB_STEP_SUMMARY:-/dev/null}"
