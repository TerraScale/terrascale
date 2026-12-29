#!/usr/bin/env bash
set -eu
cd "$(dirname "$0")"
if [[ -n "${TS_SDK:-}" ]]; then
  work=$(mktemp -d)
  trap 'rm -f "$work/go.work" "$work/go.work.sum"; rmdir "$work"' EXIT
  export GOWORK="$work/go.work"
  go work init "$PWD" "$(realpath "$TS_SDK/guest-go")"
fi
mkdir -p dist
tinygo build -target=wasip1 -buildmode=c-shared -no-debug -opt=1 -o dist/app.wasm .
python3 - <<'PY'
from pathlib import Path
p=Path("dist/app.wasm")
b=p.read_bytes()
assert b.count(b"WASMSIZE")==1
p.write_bytes(b.replace(b"WASMSIZE",str(len(b)).rjust(8).encode()))
PY
