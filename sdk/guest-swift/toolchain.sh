#!/usr/bin/env bash
set -euo pipefail
cache="${XDG_CACHE_HOME:-$HOME/.cache}/tsx/toolchains/swift"
[[ $(uname -sm) == "Linux x86_64" ]] || { echo "The Swift installer requires Linux x64." >&2; exit 1; }
mkdir -p "$cache"
cd "$cache"
install_archive() {
    local file="swift-6.2.3-RELEASE$2.tar.gz"
    if [[ -f "$file.ready" && -d "${file%.tar.gz}" ]]; then return; fi
    if [[ ! -f "$file" ]]; then
        curl -sS --fail --location --retry 3 "https://download.swift.org/swift-6.2.3-release/$1/swift-6.2.3-RELEASE/$file" -o "$file.part"
        mv "$file.part" "$file"
    fi
    printf '%s  %s\n' "$3" "$file" | sha256sum --check >&2
    tar -xf "$file"
    touch "$file.ready"
}
install_archive ubuntu2404 -ubuntu24.04 3e0b8eaf9210131a1756e6a1a9e9103bac83609a0ae604d6f2e791053f98f115
install_archive wasm-sdk _wasm.artifactbundle 394040ecd5260e68bb02f6c20aeede733b9b90702c2204e178f3e42413edad2a
printf 'export PATH=%q:$PATH\n' "$cache/swift-6.2.3-RELEASE-ubuntu24.04/usr/bin"
printf 'export WASM_SDK=%q\n' "$cache/swift-6.2.3-RELEASE_wasm.artifactbundle/swift-6.2.3-RELEASE_wasm/wasm32-unknown-wasip1"
