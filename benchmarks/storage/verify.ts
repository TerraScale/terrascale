import type { Database } from "bun:sqlite";
import { isDeepStrictEqual } from "node:util";

type Entry = { payload: Uint8Array | string; id: string; f_label: string; _extra: string; _created_at: string; _updated_at: string };

export function verifyLog(db: Database, expected: number) {
  const query = db.query<Entry, []>(`SELECT o.payload,c.* FROM _ts_oplog o JOIN col_events c ON o.doc_id=c.id WHERE o.kind='doc_insert'`);
  const seen = new Set<string>();
  for (const row of query.iterate()) {
    let text = row.payload;
    if (typeof text !== "string") {
      const bytes = Buffer.from(text);
      if (bytes.toString("utf8", 0, 4) !== "TSZ1") throw Error("Unrecognized operation encoding");
      const decoded = Bun.zstdDecompressSync(bytes.subarray(8));
      if (decoded.length !== bytes.readUInt32LE(4)) throw Error("Operation length mismatch");
      text = Buffer.from(decoded).toString("utf8");
    }
    const op = JSON.parse(text);
    if (seen.has(row.id) || op.id !== row.id || op.createdAt !== row._created_at || op.updatedAt !== row._updated_at ||
        !isDeepStrictEqual(op.data, { label: row.f_label, ...JSON.parse(row._extra) })) throw Error("Operation mismatch for " + row.id);
    seen.add(row.id);
  }
  if (seen.size !== expected) throw Error("Missing operations");
  return seen.size;
}
