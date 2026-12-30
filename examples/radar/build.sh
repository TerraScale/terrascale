#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")"
cargo build --locked --release --target wasm32-wasip1
module="${CARGO_TARGET_DIR:-target}/wasm32-wasip1/release/radar.wasm"
mkdir -p dist
printf -v size '%9d' "$(( ($(wc -c < "$module") + 500) / 1000 ))"
LC_ALL=C sed "s/RADARSIZE/$size/g" "$module" > dist/app.wasm
