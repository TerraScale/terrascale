#!/usr/bin/env bash
set -euo pipefail
sdk=${WASI_SDK_PATH:-$HOME/.cache/tsx/toolchains/wasi-sdk}
here=$(cd "$(dirname "$0")" && pwd)
source=$1
dest=$2
mkdir -p "$(dirname "$dest")"
flags=(-I"$here" -Oz -Wall -Wextra -Werror -Wl,--strip-all)
if [[ ${3:-} == bare ]]; then
 clang --target=wasm32-unknown-unknown -nostdlib -ffreestanding -Wl,--no-entry -Wl,--export-memory "${flags[@]}" "$here/terrascale.c" "$source" -o "$dest"
elif [[ -n ${ZIG:-} ]]; then
 work=$(mktemp -d)
 trap 'rm -rf "$work"' EXIT
 "$ZIG" cc -target wasm32-wasi -Oz -Wall -Wextra -Werror -c "$here/terrascale.c" -o "$work/guest.o"
 driver=cc
 if [[ $source == *.cpp ]]; then driver=c++; flags+=(-std=c++20 -fno-exceptions -fno-rtti); fi
 "$ZIG" "$driver" -target wasm32-wasi -mexec-model=reactor "${flags[@]}" "$work/guest.o" "$source" -o "$dest"
else
 if [[ ! -x "$sdk/bin/clang" && -z ${WASI_SDK_PATH:-} ]]; then bash "$here/toolchain.sh"; fi
 obj=$(mktemp --suffix=.o)
 trap 'rm -f "$obj"' EXIT
 "$sdk/bin/clang" --target=wasm32-wasip1 -Oz -Wall -Wextra -Werror -c "$here/terrascale.c" -o "$obj"
 driver=clang
 if [[ $source == *.cpp ]]; then driver=clang++; flags+=(-std=c++20 -fno-exceptions -fno-rtti); fi
 "$sdk/bin/$driver" --target=wasm32-wasip1 -mexec-model=reactor "${flags[@]}" "$obj" "$source" -o "$dest"
fi
