#!/usr/bin/env bash
set -euo pipefail

arch=${RUNNER_ARCH:?RUNNER_ARCH is required}
project=src/TerraScale.Server/TerraScale.Server.csproj
tool="$RUNNER_TEMP/native-cache-tool"
settings=(-r "linux-${arch,,}" -p:Configuration=Release -p:SelfContained=false -p:PublishSingleFile=false -p:RunAnalyzers=false -p:EnforceCodeStyleInBuild=false -p:IncludeSourceRevisionInInformationalVersion=false)
dotnet build .github/scripts/ReadyToRunCache.cs -c Release -o "$tool" &
tool_pid=$!
dotnet restore "$project" "${settings[@]}"
wait "$tool_pid"
dotnet publish "$project" "${settings[@]}" --no-restore -p:CustomAfterMicrosoftCommonTargets="$PWD/.github/scripts/CompileCache.targets" -p:NativeCacheTool="$tool/ReadyToRunCache.dll" -o "$RUNNER_TEMP/publish"
