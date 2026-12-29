#!/usr/bin/env bash
set -euo pipefail
root="$(cd "$(dirname "$0")" && pwd)"
if [[ "${TS_KOTLIN_WATCH:-}" != 1 ]]; then
  exec bash "$root/build.sh" "$@"
fi
entry="$1"
out="${2:-dist/app.wasm}"
for ((i=0; i<1800; ++i)); do
  if [[ -f "$out.ready" ]]; then
    read -r status hash < "$out.ready" || continue
    if [[ "$hash" = "$(sha256sum "$entry" | cut -d' ' -f1)" ]]; then
      [[ "$status" = built ]] && exit 0
      exit 1
    fi
  fi
  sleep 0.1
done
echo "Kotlin compiler did not finish within 180 seconds" >&2
exit 1
