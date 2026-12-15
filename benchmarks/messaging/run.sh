#!/usr/bin/env bash
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
BIN="${ROOT}/messaging-bench"

(
  cd "${ROOT}"
  CGO_ENABLED=0 go build -o "${BIN}" .
)

if [[ "${1:-}" == "--local-cluster" ]]; then
  shift
  if [[ "${1:-}" != "--help" && "${1:-}" != "-h" ]]; then
    exec bun "${ROOT}/local.mts" "$@"
  fi
fi

if [[ "${1:-}" == "--help" || "${1:-}" == "-h" ]]; then
  printf '%s\n' 'Use run.sh --local-cluster [flags] for a disposable TerraScale Release server and three local JetStream nodes. Requires Bun, Go, nats-server and the built Release server.'
fi

exec "${BIN}" "$@"
