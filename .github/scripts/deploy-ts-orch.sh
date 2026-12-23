#!/usr/bin/env bash
set -euo pipefail

service=${1:?service required}
image=${2:?image required}
orch_url=${ORCH_URL:-https://orch.terrascale.tech}
orch_url=${orch_url%/}
timeout_seconds=${ROLLOUT_TIMEOUT_SECONDS:-900}
settle_seconds=${SETTLE_TIMEOUT_SECONDS:-600}
summary=${GITHUB_STEP_SUMMARY:-/dev/null}
output=${GITHUB_OUTPUT:-/dev/null}
scripts=$(dirname "${BASH_SOURCE[0]}")

if [[ "$service" != "terrascale" ]]; then
  echo "Unknown service: $service" >&2
  exit 2
fi

if ! [[ $image =~ ^[a-z0-9-]+\.ocir\.io/[a-z0-9]+/terrascale/terrascale@sha256:[0-9a-f]{64}$ ]]; then
  echo "Expected a digest-pinned OCIR image for $service, got: $image" >&2
  exit 2
fi

: "${ACTIONS_ID_TOKEN_REQUEST_URL:?GitHub Actions OIDC request URL is required (id-token: write)}"
: "${ACTIONS_ID_TOKEN_REQUEST_TOKEN:?GitHub Actions OIDC request token is required (id-token: write)}"

work=$(mktemp -d)
chmod 700 "$work"
trap 'rm -rf "$work"' EXIT

jwt=""
jwt_fetched_at=0
mint_oidc_jwt() {
  local sep='?'
  if [[ "$ACTIONS_ID_TOKEN_REQUEST_URL" == *\?* ]]; then
    sep='&'
  fi
  local oidc_status
  oidc_status=$(printf 'Authorization: bearer %s\n' "$ACTIONS_ID_TOKEN_REQUEST_TOKEN" |
    curl -sS --max-time 15 -o "$work/oidc.json" -w '%{http_code}' -H @- "${ACTIONS_ID_TOKEN_REQUEST_URL}${sep}audience=ts-orch")
  if [[ ! "$oidc_status" =~ ^2[0-9]{2}$ ]]; then
    echo "::error::GitHub OIDC token request failed (HTTP ${oidc_status}): $(jq -c 'del(.value)' "$work/oidc.json" 2>/dev/null || cat "$work/oidc.json")" >&2
    exit 1
  fi
  local minted
  minted=$(jq -er '.value' "$work/oidc.json")
  echo "::add-mask::$minted"
  jwt="$minted"
  jwt_fetched_at=$SECONDS
}

refresh_oidc_jwt() {
  if (( SECONDS - jwt_fetched_at >= 180 )); then
    mint_oidc_jwt
  fi
}

stop() {
  echo "::error title=$1::$2" >&2
  printf '\n### %s\n\n%s\n' "$1" "$2" >> "$summary"
  exit 1
}

orch_get() {
  printf 'Authorization: Bearer %s\n' "$jwt" |
    curl -sS --fail-with-body --retry 20 --retry-delay 5 --retry-max-time 120 --retry-all-errors --connect-timeout 5 --max-time 20 -o "$work/$1.json" -H @- "${orch_url}/api/$1"
}

wait_for_other_rollouts() {
  local deadline=$((SECONDS + settle_seconds)) active told=
  while true; do
    refresh_oidc_jwt
    orch_get rollouts || stop "Live version unknown" "${orch_url} did not answer, so nothing was deployed. Run the failed jobs again."
    active=$(jq -er --arg service "$service" '[.rollouts[] | select(.serviceName == $service and .finishedAt == null)] | max_by(.startedAt) | .id // "none"' "$work/rollouts.json") ||
      stop "Live version unknown" "${orch_url} did not list its rollouts, so nothing was deployed. Run the failed jobs again."
    [[ $active != none ]] || return 0
    if (( SECONDS >= deadline )); then
      stop "Another rollout does not end" "Rollout ${active} of ${service} was still running after ${settle_seconds}s, so nothing was deployed. Look at it with ts-orch status, then run the failed jobs again."
    fi
    [[ $active == "$told" ]] || echo "Rollout ${active} of ${service} is still running; waiting until it ends"
    told=$active
    sleep 2
  done
}

read_live_digest() {
  orch_get services || stop "Live version unknown" "${orch_url} did not answer, so nothing was deployed. Run the failed jobs again."
  live=$(jq -r --arg service "$service" '.services[] | select(.name == $service) | .image' "$work/services.json" | grep -oE 'sha256:[0-9a-f]{64}$') ||
    stop "Live version unknown" "${orch_url} does not say which image of ${service} is live, so nothing was deployed."
}

stop_beside_live() {
  stop "Not safe beside the live version" "The upgrade steps failed beside ${live}, which is live now, so nothing was deployed. If this commit is at fault, push a fix. If the live version is the broken one, put the version before it back with: ts-orch rollback ${service}. Then run the failed jobs of this run again; they test this commit beside the version that is live then."
}

repeat_beside_live() {
  local code=0
  echo "::notice title=Upgrade steps again::${live} is live now, and this run has not tested its server beside it yet. The upgrade steps run beside it before the deployment."
  bash "$scripts/test-beside-live.sh" "$live" "$own" || code=$?
  case "$code" in
    0) tested+="$live " ;;
    1) stop_beside_live ;;
    *) stop "Upgrade steps did not run" "The servers for the upgrade steps beside ${live} could not be prepared, so nothing was deployed. Run the failed jobs again. When the log says manifest unknown, the image of the live version is gone from the registry and running again does not help: put the version before it back with ts-orch rollback ${service}, then run them again." ;;
  esac
}

leave_to_newer_commit() {
  (( SECONDS - newest_checked_at >= 15 )) || return 0
  GITHUB_OUTPUT="$work/newest" bash "$scripts/newest-on-main.sh" deploy || exit 1
  cat "$work/newest" >> "$output"
  if grep -qx 'newest=false' "$work/newest"; then
    exit 0
  fi
  newest_checked_at=$SECONDS
}

own=${image##*@}
live=
newest_checked_at=$SECONDS
tested=" "
failed=
beside=${UPGRADE_BESIDE:-}
beside=${beside##*-}
case "${UPGRADE_RESULT:?UPGRADE_RESULT is required}" in
  success) tested+="$beside " ;;
  failure) failed=$beside ;;
  *) echo "Unexpected result of the upgrade steps: $UPGRADE_RESULT" >&2; exit 2 ;;
esac

mint_oidc_jwt

payload=$(jq -cn --arg service "$service" --arg image "$image" '{service: $service, image: $image}')
deploy_body="$work/deploy.json"
deploy_status=000

unreachable=0
refused=0
while true; do
  wait_for_other_rollouts
  leave_to_newer_commit
  read_live_digest
  if [[ $live != "$own" && $tested != *" $live "* ]]; then
    [[ $live != "$failed" ]] || stop_beside_live
    repeat_beside_live
    continue
  fi
  code=0
  deploy_status=$(printf 'Authorization: Bearer %s\nContent-Type: application/json\n' "$jwt" |
    curl -sS --connect-timeout 5 --max-time 30 -o "$deploy_body" -w '%{http_code}' -X POST -H @- -d "$payload" "${orch_url}/api/deploy") || code=$?
  if (( (code == 6 || code == 7) && ++unreachable < 15 )); then
    echo "${orch_url} did not accept a connection (curl exit ${code}), so no rollout was started; attempt ${unreachable} of 15"
    sleep 4
  elif (( code != 0 )); then
    echo "::error::POST ${orch_url}/api/deploy failed with curl exit ${code}; check ts-orch status before running it again" >&2
    exit 1
  elif [[ $deploy_status == 409 ]] && (( ++refused < 4 )); then
    echo "The orchestrator refused the deployment: $(cat "$deploy_body")"
    sleep 2
  else
    break
  fi
done

if [[ "$deploy_status" != '200' && "$deploy_status" != '202' ]]; then
  echo "::error::POST ${orch_url}/api/deploy failed with HTTP ${deploy_status}: $(cat "$deploy_body")" >&2
  exit 1
fi

rollout_id=$(jq -er '.id' "$deploy_body")
previous=$(jq -r '.previousImage // ""' "$deploy_body" | grep -oE 'sha256:[0-9a-f]{64}$' || true)
echo "previous=$previous" >> "$output"
if [[ $previous != "$own" && ( -z $previous || $tested != *" $previous "* ) ]]; then
  stop "Rollout beside an untested version" "Rollout ${rollout_id} is running and replaces ${previous:-an unknown version}, but this run tested its server beside${tested}only. Look at ts-orch status now. This puts the version before it back: ts-orch rollback ${service}."
fi
last_phase=$(jq -r '.phase // "unknown"' "$deploy_body")
echo "Started rollout ${rollout_id} for ${service} (${image}): phase=${last_phase}"

deadline=$((SECONDS + timeout_seconds))
detail_body="$work/rollout-detail.json"
current_json=$(cat "$deploy_body")

while true; do
  case "$last_phase" in
    succeeded)
      {
        printf '\n### %s rollout\n\n' "$service"
        printf -- '- Rollout ID: `%s`\n' "$rollout_id"
        printf -- '- Image: `%s`\n' "$image"
        printf -- '- Phase: `%s`\n' "$last_phase"
      } >> "$summary"
      echo "Rollout ${rollout_id} for ${service} succeeded."
      exit 0
      ;;
    failed|rolled_back)
      reason=$(jq -r '.error // .reason // "no error detail"' <<< "$current_json")
      {
        printf '\n### %s rollout\n\n' "$service"
        printf -- '- Rollout ID: `%s`\n' "$rollout_id"
        printf -- '- Image: `%s`\n' "$image"
        printf -- '- Phase: `%s`\n' "$last_phase"
        printf -- '- Reason: `%s`\n' "$reason"
      } >> "$summary"
      echo "::error::Rollout ${rollout_id} for ${service} ended with phase=${last_phase}: ${reason}" >&2
      echo "$current_json" >&2
      if [[ -s "$detail_body" ]]; then
        jq -r '.events[]? | select(.detail.error? != null or .detail.reason? != null) | "::error::\(.kind) \(.region // "") \(.detail.placementId // ""): \(.detail.error // .detail.reason)\(if .detail.metric? != null then " (\(.detail.metric) \(.detail.value), limit \(.detail.threshold))" else "" end)"' "$detail_body" >&2 || true
      fi
      exit 1
      ;;
  esac

  if (( SECONDS >= deadline )); then
    echo "::error::Timed out after ${timeout_seconds}s waiting for rollout ${rollout_id} (${service}), last phase=${last_phase}" >&2
    echo "$current_json" >&2
    exit 1
  fi

  sleep 1

  refresh_oidc_jwt
  poll_status=$(printf 'Authorization: Bearer %s\n' "$jwt" |
    curl -sS --max-time 30 -o "$detail_body" -w '%{http_code}' -H @- "${orch_url}/api/rollouts/${rollout_id}" || true)

  if [[ "$poll_status" != '200' ]]; then
    echo "GET ${orch_url}/api/rollouts/${rollout_id} returned HTTP ${poll_status:-000}; retrying..." >&2
    continue
  fi

  found=$(jq -c '.rollout // empty' "$detail_body" 2>/dev/null || true)
  if [[ -z "$found" ]]; then
    echo "GET ${orch_url}/api/rollouts/${rollout_id} returned no rollout payload; retrying..." >&2
    continue
  fi

  current_json=$found
  phase=$(jq -r '.phase // "unknown"' <<< "$current_json")
  if [[ "$phase" != "$last_phase" ]]; then
    echo "Rollout ${rollout_id} (${service}): phase=${phase}"
    last_phase=$phase
  fi
done
