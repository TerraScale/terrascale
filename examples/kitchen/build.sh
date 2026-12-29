#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")"
mode=${1:-app}
mkdir -p .blood-build dist
cp package.blood guest/*.blood .blood-build/
if [ "$mode" = conformance ]; then
 cp conformance/app.blood.in .blood-build/app.blood
 rm -f .blood-build/{board,page}.blood
else
 cp src/*.blood .blood-build/
 bun pack.ts
fi
cd .blood-build
blood build kitchen --target wasm32-unknown-unknown --emit cdylib -o raw.wasm
wasm2wat raw.wasm | sed '/^  (export "__blood_/d; /^  (export "blood_/d; s/(import "env" "clock_time_get"/(import "wasi_snapshot_preview1" "clock_time_get"/; s/(import "env"/(import "terrascale"/g' | wat2wasm - -o "../dist/$mode.wasm"
if [ "$mode" = app ]; then
 bun -e 'const path="../dist/app.wasm", b=Buffer.from(await Bun.file(path).arrayBuffer()), i=b.indexOf("SIZEHERE"); if(i<0)throw Error("missing size"); b.write(String(Math.round(b.length/1000)).padStart(8," "),i); await Bun.write(path,b)'
fi
