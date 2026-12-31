#!/usr/bin/env bash
set -euo pipefail
root="$(cd "$(dirname "$0")" && pwd)"
if ! command -v dart >/dev/null; then
  [[ $(uname -sm) == "Linux x86_64" ]] || { echo "Install dart on PATH and use bun build.ts" >&2; exit 1; }
  cache="${XDG_CACHE_HOME:-$HOME/.cache}/terrascale/dart/3.14.5"
  if [[ ! -x "$cache/dart-sdk/bin/dart" ]]; then
    command -v unzip >/dev/null || { echo "Install unzip with sudo apt-get install unzip" >&2; exit 1; }
    mkdir -p "$cache"
    temp=$(mktemp -d "$cache/download.XXXXXX")
    trap 'rm -rf "$temp"' EXIT
    curl -fsSL --retry 3 https://storage.googleapis.com/dart-archive/channels/stable/release/3.14.5/sdk/dartsdk-linux-x64-release.zip -o "$temp/sdk.zip"
    echo "a3adc63537fd9b84a3cc53bd3efff002f9360afb73ca9da6c43e1295e1b1051c  $temp/sdk.zip" | sha256sum -c -
    unzip -q "$temp/sdk.zip" -d "$temp"
    mv -T "$temp/dart-sdk" "$cache/dart-sdk" || test -x "$cache/dart-sdk/bin/dart"
    rm -rf "$temp"
  fi
  export PATH="$cache/dart-sdk/bin:$PATH"
fi
if command -v bun >/dev/null; then exec bun "$root/build.ts" "$@"; fi
exec bash "$root/../guest-dart/scripts/run.sh" "$root/build.ts" "$@"
