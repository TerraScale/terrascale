#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")"
(cd browser && dotnet publish -c Release -p:NetWasmOptimization="${OPTIMIZATION:-Oz}")
mkdir -p public/browser server/obj
cp browser/bin/Release/net10.0-netwasm/publish/browser/* public/browser/
printf 'static class Size { public const string Browser = "%s"; }\n' "$(( ($(stat -c %s public/browser/Atlas.wasm) + 500) / 1000 ))" >server/obj/Size.cs
mkdir -p dist
dotnet publish server/Guest.csproj -c Release
cp server/bin/Release/net10.0/wasi-wasm/publish/Guest.wasm dist/regions.wasm
