#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")"
mkdir -p .blood-build
bun pack.ts
"${TS_SDK:-../../sdk}/guest-blood/build.sh" kitchen
bun -e 'const path="dist/app.wasm", b=Buffer.from(await Bun.file(path).arrayBuffer()), i=b.indexOf("SIZEHERE"); if(i<0)throw Error("missing size"); b.write(String(Math.round(b.length/1000)).padStart(8," "),i); await Bun.write(path,b)'
