#!/usr/bin/env bash
set -euo pipefail

image=${1:?usage: prove-functions.sh <image reference>}
name=terrascale-functions-$(openssl rand -hex 4)
work=$(mktemp -d)
answer='{"message":"Hello, arm"}'
minimum=8

cleanup() {
  podman rm -f -t 5 "$name" > /dev/null 2>&1 || true
  podman unshare rm -rf "$work" 2> /dev/null || rm -rf "$work"
}
trap cleanup EXIT

fail() {
  echo "::error title=Functions do not run in this image::$*"
  podman logs --tail 60 "$name" 2>&1 || true
  exit 1
}

abi=$(python3 -c 'import ctypes; print(ctypes.CDLL(None).syscall(444, None, 0, 1))')
echo "$(uname -m), kernel $(uname -r), Landlock ABI $abi"
if ((abi < minimum)); then
  echo "::error title=Kernel too old for functions::The kernel $(uname -r) of this machine offers Landlock ABI $abi and functions need $minimum."
  exit 1
fi

mkdir -p "$work/data/mail"
owner="functions-$(openssl rand -hex 6)@example.com"
TS_MASTER_KEY=$(openssl rand -hex 32)
TS_PEER_SECRET=$(openssl rand -hex 32)
export TS_MASTER_KEY TS_PEER_SECRET
podman run -d --pull=never --name "$name" \
  --cap-drop ALL --security-opt no-new-privileges --init \
  --memory 2048m --memory-reservation 1024m --pids-limit 4096 \
  --userns keep-id:uid=1654,gid=1654 --user 1654:1654 \
  -p 127.0.0.1::8080 -v "$work/data:/data" \
  -e DOTNET_EnableDiagnostics=0 -e TS_MASTER_KEY -e TS_PEER_SECRET -e TS_PUBLIC_URL=https://functions.example.com \
  -e TS_SMTP_CAPTURE_DIR=/data/mail -e "TS_PLATFORM_OWNER_EMAIL=$owner" -e TS_FUNCTIONS=1 \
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
checked() {
  podman logs "$name" > "$work/log" 2>&1
  ! grep -q 'Functions self-test failed' "$work/log" || fail "the start check failed: $(grep -oE '"Message":"Functions self-test[^"]*"' "$work/log" | sort -u | head -n 5 | tr '\n' ' ')"
  grep -q 'Functions self-test passed' "$work/log"
}
mailed() { link=$(grep -rhoE '/login/magic\?token=[A-Za-z0-9_-]{43}' "$work/data/mail" 2> /dev/null | head -n 1) && [[ -n $link ]]; }
prepared() {
  request GET "$functions/hello/versions/$version" 200 "$token"
  local state
  state=$(field .state)
  [[ $state != rejected ]] || fail "the version was rejected: $(jq -c .diagnostics "$work/body")"
  [[ $state == ready ]]
}
called() {
  local status
  status=$(curl -sS --max-time 40 -o "$work/body" -w '%{http_code}' -X POST -H "Authorization: Bearer $key" -H 'Content-Type: application/json' --data '{"name":"arm"}' "$base$functions/hello/handlers/hello/call") || fail "the call did not complete"
  [[ $status != 503 ]] || return 1
  [[ $status == 200 ]] || fail "the call answered $status: $(head -c 600 "$work/body")"
}

within "ready server" 60 ready
json POST /auth/login/magic 202 "" "$(jq -cn --arg email "$owner" '{email: $email}')"
within "sign-in mail" 15 mailed
json POST /auth/login/magic/verify 200 "" "$(jq -cn --arg token "${link#*token=}" '{token: $token}')"
token=$(field .token)
json POST /projects 201 "$token" '{"name":"functions"}'
functions=/projects/$(field .id)/functions
json POST "$functions" 201 "$token" '{"name":"hello","language":"javascript"}'
printf '%s' '{"language":"javascript","sdkVersion":"proof","handlers":[{"name":"hello","trigger":"call"},{"name":"nightly","trigger":"schedule","cron":"0 3 * * *","timezone":"America/Sao_Paulo"}]}' > "$work/manifest.json"
cat > "$work/index.js" <<'JS'
export async function hello(ctx, args) {
  ctx.log.info("hello called", { name: args.name ?? null });
  return { message: `Hello, ${args.name ?? "world"}` };
}
export const nightly = Object.freeze({ [Symbol.for("terrascale.functions")]: "0.1.0", trigger: "schedule", options: Object.freeze({ cron: "0 3 * * *", timezone: "America/Sao_Paulo" }), handler: () => null });
JS
request POST "$functions/hello/versions" 201 "$token" \
  -F "manifest=<$work/manifest.json;type=application/json" \
  -F "build/index.js=<$work/index.js;type=text/javascript;headers=\"X-TerraScale-Role: module\""
version=$(field .id)
within "checked version" 60 prepared
within "passed start check of functions" 60 checked
echo "the start check of functions passed after ${SECONDS} s"
json POST "$functions/hello/environments/production/activate" 200 "$token" "$(jq -cn --arg version "$version" '{version: $version}')"
json POST "${functions%/functions}/keys" 201 "$token" '{"name":"caller","scopes":["functions:invoke"]}'
key=$(field .secret)
within "free place for the call" 30 called
[[ $(jq -c . "$work/body") == "$answer" ]] || fail "the function answered $(head -c 300 "$work/body") instead of $answer"
podman stop -t 20 "$name" > /dev/null
code=$(podman inspect -f '{{.State.ExitCode}}' "$name")
[[ $code == 0 ]] || fail "the server exited with $code after SIGTERM"
echo "PROVEN a function runs on $(uname -m) in $image: $answer after ${SECONDS} s" | tee -a "${GITHUB_STEP_SUMMARY:-/dev/null}"
