import fs from "node:fs";
import path from "node:path";

export type FixtureManifest = {
  readonly dir: string;
  readonly sse: { readonly file: string; readonly bytes: number; readonly frames: number; readonly collection: string };
  readonly live: { readonly file: string; readonly bytes: number; readonly deltas: number; readonly rows: number; readonly query: string; readonly collection: string; readonly finalRows: number };
  readonly aggregate: { readonly file: string; readonly bytes: number; readonly frames: number; readonly rows: number; readonly query: string; readonly collection: string };
  readonly bookmarks: { readonly file: string; readonly distinct: number };
};

type Workload = {
  readonly micro: {
    readonly micro_sse_parse: { readonly frames: number };
    readonly micro_live_patch: { readonly deltas: number; readonly rows: number };
    readonly micro_aggregate_diff: { readonly frames: number; readonly rows: number };
    readonly micro_bookmark_observe: { readonly distinct: number };
  };
};

const NODE = "local-e2e";
const BASE_HLC = 1_765_000_000_000_000_000n;
const BASE_TIME = Date.UTC(2026, 11, 1, 12, 0, 0);
const CATEGORIES = 8;

class Lcg {
  #state: number;

  constructor(seed: number) {
    this.#state = seed >>> 0;
  }

  next(): number {
    this.#state = (Math.imul(this.#state, 1664525) + 1013904223) >>> 0;
    return this.#state;
  }

  below(n: number): number {
    return this.next() % n;
  }
}

class ChunkWriter {
  readonly #fd: number;
  readonly #encoder = new TextEncoder();
  #parts: string[] = [];
  #pending = 0;
  bytes = 0;

  constructor(file: string, bom: boolean) {
    this.#fd = fs.openSync(file, "w");
    if (bom) {
      fs.writeSync(this.#fd, Buffer.from([0xef, 0xbb, 0xbf]));
      this.bytes += 3;
    }
  }

  write(text: string): void {
    this.#parts.push(text);
    this.#pending += text.length;
    if (this.#pending > 1 << 20) {
      this.#flush();
    }
  }

  #flush(): void {
    if (this.#parts.length === 0) {
      return;
    }
    const encoded = this.#encoder.encode(this.#parts.join(""));
    fs.writeSync(this.#fd, encoded);
    this.bytes += encoded.byteLength;
    this.#parts = [];
    this.#pending = 0;
  }

  close(): number {
    this.#flush();
    fs.closeSync(this.#fd);
    return this.bytes;
  }
}

const iso = (offsetMs: number): string => new Date(BASE_TIME + offsetMs).toISOString();

const hash = (n: number): string => (n >>> 0).toString(16).padStart(8, "0") + ((Math.imul(n, 2654435761) >>> 0).toString(16).padStart(8, "0"));

const watermark = (seq: number): string => `{"e":1,"n":"${NODE}","s":${seq},"vv":{"${NODE}":${seq}}}`;

const itemData = (n: number): Record<string, unknown> => ({
  title: `Item ${n} ${["alpha", "bravo", "charlie", "delta", "echo"][n % 5]}`,
  category: `cat-${n % CATEGORIES}`,
  score: n % 100,
  active: n % 2 === 0,
  views: (n * 7) % 1000,
  tags: [`t${n % 5}`, `t${n % 3}`],
});

const wireRow = (id: string, n: number): string =>
  JSON.stringify({ id, h: hash(n), createdAt: iso(n), updatedAt: iso(n + 1), data: itemData(n) });

function splitMultiline(json: string): string[] {
  const parts: string[] = [];
  let start = 0;
  for (let i = 0; i < json.length; i++) {
    if (json[i] === "," && json[i + 1] === '"' && i - start > 60) {
      parts.push(json.slice(start, i + 1));
      start = i + 1;
    }
  }
  parts.push(json.slice(start));
  return parts;
}

function writeSse(file: string, frames: number, collection: string): number {
  const out = new ChunkWriter(file, true);
  const types = ["insert", "update", "delete"] as const;
  for (let i = 0; i < frames; i++) {
    const seq = i + 1;
    const hlc = BASE_HLC + BigInt(i * 16);
    const eventType = types[i % 3] ?? "insert";
    const eventId = `${NODE}:0:${seq}:${hlc}`;
    const documentId = `doc-${String(i % 5000).padStart(6, "0")}`;
    const document = eventType === "delete" ? "null" : JSON.stringify(itemData(i));
    const payload =
      `{"seq":${seq},"hlc":${hlc},"opId":"${hash(i).slice(6)}","originNode":"${NODE}",` +
      `"eventType":"${eventType}","database":"benchdb","collection":"${collection}","documentId":"${documentId}",` +
      `"document":${document},"timestamp":"${iso(i)}"}`;
    if (i % 4 === 3) {
      const lines = splitMultiline(payload).map((line) => `data: ${line}\n`).join("");
      out.write(`id: ${eventId}\nevent: ${eventType}\n${lines}\n`);
    } else {
      out.write(`id: ${eventId}\nevent: ${eventType}\ndata: ${payload}\n\n`);
    }
    if (i % 1000 === 999) {
      out.write(": keepalive\n\n");
    }
  }
  return out.close();
}

function writeLive(file: string, deltas: number, rows: number, query: string): { bytes: number; finalRows: number } {
  const out = new ChunkWriter(file, false);
  const rng = new Lcg(0x5eed);
  const order: string[] = [];
  const puts: string[] = [];
  for (let n = 0; n < rows; n++) {
    const id = `r${String(n).padStart(5, "0")}`;
    order.push(id);
    puts.push(wireRow(id, n));
  }
  out.write(`event: live\ndata: {"w":${watermark(1)},"q":{"${query}":{"reset":true,"total":${rows},"put":[${puts.join(",")}]}}}\n\n`);
  for (let k = 1; k <= deltas; k++) {
    const kind = k % 20;
    let delta: string;
    if (kind <= 9 || order.length < 4) {
      const id = order[rng.below(order.length)] ?? "r00000";
      delta = `"chg":[["${id}","${hash(k)}",[["=",["data","views"],${k}],["=",["data","score"],${k % 100}],["=",["updatedAt"],"${iso(k * 10)}"]]]]`;
    } else if (kind === 10) {
      const id = order[rng.below(order.length)] ?? "r00000";
      delta = `"chg":[["${id}","${hash(k)}",[["-",["data","tags"]]]]]`;
    } else if (kind === 11) {
      const id = order[rng.below(order.length)] ?? "r00000";
      delta = `"chg":[["${id}","${hash(k)}",[["=",["data","tags"],["t${k % 5}","hot"]]]]]`;
    } else if (kind <= 14) {
      const id = `n${String(k).padStart(6, "0")}`;
      order.push(id);
      delta = `"total":${order.length},"put":[${wireRow(id, k)}]`;
    } else if (kind <= 17) {
      const index = rng.below(order.length);
      const id = order[index] ?? "r00000";
      order.splice(index, 1);
      delta = `"total":${order.length},"rm":["${id}"]`;
    } else {
      const from = rng.below(order.length);
      const id = order[from] ?? "r00000";
      order.splice(from, 1);
      const anchorIndex = rng.below(order.length + 1);
      const anchor = anchorIndex === order.length ? null : (order[anchorIndex] ?? null);
      if (anchor === null) {
        order.unshift(id);
      } else {
        order.splice(order.indexOf(anchor) + 1, 0, id);
      }
      delta = `"mv":[["${id}",${anchor === null ? "null" : `"${anchor}"`}]]`;
    }
    out.write(`event: live\ndata: {"w":${watermark(k + 1)},"q":{"${query}":{${delta}}}}\n\n`);
  }
  order.push("__end__");
  out.write(`event: live\ndata: {"w":${watermark(deltas + 2)},"q":{"${query}":{"total":${order.length},"put":[${wireRow("__end__", deltas + 1)}]}}}\n\n`);
  out.write(`event: closed\ndata: {"reason":"bench_complete"}\n\n`);
  return { bytes: out.close(), finalRows: order.length };
}

function writeAggregate(file: string, frames: number, rows: number, query: string): number {
  const out = new ChunkWriter(file, false);
  for (let k = 0; k < frames; k++) {
    const cells: string[] = [];
    for (let r = 0; r < rows; r++) {
      const group = k === frames - 1 && r === 0 ? "__end__" : `g${String(r).padStart(2, "0")}`;
      cells.push(`{"category":"${group}","n":${(k + r) % 997},"v":${(k * 31 + r * 7) % 100000}}`);
    }
    const reset = k === 0 ? `"reset":true,` : "";
    out.write(`event: live\ndata: {"w":${watermark(k + 1)},"q":{"${query}":{${reset}"agg":[${cells.join(",")}]}}}\n\n`);
  }
  out.write(`event: closed\ndata: {"reason":"bench_complete"}\n\n`);
  return out.close();
}

function writeBookmarks(file: string, distinct: number): void {
  const lines: string[] = [];
  for (let j = 0; j < distinct; j++) {
    lines.push(`node-${j % 3}:${1000 + (j >> 1)}:${BASE_HLC + BigInt(j >> 2)}`);
  }
  fs.writeFileSync(file, `${lines.join("\n")}\n`);
}

export function generateFixtures(dir: string, workload: Workload, collection: string): FixtureManifest {
  fs.mkdirSync(dir, { recursive: true });
  const micro = workload.micro;
  const sseFile = path.join(dir, "sse.bin");
  const liveFile = path.join(dir, "live.bin");
  const aggFile = path.join(dir, "aggregate.bin");
  const bookmarkFile = path.join(dir, "bookmarks.txt");
  const sseBytes = writeSse(sseFile, micro.micro_sse_parse.frames, collection);
  const live = writeLive(liveFile, micro.micro_live_patch.deltas, micro.micro_live_patch.rows, "q1");
  const aggBytes = writeAggregate(aggFile, micro.micro_aggregate_diff.frames, micro.micro_aggregate_diff.rows, "a1");
  writeBookmarks(bookmarkFile, micro.micro_bookmark_observe.distinct);
  const manifest: FixtureManifest = {
    dir,
    sse: { file: sseFile, bytes: sseBytes, frames: micro.micro_sse_parse.frames, collection },
    live: {
      file: liveFile,
      bytes: live.bytes,
      deltas: micro.micro_live_patch.deltas,
      rows: micro.micro_live_patch.rows,
      query: "q1",
      collection,
      finalRows: live.finalRows,
    },
    aggregate: { file: aggFile, bytes: aggBytes, frames: micro.micro_aggregate_diff.frames, rows: micro.micro_aggregate_diff.rows, query: "a1", collection },
    bookmarks: { file: bookmarkFile, distinct: micro.micro_bookmark_observe.distinct },
  };
  fs.writeFileSync(path.join(dir, "manifest.json"), JSON.stringify(manifest, null, 2));
  return manifest;
}
