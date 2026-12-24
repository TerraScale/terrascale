#!/usr/bin/env bash
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
out="$root/.cache/local-server"
case "$(uname -m)" in
  x86_64) rid=linux-x64 ;;
  aarch64|arm64) rid=linux-arm64 ;;
  *) echo "local-server: unsupported machine '$(uname -m)'" >&2; exit 1 ;;
esac

stamp="$out/.published"
if [[ ! -f "$stamp" || -n "$(find "$root/src" "$root/sdk/dotnet" "$root/Directory.Packages.props" \( -name bin -o -name obj \) -prune -o -type f -newer "$stamp" -print -quit)" ]]; then
  echo "local-server: publishing the server to $out (only after a change)" >&2
  started="$(mktemp)"
  dotnet publish "$root/src/TerraScale.Server/TerraScale.Server.csproj" -c Release -r "$rid" --self-contained false \
    -p:PublishSingleFile=false -p:RunAnalyzers=false -p:EnforceCodeStyleInBuild=false -o "$out" --nologo -v q >&2
  mv "$started" "$stamp"
fi

if [[ -z "${DOTNET_ROOT:-}" ]]; then
  DOTNET_ROOT="$(dotnet --list-runtimes | sed -n 's|^Microsoft.NETCore.App [^ ]* \[\(.*\)/shared/Microsoft.NETCore.App\]$|\1|p' | tail -n 1)"
  export DOTNET_ROOT
fi
export DOTNET_gcServer=0 DOTNET_TieredPGO=0
exec "$out/TerraScale.Server" local "$@"
