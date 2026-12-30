#!/usr/bin/env bash
set -euo pipefail
dest=${WASI_SDK_PATH:-$HOME/.cache/tsx/toolchains/wasi-sdk}
[[ $(uname -sm) == "Linux x86_64" ]] || { echo "The bundled toolchain requires Linux x64." >&2; exit 1; }
archive=$(mktemp)
trap 'rm -f "$archive"' EXIT
curl -fsSL --retry 3 https://github.com/WebAssembly/wasi-sdk/releases/download/wasi-sdk-29/wasi-sdk-29.0-x86_64-linux.tar.gz -o "$archive"
echo "87d1d1a2879d139cdc624b968efad3d4a97b8078cdff95e63ac88ecafd1a0171  $archive" | sha256sum -c -
mkdir -p "$dest"
tar xf "$archive" --strip-components=1 -C "$dest"
