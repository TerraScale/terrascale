#!/usr/bin/env bash
set -euo pipefail

part=${1:?build, previous or run}
[[ ${ONLY:?ONLY is required} =~ ^[a-z][a-z0-9_-]*(,[a-z][a-z0-9_-]*){0,19}$ ]] || { echo "::error::Not a list of names: $ONLY"; exit 2; }
[[ ${RUNS:-} =~ ^([1-9][0-9]{0,5})?$ ]] || { echo "::error::Not a number of runs: $RUNS"; exit 2; }
faults=false
[[ $ONLY != *-* ]] || faults=true
targets=(-p:RunAnalyzers=false "-p:CustomAfterMicrosoftCommonTargets=$PWD/.github/scripts/CompileCache.targets")

case "$part" in
  build)
    options=(-m:1)
    if [[ $faults == true ]]; then
      (cd tools/tear && bun install --frozen-lockfile) &
      others=("$!")
      dotnet build tools/tear/engine/TerraScale.TearHost.csproj -c Release -warnaserror "${options[@]}" "${targets[@]}"
    else
      (cd sdk/ts && bun install --frozen-lockfile && bun run build) &
      others=("$!")
      (cd e2e && bun install --frozen-lockfile) &
      others+=("$!")
      projects=(src/TerraScale.Server/TerraScale.Server.csproj)
      runner=src/TerraScale.Functions.Runner/TerraScale.Functions.Runner.csproj
      apps=false
      [[ ,$ONLY != *,app* && $ONLY != *wasm_* ]] || apps=true
      [[ $apps == false ]] || projects+=(tools/TerraScale.Cli/TerraScale.Cli.csproj)
      [[ $ONLY != *functions_* ]] || projects+=("$runner")
      for project in "${projects[@]}"; do
        [[ -f ${project%/*}/obj/project.assets.json ]] || RESTORED=false
      done
      [[ ${RESTORED:-} != true ]] || options+=(--no-restore)
      [[ $apps == false || ${RESTORED:-} == true ]] || dotnet restore "$runner"
      jq -n '{solution: {path: "TerraScale.slnx", projects: $ARGS.positional}}' --args "${projects[@]}" > only.slnf
      dotnet build only.slnf -c Release -warnaserror "${options[@]}" "${targets[@]}"
    fi
    for pid in "${others[@]}"; do wait "$pid"; done
    ;;
  previous)
    git fetch --quiet --depth 1 origin main
    git worktree add --quiet --detach "$RUNNER_TEMP/main" FETCH_HEAD
    cd "$RUNNER_TEMP/main"
    env -u TS_COMPILE_CACHE dotnet build src/TerraScale.Server/TerraScale.Server.csproj -c Release -m:1 -p:RunAnalyzers=false -o "$RUNNER_TEMP/live-server"
    ;;
  run)
    if [[ $faults == true ]]; then
      cd tools/tear
      IFS=, read -r -a names <<< "$ONLY"
      failed=()
      for name in "${names[@]}"; do
        echo "▶ $name"
        if ./node_modules/.bin/tear test --host 'dotnet engine/bin/Release/net11.0/TerraScale.TearHost.dll' --fixed --test "$name" --runs "${RUNS:-200}"; then
          echo "  ✓ $name"
        else
          echo "  ✗ $name"
          failed+=("$name")
        fi
      done
      (( ${#failed[@]} == 0 ))
    else
      live="$RUNNER_TEMP/live-server/TerraScale.Server"
      [[ ! -e $live ]] || export TS_PREVIOUS_SERVER_BIN=$live
      cd e2e
      bun run e2e --filter "$ONLY"
    fi
    ;;
  *) exit 2 ;;
esac
