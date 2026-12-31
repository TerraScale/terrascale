#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")"
sdk=../../../sdk/guest-c
tmp=$(mktemp)
trap 'rm -f "$tmp"' EXIT
clang --target=wasm32 -Oz -nostdlib -ffreestanding -I"$sdk" AppStatic.c "$sdk/terrascale.c" -Wl,--no-entry,--strip-all,--global-base=8390656,--export-memory -o "$tmp"
python3 - "$tmp" <<'PY'
import base64, pathlib, sys, textwrap
data = pathlib.Path(sys.argv[1]).read_bytes()
offset = 8
def number():
    global offset
    result = shift = 0
    while True:
        b = data[offset]
        offset += 1
        result |= (b & 127) << shift
        if b < 128:
            return result
        shift += 7
while offset < len(data):
    start = offset
    kind, length = number(), number()
    if kind == 11:
        assert offset + length == len(data)
        count = number()
        break
    assert kind != 12
    offset += length
def encode(b):
    return ' +\n        '.join('"' + part + '"' for part in textwrap.wrap(base64.b64encode(b).decode(), 112))
pathlib.Path('AppStaticModule.cs').write_text(f'''namespace TerraScale.Cli.Apps;

internal static partial class AppStatic
{{
    private const int Segments = {count};
    private const string ModulePrefix =
        {encode(data[:start])};
    private const string ModuleData =
        {encode(data[offset:])};
}}
''')
PY
