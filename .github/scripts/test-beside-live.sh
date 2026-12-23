#!/usr/bin/env bash
set -euo pipefail

live=${1:?digest of the live image required}
new=${2:?digest of the new image required}
unset ACTIONS_ID_TOKEN_REQUEST_URL ACTIONS_ID_TOKEN_REQUEST_TOKEN

work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT

pids=()
bash .github/scripts/fetch-server.sh "$live" "$work/live" &
pids+=("$!")
bash .github/scripts/fetch-server.sh "$new" "$work/new" &
pids+=("$!")
bun sdk/ts/scripts/build.ts --without-types &
pids+=("$!")
prepared=true
for pid in "${pids[@]}"; do
  wait "$pid" || prepared=false
done
[[ $prepared == true ]] || exit 2
echo "Prepared the upgrade steps in ${SECONDS}s"

export TS_SERVER_BIN="$work/new/TerraScale.Server" TS_PREVIOUS_SERVER_BIN="$work/live/TerraScale.Server"
(cd e2e && bun run e2e --filter beside_live) || exit 1
echo "Ran the upgrade steps beside $live in ${SECONDS}s"
