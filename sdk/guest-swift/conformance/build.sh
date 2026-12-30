#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
export TS_EXPORTS="before_upload handle_tool on_start on_stop on_job on_queue_message on_cron on_ws_connect on_ws_message payment_quote payment_confirm describe_manifest"
bash build.sh conformance/App.swift "${1:-dist/app.wasm}"
