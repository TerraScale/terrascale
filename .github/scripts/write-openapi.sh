#!/usr/bin/env bash
set -euo pipefail

publish=$(cd "${1:?published server required}" && pwd)
work=$(mktemp -d)
port=$((20000 + RANDOM % 10000))
server=""
stop() {
  [[ -z $server ]] || kill "$server" 2>/dev/null || true
  wait
  rm -rf "$work"
}
trap stop EXIT
rm -f "$publish"/openapi-*.json
TS_MASTER_KEY=$(openssl rand -hex 32)
TS_EDGE_READ_SIGNING_KEY=$(openssl rand -hex 32)
export TS_MASTER_KEY TS_EDGE_READ_SIGNING_KEY
TS_PORT=$port TS_DATA_DIR="$work/data" TS_LOCAL_DEV=true TS_PUBLIC_URL=https://terrascale.tech "$publish/TerraScale.Server" > "$work/log" 2>&1 &
server=$!
until curl -fsS --max-time 60 -o "$work/openapi.json" "http://127.0.0.1:$port/openapi.json" 2>/dev/null; do
  if ! kill -0 "$server" 2>/dev/null || ((SECONDS > 90)); then
    echo "write-openapi: the published server gave no OpenAPI document" >&2
    tail -n 40 "$work/log" >&2
    exit 1
  fi
  sleep 0.05
done
name=$(grep -oE 'openapi-[0-9a-f]{64}\.json' "$work/log" | sort -u)
[[ $name =~ ^openapi-[0-9a-f]{64}\.json$ ]]
jq -e '(.openapi | startswith("3.1.")) and (.paths | length > 100) and .externalDocs.url == "https://terrascale.tech/docs"' "$work/openapi.json" > /dev/null
mv "$work/openapi.json" "$publish/$name"
echo "$name: $(wc -c < "$publish/$name") bytes after ${SECONDS}s"
