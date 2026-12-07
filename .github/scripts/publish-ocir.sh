#!/usr/bin/env bash
set -euo pipefail

source=${1:?source image digest}
tags=${2:?comma-separated tags}
namespace=${OCIR_NAMESPACE:?OCIR_NAMESPACE is required}

[[ $source =~ @sha256:[0-9a-f]{64}$ ]] || { echo "Expected digest-pinned source image, got: $source" >&2; exit 2; }
digest=${source##*@}
source_repo=${source%@*}
package=${source_repo##*/}

IFS=, read -ra tag_list <<< "$tags"
(( ${#tag_list[@]} > 0 )) || { echo "At least one tag is required" >&2; exit 2; }

mirror_region() {
  local region=$1
  local repository="${region}.ocir.io/${namespace}/terrascale/${package}"
  if [[ "$source_repo" != "$repository" ]]; then
    oras copy "$source" "${repository}:${tag_list[0]}"
  else
    oras tag "${repository}@${digest}" "${tag_list[0]}"
  fi
  local actual
  actual=$(oras manifest fetch --descriptor "${repository}:${tag_list[0]}" | jq -er .digest)
  [[ "$actual" == "$digest" ]]
  for tag in "${tag_list[@]:1}"; do
    oras tag "${repository}@${digest}" "$tag"
    [[ "$(oras resolve "${repository}:${tag}")" == "$digest" ]]
  done
  echo "MIRRORED ${repository}@${digest} (${tags})"
}

pids=()
for region in sa-saopaulo-1 eu-frankfurt-1 us-sanjose-1; do
  mirror_region "$region" &
  pids+=("$!")
done

failed=0
for pid in "${pids[@]}"; do
  wait "$pid" || failed=1
done
exit "$failed"
