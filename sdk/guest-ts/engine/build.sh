#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")"
export RUSTFLAGS="--remap-path-prefix=${CARGO_HOME:-$HOME/.cargo}/registry/src=/cargo --remap-path-prefix=$PWD=/engine --remap-path-prefix=${CARGO_TARGET_DIR:?}=/target"
export CC_wasm32_wasip1="$PWD/clang.sh"
cargo build --locked --release --target wasm32-wasip1
engine="${CARGO_TARGET_DIR:?}/wasm32-wasip1/release/terrascale_guest_engine.wasm"
gzip -n -9 -c "$engine" | base64 -w 1024 > ../scripts/engine.gz.b64
sha=$(sha256sum "$engine" | cut -d" " -f1)
sed -i "s/^const digest = .*/const digest = \"$sha\";/" ../scripts/toolchain.ts
printf "%s\n" "$sha"
