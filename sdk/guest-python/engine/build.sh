#!/usr/bin/env bash
set -euo pipefail
export SDK="$(cd "$(dirname "$0")/.." && pwd)"
export T="${HOME}/.cache/tsx/toolchains/python"
mkdir -p "$T"
cd "$T"
python3 -c 'import sys; assert sys.version_info[:3] == (3,14,4)'
curl -fLsS https://www.python.org/ftp/python/3.14.4/Python-3.14.4.tar.xz -o cp.txz
curl -fLsS https://github.com/WebAssembly/wasi-sdk/releases/download/wasi-sdk-33/wasi-sdk-33.0-x86_64-linux.tar.gz -o wasi.tgz
sha256sum -c <<'SUMS'
d923c51303e38e249136fc1bdf3568d56ecb03214efdef48516176d3d7faaef8  cp.txz
0ba8b5bfaeb2adf3f29bab5841d76cf5318ab8e1642ea195f88baba1abd47bce  wasi.tgz
SUMS
tar xf cp.txz
tar xf wasi.tgz
export WASI_SDK_PATH="$T/wasi-sdk-33.0-x86_64-linux"
bun "$SDK/generate.ts" --check
python3 "$SDK/engine/freeze.py" Python-3.14.4
mkdir -p Python-3.14.4/wasm
cd Python-3.14.4/wasm
export CONFIG_SITE=../Tools/wasm/wasi/config.site-wasm32-wasi
../Tools/wasm/wasi-env ../configure --host=wasm32-wasi --build="$(../config.guess)" --with-build-python="$(command -v python3)" --disable-test-modules --without-ensurepip
make -j4 -f Makefile -f "$SDK/engine/link.mk" engine.wasm
python3 "$SDK/engine/package.py"
cp ../LICENSE "$SDK/terrascale_guest/LICENSE.python"
