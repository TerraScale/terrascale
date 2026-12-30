#!/usr/bin/env bash
set -euo pipefail
cache="${XDG_CACHE_HOME:-$HOME/.cache}/terrascale/bun/1.3.5"
case "$(uname -sm)" in
  "Linux x86_64") ;;
  *) echo "Use bun build.ts directly on this platform" >&2; exit 1 ;;
esac
mkdir -p "$cache"
archive="$cache/bun.tgz"
if ! test -f "$archive"; then
  temp="$(mktemp "$cache/download.XXXXXX")"
  curl -fsSL https://registry.npmjs.org/@oven/bun-linux-x64/-/bun-linux-x64-1.3.5.tgz -o "$temp"
  mv "$temp" "$archive"
fi
echo "6d0fcd3f67987638a9132ff60b180c7810cdb6871e1a7161e0e81826c4991a19  $archive" | sha256sum -c --status
if ! test -x "$cache/bun"; then
  temp="$(mktemp -d "$cache/unpack.XXXXXX")"
  tar -xzf "$archive" -C "$temp" package/bin/bun
  mv "$temp/package/bin/bun" "$cache/bun"
  rmdir "$temp/package/bin" "$temp/package" "$temp"
fi
echo "a56093cbdd2efc7290a744ccc39971dcc4be52c5732be15c7fb1465cc119c8de  $cache/bun" | sha256sum -c --status
exec "$cache/bun" "$@"
