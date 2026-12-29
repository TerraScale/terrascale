#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")"
zig=${ZIG:-${ZIG_HOME:-$HOME/.cache/tsx/toolchains/zig}/zig}
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
mkdir "$work/corpus"
printf '%s' '{"method":"GET","path":"/hello/\uD800\uDC00","user":null}' > "$work/corpus/request"
printf '%s' '"\u0000\uD800"' > "$work/corpus/surrogate"
printf '[%.0s' {1..100} > "$work/corpus/depth"
printf '\001\000\000\000\002\000\000\000{}body' > "$work/corpus/frame"
"$zig" build-obj fuzz.zig -O ReleaseSafe -fllvm -fno-emit-bin -femit-llvm-ir="$work/fuzz.ll" -lc
sed -E 's/"probe-stack"="__zig_probe_stack"//g; /^attributes .*uwtable/s/uwtable/sanitize_address uwtable/' "$work/fuzz.ll" > "$work/asan.ll"
clang -Wno-override-module -O0 -fsanitize=fuzzer,address,undefined "$work/asan.ll" -lquadmath -o "$work/fuzz"
"$work/fuzz" "$work/corpus" -artifact_prefix="$PWD/" -max_len=4096 -runs="${1:-1000000}"
