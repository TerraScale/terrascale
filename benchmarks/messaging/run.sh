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
  printf '%s\n' \
    'Use run.sh --local-cluster [flags] for a disposable TerraScale Release server and three local JetStream nodes. Requires Bun, Go, nats-server and the built Release server.' \
    'Use --shared-host-cpus=0,1,2 on Linux with taskset to bind each broker to a distinct logical CPU. Each TerraScale API shares the CPU of its local broker. The client and relays keep their original affinity.' \
    'Add --ts-sdk-batch-size=100 to use the TerraScale Go SDK on both WebSockets in the throughput test. The default test writes one frame at a time with the standard benchmark client.' \
    'Add --regional-rtt-ms=N to send every inter-broker route through loopback relays that add N ms of round trip (N/2 each way, with bounded buffers). Clients stay on the first broker without added delay.' \
    'In that mode TerraScale runs first; its queue leaders are only observed, then the fresh native benchmark stream and consumer leaders are moved to the same brokers and checked again after timing.' \
    'Routes, relay coverage and measured route RTT are verified before and after the run. pubsub-* stays on one host and does not cross a delayed route, so it is not a cross-region result.' \
    'Add --cross-region-pubsub with --regional-rtt-ms=N to run only pubsub-*, publishing on broker 0 and subscribing on broker 1. TerraScale runs two replicated APIs, each attached to its own broker, sharing one tenant, key and two-region database.' \
    'Each message then crosses one delayed route. Every payload, sequence, event and count is verified with no extras, every latency sample must exceed the one-way floor, and broker attachments are checked before and after.' \
    'Example: run.sh --local-cluster --regional-rtt-ms=100 --scenarios=durable-e2e-roundtrip --warmup-e2e=20 --count-e2e=200 --json-out=/tmp/regional.json' \
    'Example: run.sh --local-cluster --regional-rtt-ms=100 --cross-region-pubsub --count-pubsub-lat=200 --count-pubsub-thr=20000 --json-out=/tmp/cross-region.json'
fi

exec "${BIN}" "$@"
