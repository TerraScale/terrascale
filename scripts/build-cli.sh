#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
: "${TS_CLI_PUBLIC_KEY:?Set TS_CLI_PUBLIC_KEY to the base64 DER public key}"
: "${TS_CLI_SIGNING_KEY_FILE:?Set TS_CLI_SIGNING_KEY_FILE to the P-256 private key file}"
version=${1:?Pass a release version}
[[ $version =~ ^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$ ]]
shift
rids=("$@")
if (( ! ${#rids[@]} )); then
    rids=(linux-x64 linux-arm64 linux-musl-x64 osx-x64 osx-arm64 win-x64 win-arm64)
fi
out=${TS_CLI_OUTPUT:-"$PWD/artifacts/cli"}
mkdir -p "$out"
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
key=$TS_CLI_SIGNING_KEY_FILE
unset TS_CLI_SIGNING_KEY_FILE
openssl pkey -in "$key" -pubout -outform DER > "$work/public"
if [[ $(openssl base64 -A -in "$work/public") != "$TS_CLI_PUBLIC_KEY" ]]; then
    echo "The signing key does not match TS_CLI_PUBLIC_KEY." >&2
    exit 1
fi
for rid in "${rids[@]}"; do
    case "$rid" in
        win-x64|win-arm64) ext=.exe ;;
        linux-x64|linux-arm64|linux-musl-x64|osx-x64|osx-arm64) ext= ;;
        *) exit 1 ;;
    esac
    dotnet publish tools/TerraScale.Cli -c Release -r "$rid" -p:CliStandalone=true -p:Version="$version" \
        --artifacts-path "$work/build" -o "$work/$rid"
    name=ts-$rid$ext
    cp "$work/$rid/ts$ext" "$out/$name"
    hash=$(openssl dgst -sha256 -r "$out/$name" | cut -d' ' -f1)
    size=$(wc -c < "$out/$name" | tr -d ' ')
    printf '%s %s %s %s\n' "$version" "$name" "$hash" "$size" > "$out/$name.manifest"
    openssl dgst -sha256 -sign "$key" -out "$out/$name.sig" "$out/$name.manifest"
done
