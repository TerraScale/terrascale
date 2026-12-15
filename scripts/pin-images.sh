#!/usr/bin/env bash
set -euo pipefail

cd "$(dirname "${BASH_SOURCE[0]}")/.."

pattern='[a-z0-9][a-z0-9._/-]*:[A-Za-z0-9._-]+@sha256:[0-9a-f]{64}'
files=(Dockerfile .github/workflows/*.yml)
changed=0
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT

for file in "${files[@]}"; do
  refs="$(grep -oE "$pattern" "$file" || true)"
  [[ -n "$refs" ]] || continue
  mapfile -t unique_refs < <(sort -u <<< "$refs")
  content="$(cat "$file")"
  original="$content"
  for pinned in "${unique_refs[@]}"; do
    name="${pinned%@*}"
    old="${pinned#*@}"
    manifest_file="$work/manifest.json"
    skopeo inspect --raw "docker://$name" > "$manifest_file"
    new="sha256:$(sha256sum "$manifest_file" | cut -d ' ' -f 1)"
    kind="$(jq -er '.mediaType' "$manifest_file")"
    case "$kind" in
      application/vnd.oci.image.index.v1+json|application/vnd.docker.distribution.manifest.list.v2+json) ;;
      *) echo "pin-images: $name resolves to $kind, not a multi-arch index" >&2; exit 1 ;;
    esac
    for platform in linux/amd64 linux/arm64; do
      if ! jq -e --arg p "$platform" 'any(.manifests[]; (.platform.os + "/" + .platform.architecture) == $p)' "$manifest_file" >/dev/null; then
        echo "pin-images: $name@$new has no $platform image" >&2
        exit 1
      fi
    done
    if [[ "$new" == "$old" ]]; then
      echo "unchanged $file $name@$old"
    else
      content="${content//"$name@$old"/"$name@$new"}"
      echo "changed   $file $name $old -> $new"
      changed=1
    fi
  done
  if [[ "$content" != "$original" ]]; then
    printf '%s\n' "$content" > "$file"
  fi
done

if ((changed == 0)); then
  echo "all image pins are current"
fi
