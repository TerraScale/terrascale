#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")"
mkdir -p .blood-build
if ! command -v wasm2wat >/dev/null || ! command -v wat2wasm >/dev/null; then
  mkdir -p .blood-build/wabt
  bun install --cwd .blood-build/wabt --no-save --ignore-scripts wabt@1.0.39
  export PATH="$PWD/.blood-build/wabt/node_modules/.bin:$PATH"
fi
bun pack.ts
"${TS_SDK:-../../sdk}/guest-blood/build.sh" dispatch
