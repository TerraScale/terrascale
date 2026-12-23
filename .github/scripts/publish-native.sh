#!/usr/bin/env bash
set -euo pipefail

arch=${RUNNER_ARCH:?RUNNER_ARCH is required}
project=src/TerraScale.Server/TerraScale.Server.csproj
runner=src/TerraScale.Functions.Runner/TerraScale.Functions.Runner.csproj
source=.github/scripts/ReadyToRunCache.cs
tool="$RUNNER_TEMP/native-cache-tool/$(sha256sum "$source" | cut -d ' ' -f 1)"
settings=(-r "linux-${arch,,}" -p:Configuration=Release -p:SelfContained=false -p:PublishSingleFile=false -p:RunAnalyzers=false -p:EnforceCodeStyleInBuild=false -p:IncludeSourceRevisionInInformationalVersion=false)
if [[ ! -f "$tool/ReadyToRunCache.dll" ]]; then
  rm -rf "$RUNNER_TEMP/native-cache-tool"
  dotnet build "$source" -c Release -o "$tool"
fi
dotnet publish "$project" "${settings[@]}" "$@" -p:CustomAfterMicrosoftCommonTargets="$PWD/.github/scripts/CompileCache.targets" -p:NativeCacheTool="$tool/ReadyToRunCache.dll" -o "$RUNNER_TEMP/publish"
dotnet publish "$runner" "${settings[@]}" "$@" -p:CustomAfterMicrosoftCommonTargets="$PWD/.github/scripts/CompileCache.targets" -p:NativeCacheTool="$tool/ReadyToRunCache.dll" -o "$RUNNER_TEMP/publish/fn"
