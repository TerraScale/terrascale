#!/usr/bin/env bash
set -euo pipefail
dest=${ZIG_HOME:-$HOME/.cache/tsx/toolchains/zig}
[[ $(uname -sm) == "Linux x86_64" ]] || { echo "The bundled toolchain requires Linux x64." >&2; exit 1; }
archive=$(mktemp)
trap 'rm -f "$archive"' EXIT
curl -fsSL --retry 3 https://ziglang.org/download/0.15.2/zig-x86_64-linux-0.15.2.tar.xz -o "$archive"
echo "02aa270f183da276e5b5920b1dac44a63f1a49e55050ebde3aecc9eb82f93239  $archive" | sha256sum -c -
mkdir -p "$dest"
tar xf "$archive" --strip-components=1 -C "$dest"
