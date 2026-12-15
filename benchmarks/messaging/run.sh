#!/usr/bin/env bash
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
BIN="${ROOT}/messaging-bench"

(
  cd "${ROOT}"
  CGO_ENABLED=0 go build -o "${BIN}" .
)

exec "${BIN}" "$@"
