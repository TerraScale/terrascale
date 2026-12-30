#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")"
(cd browser && dotnet publish -c Release -p:NetWasmOptimization="${OPTIMIZATION:-Oz}")
mkdir -p public/browser server/obj
rm -f public/browser/*
cp browser/bin/Release/net10.0-netwasm/publish/browser/* public/browser/
preload='<link rel=\"preload\" href=\"/atlas/Geist-Variable.woff2\" as=\"font\" type=\"font/woff2\" crossorigin><link rel=\"preload\" href=\"/atlas/hosts.json\" as=\"fetch\" crossorigin><link rel=\"preload\" href=\"/atlas/browser/Atlas.wasm\" as=\"fetch\" type=\"application/wasm\" crossorigin>'
for module in public/start.mjs public/browser/*.mjs; do
  preload+="<link rel=\\\"modulepreload\\\" href=\\\"/atlas/${module#public/}\\\">"
done
printf 'static class Size { public const string Browser = "%s"; public const string Preload = "%s"; }\n' "$(( ($(stat -c %s public/browser/Atlas.wasm) + 500) / 1000 ))" "$preload" >server/obj/Size.cs
mkdir -p dist
dotnet publish server/Guest.csproj -c Release
cp server/bin/Release/net10.0/wasi-wasm/publish/Guest.wasm dist/regions.wasm
