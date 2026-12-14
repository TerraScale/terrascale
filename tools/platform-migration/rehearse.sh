#!/usr/bin/env bash
set -euo pipefail

root="${1:?usage: rehearse.sh <empty scratch directory>}"
if [[ -e "$root" && -n "$(ls -A "$root")" ]]; then
  echo "refusing: $root is not empty" >&2
  exit 64
fi
mkdir -p "$root"
root="$(cd "$root" && pwd)"
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

dotnet build "$here/TerraScale.PlatformMigration.csproj" -c Release --artifacts-path "$root/artifacts" -nologo -v quiet >/dev/null
tool="$root/artifacts/bin/TerraScale.PlatformMigration/release/ts-platform-migration"

step() {
  local expected="$1"
  shift
  local status=0
  "$tool" "$@" >"$root/last.json" 2>"$root/last.err" || status=$?
  if [[ "$status" != "$expected" ]]; then
    echo "FAIL: $* exited $status, expected $expected" >&2
    cat "$root/last.err" >&2
    tail -n 40 "$root/last.json" >&2
    exit 1
  fi
  echo "ok   [$status] ${flow_name:-} $1"
}

flow() {
  local name="$1"
  flow_name="$name"
  data="$root/$name/data"
  run="$root/$name/run"
  common=(--data "$data" --run "$run" --node node-a --quiet-seconds 1)
  step 0 seed --data "$data" --node node-a --users 12
  step 0 plan "${common[@]}"
  step 0 snapshot "${common[@]}"
  step 0 backfill "${common[@]}"
}

flow positive
step 0 mutate --data "$data" --node node-a
step 0 catchup "${common[@]}"
step 2 cutover "${common[@]}"
step 0 fence "${common[@]}"
step 0 verify "${common[@]}"
step 0 cutover "${common[@]}"
step 0 layout "${common[@]}"
grep -q '"split (migration)' "$root/last.json"
step 0 mutate-split --data "$data" --node node-a
step 0 rollback "${common[@]}"
grep -q '"splitDashboard":{' "$run/journal.json"
grep -q 'accounts are erased with no owned rows left' "$root/last.json"
grep -q 'removed databases/00000000000000000000000003' "$root/last.json"
grep -q '_dashboard is kept untouched with directory_defaults 1, directory_views 1' "$root/last.json"
step 0 layout "${common[@]}"
grep -q '"legacy: ' "$root/last.json"
step 0 release "${common[@]}"
step 0 status "${common[@]}"

flow drift
step 0 fence "${common[@]}"
step 0 verify "${common[@]}"
step 0 mutate --data "$data" --node node-a
step 2 cutover "${common[@]}"
step 0 catchup "${common[@]}"
step 0 verify "${common[@]}"
step 0 cutover "${common[@]}"
step 0 orphan-split --data "$data" --node node-a
step 2 rollback "${common[@]}"
grep -q 'still names erased accounts in request_alerts/' "$root/last.err"
step 0 layout "${common[@]}"
grep -q '"split (migration)' "$root/last.json"

flow tamper
step 0 fence "${common[@]}"
step 0 tamper --data "$data" --run "$run" --node node-a
step 2 verify "${common[@]}"
step 2 cutover "${common[@]}"
step 0 release "${common[@]}"
step 2 rollback "${common[@]}"

echo "rehearsal passed in $root"
