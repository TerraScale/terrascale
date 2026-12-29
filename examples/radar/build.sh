#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")"
sdk=$(realpath "${TS_SDK:-../../sdk}")
export DATASTAR="$sdk/../src/TerraScale.Ui/wwwroot/vendor/datastar/datastar.js"
export CARGO_TARGET_DIR="${CARGO_TARGET_DIR:-$PWD/target}"
manifest=Cargo.toml
if [[ -n "${TS_SDK:-}" ]]; then
    work=$(mktemp -d)
    trap 'rm -f "$work/app/radar/"{src,Cargo.toml,Cargo.lock} "$work/sdk"; rmdir "$work/app/radar" "$work/app" "$work"' EXIT
    mkdir -p "$work/app/radar"
    ln -s "$sdk" "$work/sdk"
    ln -s "$PWD/src" "$work/app/radar/src"
    cp Cargo.toml Cargo.lock "$work/app/radar/"
    manifest="$work/app/radar/Cargo.toml"
fi
cargo build --manifest-path "$manifest" --locked --target wasm32-wasip1 --release
mkdir -p dist
python3 - "$CARGO_TARGET_DIR/wasm32-wasip1/release/radar.wasm" <<'PY'
import sys
from pathlib import Path
wasm = Path(sys.argv[1]).read_bytes()
assert wasm.count(b"RADARSIZE") == 1
Path("dist/app.wasm").write_bytes(wasm.replace(b"RADARSIZE", f"{round(len(wasm)/1000):9}".encode()))
PY
