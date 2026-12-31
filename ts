#!/usr/bin/env bash
set -euo pipefail
root="$(cd "$(dirname "$0")" && pwd)"
out="$root/tools/TerraScale.Cli/bin/Release/net11.0"
(
  cd "$root"
  stamp="$out/.ts-build"
  inputs="$(
    {
      dotnet --version
      find tools/TerraScale.Cli sdk/guest-* sdk/dotnet/TerraScale{,.Generators} \
        src/TerraScale.{Endpoints,Endpoints.Generators,Engine,Hosting,Ui} \
        Directory.Build.{props,targets} Directory.Packages.props scripts/BuildCache.targets BannedSymbols.txt NuGet.config global.json .editorconfig \
        -type d \( -name bin -o -name obj -o -name node_modules -o -name target -o -name dist \) -prune -o \
        -type f -exec cksum {} + | LC_ALL=C sort
    } | cksum
  )"
  build_key() {
    printf '%s\n' "$inputs"
    cksum "$out"/ts.dll "$out"/TerraScale.*.dll
  }
  if [[ ! -s "$out/ts.dll" || ! -s "$out/ts.runtimeconfig.json" || ! -s "$stamp" || "$(<"$stamp")" != "$(build_key)" ]]; then
    dotnet build tools/TerraScale.Cli -c Release --nologo --verbosity quiet >&2
    build_key > "$stamp"
  fi
)
exec dotnet "$out/ts.dll" "$@"
