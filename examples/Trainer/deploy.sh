#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")"
dotnet publish Rules -c Release -o Rules/bin/published
curl -fsS -X POST -H 'Datastar-Request: true' -w 'Local component reload took %{time_total}s\n' http://127.0.0.1:5298/reload
