#!/usr/bin/env bash
set -euo pipefail

digest=${1:?image digest required}
target=${2:?target folder required}
registry=${REGISTRY_IMAGE:-docker://us-sanjose-1.ocir.io/${OCIR_NAMESPACE:?OCIR_NAMESPACE is required}/terrascale/terrascale}

[[ $digest =~ ^sha256:[0-9a-f]{64}$ ]] || { echo "::error::Not an image digest: $digest" >&2; exit 2; }
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT

skopeo copy --quiet --retry-times 3 --override-os linux --override-arch amd64 "$registry@$digest" "dir:$work/image"
mkdir -p "$work/root/app" "$work/root/usr/share/dotnet"
jq -r '.layers[].digest | ltrimstr("sha256:")' "$work/image/manifest.json" | while read -r layer; do
  tar -tf "$work/image/$layer" > "$work/names"
  if grep -qE '^(\./)?(app|usr/share/dotnet)/.' "$work/names"; then
    tar -xf "$work/image/$layer" -C "$work/root" --no-same-owner --no-same-permissions
  fi
done
rm -rf "$target"
mkdir -p "$target/dotnet"
cp -a "$work/root/app/." "$target/"
cp -a "$work/root/usr/share/dotnet/." "$target/dotnet/"
[[ -x $target/TerraScale.Server && -s $target/TerraScale.Server.dll && -s $target/libe_sqlite3.so && -x $target/dotnet/dotnet && -d $target/dotnet/shared/Microsoft.AspNetCore.App ]] || {
  echo "::error::The image $digest does not contain the server and its .NET runtime" >&2
  exit 1
}
echo "Took the server and its runtime out of $digest ($(du -sh "$target" | cut -f 1))"
