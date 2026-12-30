#!/usr/bin/env bash
set -euo pipefail
export WASI_SDK=/opt/wasi-sdk CARGO_TARGET_DIR=/target
mkdir -p "$WASI_SDK" /work/scripts
curl -fsSL --retry 3 https://github.com/WebAssembly/wasi-sdk/releases/download/wasi-sdk-25/wasi-sdk-25.0-x86_64-linux.tar.gz -o /work/wasi.tar.gz
echo "52640dde13599bf127a95499e61d6d640256119456d1af8897ab6725bcf3d89c  /work/wasi.tar.gz" | sha256sum -c -
tar -xzf /work/wasi.tar.gz --strip-components=1 -C "$WASI_SDK"
rustup target add wasm32-wasip1
cp -r /source/engine /work/
cp /source/scripts/toolchain.ts /work/scripts/
bash /work/engine/build.sh
engine="$CARGO_TARGET_DIR/wasm32-wasip1/release/terrascale_guest_engine.wasm"
digest="$(sha256sum "$engine" | cut -d' ' -f1)"
grep -Fxq "const digest = \"$digest\";" /source/scripts/toolchain.ts
base64 -d /source/scripts/engine.gz.b64 | gzip -dc | cmp - "$engine"
test -s /source/scripts/THIRD-PARTY-NOTICES
