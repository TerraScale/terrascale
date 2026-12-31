#!/usr/bin/env bash
set -euo pipefail
root="$(cd "$(dirname "$0")" && pwd)"
command -v javac >/dev/null || { echo "Install JDK 21 with sudo apt-get install openjdk-21-jdk" >&2; exit 1; }
installed="$(command -v kotlinc-js || true)"
if [[ -z "$installed" ]] || ! grep -q '^2\.3\.20-' "$(dirname "$(realpath "$installed")")/../build.txt" 2>/dev/null; then
  [[ $(uname -sm) == "Linux x86_64" ]] || { echo "Install kotlinc-js 2.3.20 on PATH and use bun build.ts" >&2; exit 1; }
  cache="${XDG_CACHE_HOME:-$HOME/.cache}/terrascale/kotlin/2.3.20"
  if [[ ! -x "$cache/kotlinc/bin/kotlinc-js" ]]; then
    command -v unzip >/dev/null || { echo "Install unzip with sudo apt-get install unzip" >&2; exit 1; }
    mkdir -p "$cache"
    temp=$(mktemp -d "$cache/download.XXXXXX")
    trap 'rm -rf "$temp"' EXIT
    curl -fsSL --retry 3 https://github.com/JetBrains/kotlin/releases/download/v2.3.20/kotlin-compiler-2.3.20.zip -o "$temp/sdk.zip"
    echo "222ba516cdc4052ce0be9d2ec6adf3c5c64fc53156d7dd91d1f5317809431b98  $temp/sdk.zip" | sha256sum -c -
    unzip -q "$temp/sdk.zip" -d "$temp"
    mv -T "$temp/kotlinc" "$cache/kotlinc" || test -x "$cache/kotlinc/bin/kotlinc-js"
    rm -rf "$temp"
  fi
  export PATH="$cache/kotlinc/bin:$PATH"
fi
if command -v bun >/dev/null; then exec bun "$root/build.ts" "$@"; fi
exec bash "$root/../guest-dart/scripts/run.sh" "$root/build.ts" "$@"
