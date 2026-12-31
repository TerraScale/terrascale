#!/usr/bin/env bash
set -euo pipefail
key="$GITHUB_ACTION_PATH/cli-public.pem"
if [[ ! -s "$key" ]]; then
    echo "Missing deploy-action/cli-public.pem. Add the CLI release signing public key in PEM format before deploying." >&2
    exit 1
fi
[[ "$VERSION" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]]
bin="$(mktemp -d "$RUNNER_TEMP/terrascale.XXXXXXXX")"
name=ts-linux-x64
url="https://github.com/TerraScale/terrascale/releases/download/cli-v$VERSION/$name"
for suffix in .manifest .sig ''; do
    curl --fail --silent --show-error --location --proto '=https' "$url$suffix" -o "$bin/ts$suffix"
done
openssl dgst -sha256 -verify "$key" -signature "$bin/ts.sig" "$bin/ts.manifest"
hash=$(openssl dgst -sha256 -r "$bin/ts" | cut -d' ' -f1)
size=$(wc -c < "$bin/ts" | tr -d ' ')
if ! printf '%s %s %s %s\n' "$VERSION" "$name" "$hash" "$size" | cmp -s - "$bin/ts.manifest"; then
    echo "The CLI does not match its signed release manifest. Check the version and download." >&2
    exit 1
fi
chmod 700 "$bin/ts"
echo "cli=$bin/ts" >> "$GITHUB_OUTPUT"
