import { gunzipSync } from "node:zlib";
import { createHash } from "node:crypto";
import { readFileSync } from "node:fs";

const digest = "4981a9e0d051c5e1710e1b14404319e63dc405b4cf64ce62238bd822dfc56608";

function leb(n: number, signed = false): number[] {
  const bytes = [];
  do {
    const value = n & 127;
    n >>>= 7;
    bytes.push(value | (n || signed && (value & 64) ? 128 : 0));
  } while (bytes.at(-1)! & 128);
  return bytes;
}

function read(data: Buffer, cursor: { pos: number }): number {
  let value = 0;
  for (let shift = 0; shift < 35; shift += 7) {
    const b = data.readUInt8(cursor.pos++);
    value |= (b & 127) << shift;
    if (!(b & 128)) return value;
  }
  throw new Error("Invalid engine section");
}

function vector(data: Buffer) {
  const cursor = { pos: 0 };
  const count = read(data, cursor);
  return { count, items: data.subarray(cursor.pos) };
}

function append(data: Buffer, entries: Buffer[]) {
  const { count, items } = vector(data);
  return Buffer.concat([Buffer.from(leb(count + entries.length)), items, ...entries]);
}

function entry(name: string, kind: number, index: number) {
  return Buffer.from([...leb(name.length), ...Buffer.from(name), kind, ...leb(index)]);
}

function body(code: number[]) {
  return Buffer.from([...leb(code.length + 2), 0, ...code, 11]);
}

function bytecode(engine: Buffer, source: string): Buffer {
  const mod = new WebAssembly.Module(engine);
  let memory: WebAssembly.Memory;
  let output: Buffer | undefined;
  const copy = (ptr: number, length: number) => Buffer.from(new Uint8Array(memory.buffer, ptr, length));
  const imports: WebAssembly.Imports = {
    terrascale: {
      output_write(ptr: number, length: number) { output = copy(ptr, length); },
      error_write(ptr: number, length: number) { throw new Error(copy(ptr, length).toString()); },
    },
    wasi_snapshot_preview1: {
      random_get(ptr: number, len: number) {
        crypto.getRandomValues(new Uint8Array(memory.buffer, ptr, len));
        return 0;
      },
      environ_sizes_get(count: number, size: number) {
        const view = new DataView(memory.buffer);
        view.setUint32(count, 0, true);
        view.setUint32(size, 0, true);
        return 0;
      },
      environ_get() { return 0; },
      clock_time_get(_id: number, _precision: bigint, ptr: number) {
        new DataView(memory.buffer).setBigUint64(ptr, BigInt(Date.now()) * 1000000n, true);
        return 0;
      },
    },
  };
  for (const { module, name } of WebAssembly.Module.imports(mod)) {
    imports[module]![name] ??= () => 52;
  }
  const compiler = new WebAssembly.Instance(mod, imports).exports;
  memory = compiler.memory as WebAssembly.Memory;
  const bytes = Buffer.from(source);
  const ptr = (compiler.prepare as CallableFunction)(bytes.length);
  new Uint8Array(memory.buffer, ptr, bytes.length).set(bytes);
  if ((compiler.compile as CallableFunction)() !== 0 || !output) throw new Error("Guest compilation failed");
  return output;
}

export function compileGuest(js: string, names: string[]) {
  const packed = readFileSync(new URL("./engine.gz.b64", import.meta.url), "ascii");
  const bytes = gunzipSync(Buffer.from(packed, "base64"), { maxOutputLength: 4 * 1024 * 1024 });
  if (createHash("sha256").update(bytes).digest("hex") !== digest) {
    throw new Error("Guest engine SHA-256 mismatch. Reinstall @terrascale/guest.");
  }
  const sections = new Map<number, Buffer>();
  const cursor = { pos: 8 };
  while (cursor.pos < bytes.length) {
    const id = bytes.readUInt8(cursor.pos++);
    const size = read(bytes, cursor);
    sections.set(id, bytes.subarray(cursor.pos, cursor.pos + size));
    cursor.pos += size;
  }
  const exports = vector(sections.get(7)!);
  const indices = new Map<string, number>();
  const offset = { pos: 0 };
  for (let i = 0; i < exports.count; i++) {
    const length = read(exports.items, offset);
    const name = exports.items.toString("utf8", offset.pos, offset.pos + length);
    offset.pos += length + 1;
    indices.set(name, read(exports.items, offset));
  }
  const initType = vector(sections.get(1)!).count;
  const start = vector(sections.get(2)!).count + vector(sections.get(3)!).count;
  const segment = vector(sections.get(11)!).count;
  const source = bytecode(bytes, js +
    "\n;globalThis.__dispatch = i => module.exports[" + JSON.stringify(names) + "[i]]();");
  const size = [65, ...leb(source.length, true)];
  const init = body([...size, 16, ...leb(indices.get("prepare")!), 65, 0, ...size,
    252, 8, ...leb(segment), 0, 252, 9, ...leb(segment)]);
  const handlers = names.map((_, i) =>
    body([65, ...leb(i, true), 16, ...leb(indices.get("dispatch")!)]));
  sections.set(1, append(sections.get(1)!, [Buffer.from([96,0,0]), Buffer.from([96,0,1,127])]));
  sections.set(3, append(sections.get(3)!, [init, ...handlers].map((_,i) => Buffer.from(leb(initType + Number(i > 0))))));
  sections.set(7, append(Buffer.from([0]), [
    entry("memory", 2, 0),
    entry("_initialize", 0, start),
    ...names.map((name,i) => entry(name, 0, start + 1 + i)),
  ]));
  sections.set(10, append(sections.get(10)!, [init, ...handlers]));
  sections.set(11, append(sections.get(11)!, [Buffer.concat([Buffer.from([1, ...leb(source.length)]), source])]));
  const parts = [bytes.subarray(0, 8)];
  for (const [id, data] of sections) {
    if (id === 10) {
      const count = leb(segment + 1);
      parts.push(Buffer.from([12, count.length, ...count]));
    }
    parts.push(Buffer.from([id, ...leb(data.length)]), data);
  }
  const result = Buffer.concat(parts);
  if (!WebAssembly.validate(result)) throw new Error("Invalid guest WebAssembly module");
  return result;
}
