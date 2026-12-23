#!/usr/bin/env bash
set -euo pipefail

service=${1:?service required}
image=${2:?image required}
orch_url=${ORCH_URL:-https://orch.terrascale.tech}
orch_url=${orch_url%/}
timeout_seconds=${ROLLOUT_TIMEOUT_SECONDS:-900}
summary=${GITHUB_STEP_SUMMARY:-/dev/null}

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
}

mint_oidc_jwt
jwt_fetched_at=$SECONDS

payload=$(jq -cn --arg service "$service" --arg image "$image" '{service: $service, image: $image}')
deploy_body="$work/deploy.json"
deploy_status=000
for attempt in {1..15}; do
  code=0
  deploy_status=$(printf 'Authorization: Bearer %s\nContent-Type: application/json\n' "$jwt" |
    curl -sS --connect-timeout 5 --max-time 30 -o "$deploy_body" -w '%{http_code}' -X POST -H @- -d "$payload" "${orch_url}/api/deploy") || code=$?
  if (( code != 6 && code != 7 )); then
    break
  fi
  echo "${orch_url} did not accept a connection (curl exit ${code}), so no rollout was started; attempt ${attempt} of 15"
  sleep 4
done
if (( code != 0 )); then
  echo "::error::POST ${orch_url}/api/deploy failed with curl exit ${code}; check ts-orch status before running it again" >&2
  exit 1
fi

if [[ "$deploy_status" != '200' && "$deploy_status" != '202' ]]; then
  echo "::error::POST ${orch_url}/api/deploy failed with HTTP ${deploy_status}: $(cat "$deploy_body")" >&2
  exit 1
fi

rollout_id=$(jq -er '.id' "$deploy_body")
previous=$(jq -r '.previousImage // ""' "$deploy_body" | grep -oE 'sha256:[0-9a-f]{64}$' || true)
echo "previous=$previous" >> "${GITHUB_OUTPUT:-/dev/null}"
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

  if (( SECONDS - jwt_fetched_at >= 180 )); then
    mint_oidc_jwt
    jwt_fetched_at=$SECONDS
  fi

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
