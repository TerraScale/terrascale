import argparse
import ast
import base64
import gzip
import hashlib
import json
from pathlib import Path

package = Path(__file__).parent


def number(n):
    encoded = bytearray()
    while n >= 128:
        encoded.append(128 | n & 127)
        n >>= 7
    encoded.append(n)
    return encoded


def read(data, pos):
    n = shift = 0
    while True:
        b = data[pos]
        pos += 1
        n |= (b & 127) << shift
        if b < 128:
            return n, pos
        shift += 7


def assemble(engine, address, source, names):
    module = bytearray(engine[:8])
    pos = 8
    while pos < len(engine):
        section = engine[pos]
        length, pos = read(engine, pos + 1)
        payload = engine[pos : pos + length]
        pos += length
        if section == 7:
            count, cursor = read(payload, 0)
            entries = []
            for _ in range(count):
                start = cursor
                size, cursor = read(payload, cursor)
                name = payload[cursor : cursor + size].decode()
                _, cursor = read(payload, cursor + size + 1)
                if name in names or name in ("memory", "_initialize"):
                    entries.append(payload[start:cursor])
            payload = number(len(entries)) + b"".join(entries)
        if section == 11:
            count, cursor = read(payload, 0)
            offset = number(address)
            if offset[-1] & 64:
                offset[-1] |= 128
                offset.append(0)
            segment = b"\0\x41" + offset + b"\x0b" + number(len(source)) + source
            payload = number(count + 1) + payload[cursor:] + segment
        if section == 12:
            payload = number(read(payload, 0)[0] + 1)
        module.append(section)
        module.extend(number(len(payload)))
        module.extend(payload)
    return module


def build():
    parser = argparse.ArgumentParser()
    parser.add_argument("--vendor", type=Path)
    parser.add_argument("--output", type=Path, default=Path("dist/app.wasm"))
    args = parser.parse_args()
    settings = json.loads((package / "engine.json").read_text())
    engine = gzip.decompress(base64.b64decode((package / "engine.gz.b64").read_bytes()))
    if hashlib.sha256(engine).hexdigest() != settings["sha256"]:
        raise SystemExit("Engine checksum mismatch. Reinstall terrascale-guest.")
    sources = {}
    names = {"handle"}

    def add(path, filename):
        code = path.read_text(encoding="utf-8")
        tree = ast.parse(code, filename)
        for node in ast.walk(tree):
            if (
                isinstance(node, ast.Call)
                and isinstance(node.func, ast.Attribute)
                and node.func.attr == "on"
            ):
                if node.args and isinstance(node.args[0], ast.Constant):
                    names.add(node.args[0].value)
        name = filename[:-3].replace("/", ".").removesuffix(".__init__")
        if name in sources:
            raise SystemExit(f"Duplicate Python module {name}")
        sources[name] = (filename, code)

    for filename in ("__init__.py", "wire.py", "clients.py"):
        add(package / filename, "terrascale_guest/" + filename)
    add(Path("app.py"), "app.py")
    if args.vendor:
        for path in sorted(args.vendor.rglob("*.py")):
            add(path, path.relative_to(args.vendor).as_posix())
    unknown = names.difference(settings["exports"])
    if unknown:
        raise SystemExit(f"Unsupported exports: {unknown}")
    source = (
        "_sources = " + ascii(sources) + "\n" + (package / "bootstrap.py").read_text()
    ).encode()
    if len(source) >= 8388608:
        raise SystemExit("Bundled Python source exceeds 8 MiB")
    module = assemble(engine, settings["address"], source, names)
    args.output.parent.mkdir(parents=True, exist_ok=True)
    args.output.write_bytes(module)
    print(f"{args.output} ({len(module)} bytes)")


if __name__ == "__main__":
    build()
