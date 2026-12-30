import marshal
import sys
from pathlib import Path

root = Path(sys.argv[1]) / "Lib"
excluded = {
    "test",
    "tests",
    "tkinter",
    "idlelib",
    "ensurepip",
    "turtledemo",
    "venv",
    "ctypes",
    "multiprocessing",
}
entries = []
with open("frozen.h", "w") as out:
    for path in sorted(root.rglob("*.py")):
        rel = path.relative_to(root)
        if excluded.intersection(rel.parts):
            continue
        name = list(rel.with_suffix("").parts)
        package = name[-1] == "__init__"
        if package:
            name.pop()
        if not all(part.isidentifier() for part in name):
            continue
        code = marshal.dumps(compile(path.read_bytes(), str(rel), "exec", optimize=2))
        var = f"f{len(entries)}"
        out.write(f'static const unsigned char {var}[] = "')
        out.write("".join(f"\\{b:03o}" for b in code))
        out.write('";\n')
        entries.append(f'{{"{".".join(name)}",{var},{len(code)},{int(package)}}}')
    out.write(
        "static const struct _frozen frozen[] = {" + ",\n".join(entries) + ",{0}};\n"
    )
