#!/usr/bin/env bash
set -euo pipefail

image=${1:?usage: prove-apps.sh <image reference>}
name=terrascale-apps-$(openssl rand -hex 4)
work=$(mktemp -d)
answer='Hello, arm'
module='AGFzbQEAAAABCgJgAn9/AGAAAX8CGwEKdGVycmFzY2FsZQxvdXRwdXRfd3JpdGUAAAMCAQEFAwEAAQcTAgZtZW1vcnkCAAZoYW5kbGUAAQoOAQwAQYAIQcoAEABBAAsLUQEAQYAIC0oBAAAAOAAAAHsic3RhdHVzIjoyMDAsImhlYWRlcnMiOltbImNvbnRlbnQtdHlwZSIsInRleHQvcGxhaW4iXV19SGVsbG8sIGFybQ=='

cleanup() {
  podman rm -f -t 5 "$name" > /dev/null 2>&1 || true
  podman unshare rm -rf "$work" 2> /dev/null || rm -rf "$work"
}
trap cleanup EXIT

fail() {
  echo "::error title=Apps do not run in this image::$*"
  podman logs --tail 60 "$name" 2>&1 || true
  exit 1
}

mkdir -p "$work/data/mail"
owner="apps-$(openssl rand -hex 6)@example.com"
TS_MASTER_KEY=$(openssl rand -hex 32)
TS_PEER_SECRET=$(openssl rand -hex 32)
export TS_MASTER_KEY TS_PEER_SECRET
podman run -d --pull=never --name "$name" \
  --cap-drop ALL --security-opt no-new-privileges --init \
  --memory 2048m --memory-reservation 1024m --pids-limit 4096 \
  --userns keep-id:uid=1654,gid=1654 --user 1654:1654 \
  -p 127.0.0.1::8080 -v "$work/data:/data" \
  -e DOTNET_EnableDiagnostics=0 -e TS_MASTER_KEY -e TS_PEER_SECRET -e TS_PUBLIC_URL=https://platform.example.com \
  -e TS_SMTP_CAPTURE_DIR=/data/mail -e "TS_PLATFORM_OWNER_EMAIL=$owner" -e TS_APPS_DOMAIN=apps.example.net \
  "$image" > /dev/null
port=$(podman port "$name" 8080/tcp)
base=http://127.0.0.1:${port##*:}

within() {
  local what=$1 seconds=$2 until=$((SECONDS + $2))
  shift 2
  until "$@"; do
    [[ $(podman inspect -f '{{.State.Running}}' "$name") == true ]] || fail "the server stopped while waiting for $what"
    ((SECONDS < until)) || fail "no $what within $seconds s"
    sleep 0.2
  done
}

request() {
  local method=$1 path=$2 expected=$3 token=$4 status
  shift 4
  printf 'header = "Authorization: Bearer %s"\n' "$token" > "$work/auth.cfg"
  status=$(curl -sS --max-time 40 -o "$work/body" -w '%{http_code}' -X "$method" -K "$work/auth.cfg" "$@" "$base$path") || fail "$method $path did not complete"
  [[ $status == "$expected" ]] || fail "$method $path answered $status instead of $expected: $(head -c 600 "$work/body")"
}

json() { request "$1" "$2" "$3" "$4" -H 'Content-Type: application/json' --data-binary "$5"; }
field() { jq -er "$1" "$work/body"; }
ready() { curl -fsS --max-time 2 -o /dev/null "$base/ready" 2> /dev/null; }
mailed() { link=$(grep -rhoE '/login/magic\?token=[A-Za-z0-9_-]{43}' "$work/data/mail" 2> /dev/null | head -n 1) && [[ -n $link ]]; }
called() {
  local status
  status=$(curl -sS --max-time 40 -o "$work/body" -w '%{http_code}' -H "Host: $host" "$base/") || fail "the call did not complete"
  [[ $status == 200 ]]
}

within "ready server" 60 ready
json POST /auth/login/magic 202 "" "$(jq -cn --arg email "$owner" '{email: $email}')"
within "sign-in mail" 15 mailed
json POST /auth/login/magic/verify 200 "" "$(jq -cn --arg token "${link#*token=}" '{token: $token}')"
token=$(field .token)
json POST /projects 201 "$token" '{"name":"apps"}'
app=/projects/$(field .id)/apps/hello
printf '%s' "$module" | base64 -d > "$work/hello.wasm"
digest=$(sha256sum "$work/hello.wasm" | cut -d ' ' -f 1)
request PUT "$app/blobs/$digest" 200 "$token" -H 'Content-Type: application/octet-stream' --data-binary "@$work/hello.wasm"
started=$SECONDS
json POST "$app/releases" 200 "$token" "$(jq -cn --arg module "$digest" '{manifest: {abi: 2, name: "hello", component: "hello.wasm"}, module: $module, assets: []}')"
host=$(field .url)
host=${host#*://}
host=${host%%/*}
echo "the release was compiled and activated after $((SECONDS - started)) s"
within "answer of the app at $host" 30 called
[[ $(< "$work/body") == "$answer" ]] || fail "the app answered $(head -c 300 "$work/body") instead of $answer"
podman stop -t 30 "$name" > /dev/null
code=$(podman inspect -f '{{.State.ExitCode}}' "$name")
[[ $code == 0 ]] || fail "the server exited with $code after SIGTERM"
echo "PROVEN a WebAssembly app runs on $(uname -m) in $image: $answer after ${SECONDS} s" | tee -a "${GITHUB_STEP_SUMMARY:-/dev/null}"
