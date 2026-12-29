#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")"
sdk=${TS_SDK:-../../sdk}
(cd browser && dotnet publish -c Release -p:NetWasmOptimization="${OPTIMIZATION:-Oz}")
mkdir -p public/browser server/obj
cp browser/bin/Release/net10.0-netwasm/publish/browser/* public/browser/
printf 'static class Size { public const string Browser = "%s"; }\n' "$(( ($(stat -c %s public/browser/Atlas.wasm) + 500) / 1000 ))" >server/obj/Size.cs
mkdir -p server/obj/sdk dist
for f in "$sdk"/guest-csharp/TerraScale.Guest/*.cs; do
  test -f "$f" || continue
  sed -E 's/InteropServices.WebAssembly/InteropServices/; /WitImport/{s/WitImport\("terrascale", "([^"]+)"\)/WasmImportLinkage, DllImport("terrascale", EntryPoint = "\1")/;s/-/_/g;}' "$f" >server/obj/sdk/"$(basename "$f")"
done
cp "$sdk"/guest-spec/generated/cs/wire3.cs server/obj/sdk
export MSBuildEnableWorkloadResolver=false
dotnet publish server/Guest.csproj -r wasi-wasm -c Release -p:IlcLlvmTarget=wasm32-unknown-wasip1 -p:LinkerFlavor=lld -p:IlcLlvmExceptionHandlingModel=emulated
cp server/bin/Release/net10.0/wasi-wasm/publish/Guest.wasm dist/regions.wasm
