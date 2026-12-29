#!/usr/bin/env bash
set -euo pipefail
zig=${ZIG:-${ZIG_HOME:-$HOME/.cache/tsx/toolchains/zig}/zig}
if [[ ! -x "$zig" && -z ${ZIG:-}${ZIG_HOME:-} ]]; then bash "$(dirname "$0")/toolchain.sh"; fi
mkdir -p "$(dirname "$2")"
"$zig" build-exe "$1" -target wasm32-wasi -O ReleaseSmall -fno-entry --stack "${TS_STACK_BYTES:-65536}" -rdynamic -fstrip -femit-bin="$2"
