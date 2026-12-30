#!/usr/bin/env bash
set -euo pipefail
sdk=$(cd "$(dirname "$0")" && pwd)
name=${1:?package name}
work=.blood-build
mkdir -p "$work/app" dist
mkdir -p "$work/terrascale"
rm -f "$work/terrascale/"*.blood
ln "$sdk/terrascale/"*.blood "$work/terrascale/"
echo 'Workspace { members: ["terrascale","app"] }' > "$work/workspace.blood"
rm -f "$work/app/"*.blood
cp package.blood src/*.blood "$work/app/"
if [[ -f "$work/page.blood" ]]; then cp "$work/page.blood" "$work/app/"; fi
bun "$sdk/handlers.ts" "$name" "$work/app"
cd "$work"
blood build "$name" --target wasm32-unknown-unknown --emit cdylib -o raw.wasm
wasm2wat --generate-names raw.wasm | bun "$sdk/link.ts" | wat2wasm - -o "../dist/app.wasm"
