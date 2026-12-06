import { isDeepStrictEqual } from "node:util";
import { arr, num, obj, ok, str, type JsonObject } from "./assert.ts";
import type { SseStream } from "./sse.ts";

export type WireRow = {
  readonly id: string;
  readonly h: string;
  readonly data: JsonObject;
};

export type WireChange = {
  readonly id: string;
  readonly h: string;
  readonly ops: readonly unknown[];
};

export type WireDelta = {
  readonly d: string;
  readonly reset: boolean;
  readonly total: number | undefined;
  readonly put: readonly WireRow[];
  readonly chg: readonly WireChange[];
  readonly rm: readonly string[];
};

export type WireFrame = {
  readonly e: number;
  readonly n: string;
  readonly s: number;
  readonly vv: Readonly<Record<string, number>>;
  readonly q: Readonly<Record<string, WireDelta>>;
};

const toDelta = (value: unknown, label: string): WireDelta => {
  const delta = obj(value, label);
  return {
    d: str(delta["d"], `${label}.d`),
    reset: delta["reset"] === true,
    total: delta["total"] === undefined ? undefined : num(delta["total"], `${label}.total`),
    put: arr(delta["put"] ?? [], `${label}.put`).map((row, i) => {
      const r = obj(row, `${label}.put[${i}]`);
      return { id: str(r["id"], `${label}.put[${i}].id`), h: str(r["h"], `${label}.put[${i}].h`), data: obj(r["data"], `${label}.put[${i}].data`) };
    }),
    chg: arr(delta["chg"] ?? [], `${label}.chg`).map((change, i) => {
      const [id, h, ops] = arr(change, `${label}.chg[${i}]`);
      return { id: str(id, `${label}.chg[${i}].id`), h: str(h, `${label}.chg[${i}].h`), ops: arr(ops, `${label}.chg[${i}].ops`) };
    }),
    rm: arr(delta["rm"] ?? [], `${label}.rm`).map((id, i) => str(id, `${label}.rm[${i}]`)),
  };
};

export function parseFrame(body: JsonObject, label: string): WireFrame {
  const w = obj(body["w"], `${label}.w`);
  const vv = obj(w["vv"], `${label}.w.vv`);
  const q = obj(body["q"], `${label}.q`);
  return {
    e: num(w["e"], `${label}.w.e`),
    n: str(w["n"], `${label}.w.n`),
    s: num(w["s"], `${label}.w.s`),
    vv: Object.fromEntries(Object.entries(vv).map(([node, seq]) => [node, num(seq, `${label}.w.vv.${node}`)])),
    q: Object.fromEntries(Object.entries(q).map(([alias, delta]) => [alias, toDelta(delta, `${label}.q.${alias}`)])),
  };
}

export async function nextFrame(stream: SseStream, label: string, timeoutMs = 3_000): Promise<WireFrame> {
  return parseFrame(await stream.json(label, "live", () => true, timeoutMs), label);
}

export function delta(frame: WireFrame, alias: string, label: string): WireDelta {
  const found = frame.q[alias];
  ok(found !== undefined, `${label}: frame must carry query '${alias}' (got ${Object.keys(frame.q).join(",") || "none"})`);
  return found;
}

export const changedIds = (d: WireDelta): string[] => [...d.put.map((row) => row.id), ...d.chg.map((change) => change.id)].sort();

export const hasOp = (ops: readonly unknown[], expected: readonly unknown[]): boolean => ops.some((op) => isDeepStrictEqual(op, expected));

export class Mirror {
  readonly rows = new Map<string, string>();
  digest = "";

  apply(d: WireDelta | undefined): void {
    if (d === undefined) {
      return;
    }
    if (d.reset) {
      this.rows.clear();
    }
    for (const id of d.rm) {
      this.rows.delete(id);
    }
    for (const row of d.put) {
      this.rows.set(row.id, row.h);
    }
    for (const change of d.chg) {
      this.rows.set(change.id, change.h);
    }
    this.digest = d.d;
  }

  ids(): string[] {
    return [...this.rows.keys()].sort();
  }

  resume(): { readonly d: string; readonly rows: Readonly<Record<string, string>> } {
    return { d: this.digest, rows: Object.fromEntries(this.rows) };
  }
}

export async function follow(
  stream: SseStream,
  label: string,
  mirrors: Readonly<Record<string, Mirror>>,
  match: (frame: WireFrame) => boolean,
  timeoutMs = 3_000,
): Promise<WireFrame> {
  const deadline = Date.now() + timeoutMs;
  for (;;) {
    const frame = await nextFrame(stream, label, Math.max(1, deadline - Date.now()));
    for (const [alias, mirror] of Object.entries(mirrors)) {
      mirror.apply(frame.q[alias]);
    }
    if (match(frame)) {
      return frame;
    }
  }
}
