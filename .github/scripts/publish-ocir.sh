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
  index)
    proven[arm64]=${2:?proven arm64 digest required}
    proven[amd64]=${3:?proven amd64 digest required}
    ;;
  index-early)
    arch=${2:?architecture required}
    [[ $arch == arm64 || $arch == amd64 ]] || exit 2
    proven[$arch]=${3:?proven image digest required}
    ;;
  tag)
    index=${2:?index digest required}
    [[ $index =~ ^sha256:[0-9a-f]{64}$ ]] || exit 2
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

wait_all() {
  local pid failed=0
  for pid in "$@"; do
    wait "$pid" || failed=1
  done
  return "$failed"
}

run_regions() {
  local function_name=$1 region
  local -a pids=()
  for region in "${regions[@]}"; do
    "$function_name" "$region" &
    pids+=("$!")
  done
  wait_all "${pids[@]}"
}

require_digest() {
  local reference=$1 expected=$2 actual
  actual=$(oras resolve "$reference")
  if [[ "$actual" != "$expected" ]]; then
    echo "::error::Unexpected digest $actual for $reference, expected $expected" >&2
    return 1
  fi
}

require_revision() {
  local repository=$1 arch=$2 config
  config=$(oras manifest fetch-config "$repository@${proven[$arch]}")
  jq -e --arg arch "$arch" --arg revision "$revision" '.architecture == $arch and .os == "linux" and .config.Labels["org.opencontainers.image.revision"] == $revision' <<< "$config" >/dev/null || {
    echo "::error::$repository@${proven[$arch]} is not linux/$arch at revision $revision" >&2
    return 1
  }
}

verify_manifest() {
  local repository=$1 arch=$2 tagged
  require_digest "$repository:$revision-$arch" "${proven[$arch]}" &
  tagged=$!
  require_revision "$repository" "$arch"
  wait "$tagged"
  echo "Verified $repository@${proven[$arch]} (linux/$arch)"
}

stage_region() {
  local repository
  repository=$(repository_of "$1")
  oras copy --no-tty --concurrency 10 --from-oci-layout "$layout@${proven[$arch]}" "$repository:$revision-$arch"
  verify_manifest "$repository" "$arch"
}

descriptor() {
  oras manifest fetch --descriptor "$1@${proven[$2]}" |
    jq -ce --arg arch "$2" --arg type "$manifest_type" 'select(.mediaType == $type) | {mediaType, digest, size, platform: {architecture: $arch, os: "linux"}}' > "$work/$2.json"
}

assemble_index() {
  local repository pid
  repository=$(repository_of "$1")
  descriptor "$repository" amd64 &
  pid=$!
  descriptor "$repository" arm64
  wait "$pid"
  jq -cjs --arg type "$index_type" '{schemaVersion: 2, mediaType: $type, manifests: .}' "$work/amd64.json" "$work/arm64.json" > "$work/index.json"
  index="sha256:$(sha256sum "$work/index.json" | cut -d ' ' -f 1)"
}

is_indexed() {
  [[ $(oras resolve "$(repository_of "$1"):$revision" 2>/dev/null) == "$index" ]]
}

has_other() {
  [[ $(oras resolve "$(repository_of "$1"):$revision-$other" 2>/dev/null) == "${proven[$other]}" ]]
}

write_index() {
  assemble_index us-sanjose-1
  if run_regions is_indexed; then
    echo "Every region already has $index"
  else
    run_regions index_region
  fi
}

index_region() {
  local repository amd64 arm64
  repository=$(repository_of "$1")
  verify_manifest "$repository" amd64 &
  amd64=$!
  verify_manifest "$repository" arm64 &
  arm64=$!
  oras manifest push --media-type "$index_type" "$repository:$revision" "$work/index.json"
  require_digest "$repository:$revision" "$index"
  wait_all "$amd64" "$arm64"
  echo "Verified $repository@$index"
}

tag_region() {
  local repository
  repository=$(repository_of "$1")
  oras tag "$repository@$index" main
  require_digest "$repository:main" "$index"
}

case "$operation" in
  stage)
    run_regions stage_region
    echo "$arch=${proven[$arch]}" >> "${GITHUB_OUTPUT:-/dev/null}"
    result="linux/$arch at ${proven[$arch]}"
    ;;
  index)
    write_index
    echo "digest=$index" >> "${GITHUB_OUTPUT:-/dev/null}"
    result="index $index (linux/amd64 ${proven[amd64]}, linux/arm64 ${proven[arm64]})"
    ;;
  index-early)
    other=amd64
    [[ $arch == arm64 ]] || other=arm64
    proven[$other]=$(oras resolve "$(repository_of us-sanjose-1):$revision-$other" 2>/dev/null || true)
    if [[ ! ${proven[$other]} =~ ^sha256:[0-9a-f]{64}$ ]] || ! run_regions has_other; then
      echo "The linux/$other image is not in every region yet, so its job writes the index"
      exit 0
    fi
    write_index
    result="early index $index (linux/amd64 ${proven[amd64]}, linux/arm64 ${proven[arm64]})"
    ;;
  tag)
    previous=$(oras resolve "$(repository_of "${regions[0]}"):main" 2>/dev/null || true)
    [[ $previous =~ ^sha256:[0-9a-f]{64}$ ]] || previous=
    echo "previous=$previous" >> "${GITHUB_OUTPUT:-/dev/null}"
    run_regions tag_region
    result="main at $index"
    ;;
esac
echo "Verified $revision $result in ${regions[*]} in ${SECONDS}s" | tee -a "${GITHUB_STEP_SUMMARY:-/dev/null}"
