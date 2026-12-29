#!/usr/bin/env bash
set -euo pipefail
root="$(cd "$(dirname "$0")" && pwd)"
if [[ "$#" = 1 ]]; then set -- "$1" dist/app.wasm; fi
export TS_KOTLIN_WATCH=1
rm -f -- "$2.ready"
bash "$root/build.sh" "$@" --watch &
compiler=$!
trap 'kill "$compiler" 2>/dev/null || true' EXIT
ts app dev .
