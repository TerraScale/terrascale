#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")"
dotnet publish Rules -c Release -o Rules/bin/published
dotnet build ../../src/TerraScale.Server -c Release
dotnet build Host -c Release
data="$(mktemp -d)"
api=http://127.0.0.1:5297
env -i HOME="$HOME" PATH="$PATH" DOTNET_ROOT="${DOTNET_ROOT:-}" TS_LOCAL_DEV=true TS_PORT=5297 TS_PUBLIC_URL="$api" TS_DATA_DIR="$data" Kestrel__Endpoints__Demo__Url="$api" dotnet ../../src/TerraScale.Server/bin/Release/net11.0/TerraScale.Server.dll >"$data/server.log" 2>&1 &
server=$!
cleanup() {
  kill "$server" 2>/dev/null || true
  wait "$server" || true
  rm -rf -- "$data"
}
trap cleanup EXIT
for attempt in {1..100}; do
  kill -0 "$server" || { tail "$data/server.log"; exit 1; }
  if curl -fs "$api/ready" >/dev/null; then break; fi
  sleep 0.1
done
curl -fsS "$api/ready" >/dev/null
token=
post() {
  curl -fsS "$api/$1" -H 'Content-Type: application/json' -H "Authorization: Bearer $token" --data "$2"
}
token="$(post auth/register "{\"name\":\"Trainer\",\"email\":\"demo@example.com\",\"password\":\"$(openssl rand -hex 24)\"}" | jq -er .token)"
project="$(post projects '{"name":"trainer"}' | jq -er .id)"
token="$(post "projects/$project/keys" '{"name":"demo"}' | jq -er .secret)"
post databases '{"name":"main"}' >/dev/null
post databases/main/collections '{"name":"sessions","mode":"Schemaless"}' >/dev/null
for row in 'strength 8 4' 'mobility 12 10' 'running 6 6'; do
  read -r id capacity booked <<<"$row"
  post databases/main/collections/sessions/documents "{\"id\":\"$id\",\"capacity\":$capacity,\"booked\":$booked}" >/dev/null
done
TRAINER_KEY="$token" dotnet run --no-launch-profile --no-build -c Release --project Host
