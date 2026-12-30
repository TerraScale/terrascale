#!/usr/bin/env bash
set -euo pipefail
if [[ -z ${WASM_SDK:-} ]]; then
    settings=$(bash "$(dirname "$0")/toolchain.sh")
    eval "$settings"
fi
sdk="${WASM_SDK:?Set WASM_SDK to the wasm32-unknown-wasip1 directory in the Swift 6.2.3 WebAssembly SDK}"
linker="$(dirname "$(realpath "$(command -v swiftc)")")/wasm-ld"
if ! "$linker" --version >/dev/null 2>&1; then linker=/usr/bin/wasm-ld; fi
if [[ ! -x "$linker" ]]; then echo "Install wasm-ld with sudo apt-get install lld" >&2; exit 1; fi
root="$(cd "$(dirname "$0")" && pwd)"
out="${2:-dist/app.wasm}"
mkdir -p "$(dirname "$out")"
flags=()
optimization=("${SWIFT_OPT:--Osize}")
if [[ "${TS_DEV:-0}" == 1 ]]; then
    optimization=(-num-threads 4 "${SWIFT_OPT:--Onone}")
fi
for name in ${TS_EXPORTS:-}; do
    [[ "$name" =~ ^[a-z][a-z0-9_]{0,63}$ ]] || exit 2
    flags+=("-DTS_$name" -Xlinker "--export=$name")
done
libs="$(mktemp -d)"
trap 'rm -rf "$libs"' EXIT
ln -s "$sdk/WASI.sdk/lib/wasm32-wasip1/libc++.a" "$libs/libstdc++.a"
swiftc -L "$libs" -lc++abi "${flags[@]}" -target wasm32-unknown-wasip1 -sdk "$sdk/WASI.sdk" -resource-dir "$sdk/swift.xctoolchain/usr/lib/swift_static" -static-stdlib -parse-as-library -import-objc-header "$root/Host.h" -wmo "${optimization[@]}" -warnings-as-errors -Xclang-linker -O0 -Xclang-linker -nodefaultlibs -Xlinker -lc -Xlinker "$sdk/WASI.sdk/lib/wasip1/libclang_rt.builtins-wasm32.a" -Xclang-linker -fuse-ld="$linker" -Xclang-linker -mexec-model=reactor -Xlinker --strip-all -Xlinker --export=handle "$root"/src/*.swift "$1" -o "$out"
