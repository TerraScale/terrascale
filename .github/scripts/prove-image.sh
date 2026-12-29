#!/usr/bin/env bash
set -euo pipefail

image=${1:?usage: prove-image.sh <image reference>}
prefix=${PROOF_PREFIX:-terrascale-proof}-$(openssl rand -hex 4)
publish=127.0.0.1:${PROOF_PORT:-}:8080
volume="$prefix-data"
work=$(mktemp -d)
containers=()
current=""
value=""
volume_created=0

cleanup() {
  local id
  for id in "${containers[@]}"; do
    podman rm -f "$id" >/dev/null 2>&1 || true
  done
  if ((volume_created)); then
    podman volume rm -f "$volume" >/dev/null 2>&1 || true
  fi
  rm -rf "$work"
}
trap cleanup EXIT

fail() {
  echo "prove-image: $*" >&2
  if [[ -n "$current" ]]; then
    podman logs --tail 40 "$current" >&2 2>&1 || true
  fi
  exit 1
}

request() {
  local method=$1 path=$2 expected=$3 token=${4:-} body=${5:-}
  local args=(-sS --max-time 15 -o "$work/body" -w '%{http_code}' -X "$method" -H 'Content-Type: application/json')
  if [[ -n "$token" ]]; then
    printf 'header = "Authorization: Bearer %s"\n' "$token" > "$work/auth.cfg"
    args+=(-K "$work/auth.cfg")
  fi
  if [[ -n "$body" ]]; then
    args+=(--data-binary "$body")
  fi
  local status
  status=$(curl "${args[@]}" "$base$path") || fail "$method $path did not complete"
  echo "$method $path -> $status"
  if [[ "$status" != "$expected" ]]; then
    fail "$method $path returned $status, expected $expected: $(head -c 400 "$work/body")"
  fi
}

field() {
  value=$(jq -er "$1" "$work/body") || fail "response has no $1: $(head -c 400 "$work/body")"
}

start() {
  local name="$prefix-$1"
  current=$(podman run -d --pull=never --name "$name" -p "$publish" -v "$volume:/data" -e TS_MASTER_KEY -e TS_LOCAL_DEV=true "${@:2}" "$image")
  containers+=("$current")
  local mapping
  mapping=$(podman port "$current" 8080/tcp)
  mapping=${mapping%%$'\n'*}
  base="http://127.0.0.1:${mapping##*:}"
  for _ in $(seq 1 300); do
    if [[ "$(podman inspect -f '{{.State.Running}}' "$current")" != true ]]; then
      fail "$name exited before /ready"
    fi
    if curl -fsS --max-time 2 -o "$work/ready" "$base/ready" 2>/dev/null && jq -e '.status == "ready"' "$work/ready" >/dev/null 2>&1; then
      echo "$name ready at $base"
      return
    fi
    sleep 0.2
  done
  fail "$name never reported ready"
}

stop() {
  podman stop -t 30 "$current" >/dev/null
  local code
  code=$(podman inspect -f '{{.State.ExitCode}}' "$current")
  echo "SIGTERM -> exit $code"
  [[ "$code" == 0 ]] || fail "container exited with $code after SIGTERM"
}

TS_MASTER_KEY=$(openssl rand -hex 32)
export TS_MASTER_KEY
case "$image" in
  127.0.0.1:*|localhost:*|\[::1\]:*) podman pull --tls-verify=false "$image" >/dev/null ;;
  *) podman image exists "$image" || podman pull "$image" >/dev/null ;;
esac
podman volume create "$volume" >/dev/null
volume_created=1

marker=$(openssl rand -hex 16)
email="proof-$(openssl rand -hex 6)@example.com"

server_build=$(podman run --rm --pull=never --entrypoint /app/TerraScale.Server "$image" build-id) || fail "the server could not report its build id"
runner_build=$(podman run --rm --pull=never --network none --cap-drop all --security-opt no-new-privileges --entrypoint /app/fn/ts-fn-runner "$image" version) || fail "fn/ts-fn-runner did not start in the image"
[[ "$server_build" =~ ^[0-9a-f]{32}$ ]] || fail "the image has no build id, the server reports '$server_build'"
[[ "$runner_build" == "$server_build" ]] || fail "the server is build $server_build and fn/ts-fn-runner is build $runner_build"
echo "server and fn/ts-fn-runner are build $server_build"
podman create --pull=never --name "$prefix-files" "$image" >/dev/null
containers+=("$prefix-files")
podman cp "$prefix-files:/app/TerraScale.Server.runtimeconfig.json" "$work/runtimeconfig.json"
bundled=$(jq -er '.runtimeOptions.includedFrameworks[] | select(.name == "Microsoft.NETCore.App") | .version' "$work/runtimeconfig.json") || fail "the server does not carry its own framework"
shared=$(podman image inspect -f '{{range .Config.Env}}{{println .}}{{end}}' "$image" | sed -n 's/^DOTNET_VERSION=//p')
[[ -n "$shared" && "$(printf '%s\n' "$shared" "$bundled" | sort -V | head -n 1)" == "$shared" ]] || fail "the server carries .NET $bundled, which is older than .NET $shared of the image, so raise the SDK"
echo "the server carries .NET $bundled and the image has .NET $shared"

start first
user=$(podman inspect -f '{{.Config.User}}' "$current")
[[ "$user" == "1654:1654" ]] || fail "image must run as 1654:1654, runs as '$user'"
request POST /auth/register 201 "" "$(jq -cn --arg e "$email" '{email: $e, password: "correct-horse-battery-staple", name: "proof"}')"
field .token
user_token=$value
request POST /projects 201 "$user_token" '{"name":"proof"}'
field .id
project=$value
request POST "/projects/$project/keys" 201 "$user_token" '{"name":"proof"}'
field .secret
key=$value
request POST "/projects/$project/databases" 201 "$key" '{"name":"proof"}'
db="/projects/$project/databases/proof"
request POST "$db/collections" 201 "$key" '{"name":"notes","mode":"Schemaless"}'
request POST "$db/collections/notes/documents" 201 "$key" "$(jq -cn --arg m "$marker" '{id: "n1", marker: $m}')"
request GET "$db/collections/notes/documents/n1" 200 "$key"
field .data.marker
[[ "$value" == "$marker" ]] || fail "read-back before restart returned $value, expected $marker"
request GET /openapi.json 200
field '.externalDocs.url | rtrimstr("/docs")'
sed "s|$value|https://terrascale.tech|g" "$work/body" > "$work/openapi.json"
[[ $(podman logs "$current" 2>&1) == *"The OpenAPI document was built in"* ]] || fail "the first start must build the OpenAPI document itself"
stop

start second -e TS_PUBLIC_URL=https://terrascale.tech -e "TS_EDGE_READ_SIGNING_KEY=$(openssl rand -hex 32)"
request GET /openapi.json 200
cmp "$work/body" "$work/openapi.json" || fail "the OpenAPI document in the image differs from the one the server builds"
[[ $(podman logs "$current" 2>&1) == *"The OpenAPI document was read from"* ]] || fail "the image has no OpenAPI document for this server"
request GET "$db/collections/notes/documents/n1" 200 "$key"
field .data.marker
[[ "$value" == "$marker" ]] || fail "read-back after restart returned $value, expected $marker"
for path in /app.css /docs /docs/quickstart /docs.css /terms /privacy /security /_/landing/health; do
  request GET "$path" 200
done
stop

echo "PROVEN $image"
