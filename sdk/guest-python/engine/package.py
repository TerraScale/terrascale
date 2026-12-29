import base64
import gzip
import hashlib
import json
from pathlib import Path
import re
import subprocess

import sys

sys.path.insert(0, str(Path(__file__).resolve().parent.parent))
from terrascale_guest.__main__ import read, number


def compact(wasm):
    pos = 8
    out = bytearray(wasm[:8])
    while pos < len(wasm):
        section = wasm[pos]
        size, pos = read(wasm, pos + 1)
        payload = wasm[pos : pos + size]
        pos += size
        if section == 12:
            payload = b"\x01"
        if section == 11:
            count, i = read(payload, 0)
            image = bytearray()
            for j in range(count):
                assert payload[i : i + 2] == b"\0\x41"
                address, i = read(payload, i + 2)
                assert payload[i] == 11
                if j == 0:
                    base = address
                    prefix = b"\0\x41" + number(address) + b"\x0b"
                length, i = read(payload, i + 1)
                assert address >= base + len(image)
                image.extend(bytes(address - base - len(image)))
                image.extend(payload[i : i + length])
                i += length
            payload = b"\x01" + prefix + number(len(image)) + image
        out.append(section)
        out.extend(number(len(payload)))
        out.extend(payload)
    return bytes(out)


here = Path(__file__).resolve().parent
package = here.parent / "terrascale_guest"
wasm = compact(Path("engine.wasm").read_bytes())
dump = subprocess.check_output(
    ["wasm-objdump", "-x", "-j", "Global", "engine.wasm"], text=True
)
address = int(re.search(r"<bundle>.*init i32=(\d+)", dump)[1])
metadata = {
    "address": address,
    "sha256": hashlib.sha256(wasm).hexdigest(),
    "exports": re.findall(r"HANDLER\((\w+)\)", (here / "handlers.h").read_text()),
}
(package / "engine.json").write_text(json.dumps(metadata, indent=2) + "\n")
encoded = base64.b64encode(gzip.compress(wasm, compresslevel=6, mtime=0))
(package / "engine.gz.b64").write_bytes(
    b"".join(encoded[i : i + 16384] + b"\n" for i in range(0, len(encoded), 16384))
)
