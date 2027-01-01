import { Database } from "bun:sqlite";
import { existsSync, statSync } from "node:fs";

type Page = { name: string; pgsize: number; payload: number; unused: number };
type Log = { operations: number; compressed: number; storedPayloadBytes: number };

export function measureDatabase(path: string) {
  const db = new Database(path, { readonly: true });
  try {
    db.exec("PRAGMA query_only=ON; PRAGMA trusted_schema=OFF; BEGIN");
    const sizes = db.query<Page, []>("SELECT name,pgsize,payload,unused FROM dbstat WHERE aggregate=1").all();
    const sum = (pattern: RegExp, field: keyof Omit<Page, "name"> = "pgsize") =>
      sizes.reduce((n, r) => n + (pattern.test(r.name) ? r[field] : 0), 0);
    const log = db.query<Log, []>(`SELECT count(*) AS operations, COALESCE(sum(typeof(payload)='blob'),0) AS compressed,
      COALESCE(sum(length(CAST(payload AS BLOB))),0) AS storedPayloadBytes FROM _ts_oplog`).get();
    if (!log) throw Error("Missing replication totals.");
    const logBytes = sum(/^_ts_oplog$/);
    const logContent = sum(/^_ts_oplog$/, "payload");
    const records = sum(/^col_/, "payload");
    const databaseBytes = statSync(path).size;
    const walBytes = existsSync(path + "-wal") ? statSync(path + "-wal").size : 0;
    const totalBytes = databaseBytes + walBytes;
    const freeBytes = Number(db.query("SELECT page_size * freelist_count FROM pragma_page_size, pragma_freelist_count").values()[0]?.[0]);
    return {
      databaseBytes, walBytes, totalBytes, recordPayloadBytes: records,
      amplification: records ? totalBytes / records : null,
      collectionBytes: sum(/^col_/), replicationLogBytes: logBytes,
      replicationMetadataBytes: logContent - log.storedPayloadBytes,
      replicationPageOverheadBytes: logBytes - logContent,
      replicationIndexBytes: sum(/^(idx_ts_oplog_|sqlite_autoindex__ts_oplog_)/),
      versionBytes: sum(/^(_ts_doc_versions$|idx_ts_doc_versions_|sqlite_autoindex__ts_doc_versions_)/),
      searchBytes: sum(/^fts_/), secondaryIndexBytes: sum(/^(idx_(?!ts_oplog_|ts_doc_versions_)|uq_|ts_auto\.|sqlite_autoindex_col_)/),
      freeBytes, unusedWithinPages: sum(/./, "unused"), ...log,
    };
  } finally {
    db.close();
  }
}

if (import.meta.main) {
  const paths = Bun.argv.slice(2);
  if (!paths.length) throw Error("Provide local database copies and optional --backup=FILE arguments.");
  const copies = paths.filter(path => !path.startsWith("--backup=")).map(measureDatabase);
  const backupBytes = paths.filter(path => path.startsWith("--backup=")).reduce((n,path) => n + statSync(path.slice(9)).size, 0);
  const replicaBytes = copies.reduce((n, copy) => n + copy.totalBytes, 0);
  console.log(JSON.stringify({ copies, replicaBytes, backupBytes, totalBytes: replicaBytes + backupBytes }, null, 2));
}
