#!/usr/bin/env bash
set -euo pipefail

operation=${1:?operation required}
namespace=${OCIR_NAMESPACE:?OCIR_NAMESPACE is required}
revision=${GITHUB_SHA:?GITHUB_SHA is required}
regions=(sa-saopaulo-1 eu-frankfurt-1 us-sanjose-1)
index_type=application/vnd.oci.image.index.v1+json
manifest_type=application/vnd.oci.image.manifest.v1+json
declare -A proven=()

[[ $revision =~ ^[0-9a-f]{40}$ ]] || exit 2
case "$operation" in
  stage)
    arch=${2:?architecture required}
    [[ $arch == arm64 || $arch == amd64 ]] || exit 2
    proven[$arch]=${3:?proven image digest required}
    layout=${4:?OCI layout required}
    jq -e --arg digest "${proven[$arch]}" '.manifests | length == 1 and .[0].digest == $digest' "$layout/index.json" >/dev/null
    ;;
  promote)
    proven[arm64]=${2:?proven arm64 digest required}
    proven[amd64]=${3:?proven amd64 digest required}
    ;;
  *) exit 2 ;;
esac
for arch in "${!proven[@]}"; do
  [[ ${proven[$arch]} =~ ^sha256:[0-9a-f]{64}$ ]] || exit 2
done

work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT

repository_of() {
  echo "$1.ocir.io/$namespace/terrascale/terrascale"
}

require_digest() {
  local reference=$1 expected=$2 actual
  actual=$(oras resolve "$reference")
  if [[ "$actual" != "$expected" ]]; then
    echo "::error::Unexpected digest $actual for $reference, expected $expected" >&2
    return 1
  fi
}

verify_manifest() {
  local repository=$1 arch=$2 config
  local digest=${proven[$arch]}
  require_digest "$repository:$revision-$arch" "$digest"
  config=$(oras manifest fetch-config "$repository@$digest")
  jq -e --arg arch "$arch" --arg revision "$revision" '.architecture == $arch and .os == "linux" and .config.Labels["org.opencontainers.image.revision"] == $revision' <<< "$config" >/dev/null
  echo "Verified $repository@$digest (linux/$arch)"
}

stage_region() {
  local repository
  repository=$(repository_of "$1")
  oras copy --from-oci-layout "$layout@${proven[$arch]}" "$repository:$revision-$arch"
  verify_manifest "$repository" "$arch"
}

descriptor() {
  oras manifest fetch --descriptor "$1@${proven[$2]}" |
    jq -ce --arg arch "$2" --arg type "$manifest_type" 'select(.mediaType == $type) | {mediaType, digest, size, platform: {architecture: $arch, os: "linux"}}'
}

assemble_index() {
  local repository amd64 arm64
  repository=$(repository_of "${regions[0]}")
  amd64=$(descriptor "$repository" amd64)
  arm64=$(descriptor "$repository" arm64)
  jq -cjn --arg type "$index_type" --argjson amd64 "$amd64" --argjson arm64 "$arm64" \
    '{schemaVersion: 2, mediaType: $type, manifests: [$amd64, $arm64]}' > "$work/index.json"
  index="sha256:$(sha256sum "$work/index.json" | cut -d ' ' -f 1)"
}

index_region() {
  local repository
  repository=$(repository_of "$1")
  verify_manifest "$repository" amd64
  verify_manifest "$repository" arm64
  oras manifest push --media-type "$index_type" "$repository:$revision" "$work/index.json"
  require_digest "$repository:$revision" "$index"
  echo "Verified $repository@$index"
}

promote_region() {
  local repository
  repository=$(repository_of "$1")
  oras tag "$repository@$index" main
  require_digest "$repository:main" "$index"
}

run_regions() {
  local function_name=$1 region pid failed=0
  local -a pids=()
  for region in "${regions[@]}"; do
    "$function_name" "$region" &
    pids+=("$!")
  done
  for pid in "${pids[@]}"; do
    wait "$pid" || failed=1
  done
  return "$failed"
}

if [[ "$operation" == stage ]]; then
  run_regions stage_region
  echo "$arch=${proven[$arch]}" >> "${GITHUB_OUTPUT:-/dev/null}"
  result="linux/$arch at ${proven[$arch]}"
else
  assemble_index
  run_regions index_region
  previous=$(oras resolve "$(repository_of "${regions[0]}"):main" 2>/dev/null || true)
  [[ $previous =~ ^sha256:[0-9a-f]{64}$ ]] || previous=
  echo "previous=$previous" >> "${GITHUB_OUTPUT:-/dev/null}"
  run_regions promote_region
  echo "digest=$index" >> "${GITHUB_OUTPUT:-/dev/null}"
  result="index $index (linux/amd64 ${proven[amd64]}, linux/arm64 ${proven[arm64]})"
fi
echo "Verified $revision $result in ${regions[*]} in ${SECONDS}s" | tee -a "${GITHUB_STEP_SUMMARY:-/dev/null}"
