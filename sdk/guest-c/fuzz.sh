#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")"
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
mkdir "$work/corpus"
printf '%s' '{"text":"\uD800\uDC00\n","a":[null,true,1.5]}' > "$work/corpus/escape"
printf '%s' '"\u0000\uD800"' > "$work/corpus/surrogate"
printf '[%.0s' {1..100} > "$work/corpus/depth"
printf '\001\000\000\000\002\000\000\000{}body' > "$work/corpus/frame"
clang -fsanitize=fuzzer,address,undefined -g -O1 fuzz.c terrascale.c -o "$work/fuzz"
"$work/fuzz" "$work/corpus" -artifact_prefix="$PWD/" -max_len=4096 -runs="${1:-1000000}"
