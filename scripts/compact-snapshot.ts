import { Database } from "bun:sqlite";
import { chmodSync, constants, copyFileSync, existsSync, linkSync, mkdtempSync, rmSync, statSync } from "node:fs";
import { dirname, join } from "node:path";

const [source, output] = Bun.argv.slice(2);
if (!source || !output || Bun.argv.length !== 4) throw new Error("Usage: bun scripts/compact-snapshot.ts CLOSED_SNAPSHOT NEW_FILE");

function requireStandalone(path: string) {
  if (["-wal", "-shm", "-journal"].some((suffix) => existsSync(path + suffix))) throw new Error("Use a closed, standalone snapshot and a fresh output path.");
}

function check(db: Database) {
  if (db.query("PRAGMA integrity_check(1)").values()[0]?.[0] !== "ok") throw new Error("Snapshot integrity check failed.");
}

function verifyRows(db: Database, table: string, key: string) {
  const columns = db.query<{ name: string }, []>(`PRAGMA main.table_info(${table})`).all();
  if (!columns.length) throw new Error("Missing snapshot table.");
  const differences = columns.map(({ name }) => {
    const quoted = '"' + name.replaceAll('"', '""') + '"';
    return `a.${quoted} IS NOT b.${quoted}`;
  });
  if (db.query(`SELECT 1 WHERE (SELECT count(*) FROM main.${table}) != (SELECT count(*) FROM packed.${table})`).get() ||
      db.query(`SELECT 1 FROM main.${table} a LEFT JOIN packed.${table} b ON ${key} WHERE ${differences.join(" OR ")} LIMIT 1`).get()) {
    throw new Error("Snapshot rows changed during compaction.");
  }
}

function compact(path: string) {
  const db = new Database(path, { readwrite: true });
  try {
    db.exec("PRAGMA journal_mode=DELETE; PRAGMA trusted_schema=OFF;");
    check(db);
    if (db.query("PRAGMA user_version").values()[0]?.[0] !== 2 ||
        !db.query("SELECT 1 FROM _ts_meta WHERE key='fts_rowid_linked' AND value='1'").get()) throw new Error("Unsupported snapshot version.");
    const names = db.query<{ name: string }, []>("SELECT name FROM _ts_collections").all();
    db.transaction(() => {
      for (const { name } of names) {
        if (!/^[a-z][a-z0-9_]{0,62}$/.test(name)) throw new Error("Invalid collection name.");
        const table = "fts_" + name;
        const sql = db.query("SELECT sql FROM sqlite_schema WHERE name=? AND type='table'").values(table)[0]?.[0];
        if (typeof sql !== "string") throw new Error("Missing search index.");
        db.exec(`INSERT INTO ${table}(${table}) VALUES('integrity-check')`);
        if (sql.includes("contentless_delete=1")) continue;
        if (!sql.endsWith("fts5(doc_id UNINDEXED, content)")) throw new Error("Unsupported search index.");
        if (db.query(`SELECT 1 FROM ${table} f LEFT JOIN col_${name} d ON d.rowid=f.rowid WHERE d.id IS NOT f.doc_id OR f.content IS NULL LIMIT 1`).get()) throw new Error("Search index is out of sync.");
        db.exec(`
          CREATE VIRTUAL TABLE _ts_compact_fts USING fts5(doc_id UNINDEXED, content, content='', contentless_delete=1);
          INSERT INTO _ts_compact_fts(rowid, doc_id, content) SELECT rowid, doc_id, content FROM ${table};
          DROP TABLE ${table};
          ALTER TABLE _ts_compact_fts RENAME TO ${table};
        `);
      }
      if (db.query("SELECT 1 FROM pragma_table_list WHERE name='_ts_doc_versions' AND wr=0").get()) {
        db.exec(`
          CREATE TABLE _ts_compact_versions (
            collection TEXT NOT NULL, doc_id TEXT NOT NULL, hlc INTEGER NOT NULL,
            origin_node TEXT NOT NULL, deleted INTEGER NOT NULL DEFAULT 0,
            PRIMARY KEY (collection, doc_id)
          ) WITHOUT ROWID;
          INSERT INTO _ts_compact_versions SELECT * FROM _ts_doc_versions;
          DROP TABLE _ts_doc_versions;
          ALTER TABLE _ts_compact_versions RENAME TO _ts_doc_versions;
        `);
      }
      db.exec("DROP INDEX idx_ts_oplog_collection_seq; CREATE INDEX idx_ts_oplog_collection_seq ON _ts_oplog(collection);");
    })();
    db.exec("VACUUM");
    check(db);
    for (const { name } of names) db.exec(`INSERT INTO fts_${name}(fts_${name}) VALUES('integrity-check')`);
    return names;
  } finally {
    db.close();
  }
}

requireStandalone(source);
requireStandalone(output);
if (existsSync(output)) throw new Error("Output already exists.");
const dir = mkdtempSync(join(dirname(output), ".compact-"));
try {
  const path = join(dir, "copy");
  copyFileSync(source, path, constants.COPYFILE_EXCL | constants.COPYFILE_FICLONE);
  chmodSync(path, 0o600);
  requireStandalone(source);
  const names = compact(path);
  const original = new Database(source, { readonly: true });
  try {
    original.run("ATTACH DATABASE ? AS packed", [path]);
    for (const { name } of names) {
      verifyRows(original, "col_" + name, "a.rowid=b.rowid");
      if (original.query(`SELECT 1 WHERE (SELECT count(*) FROM main.fts_${name}) != (SELECT count(*) FROM packed.fts_${name})`).get()) {
        throw new Error("Search index size changed during compaction.");
      }
    }
    verifyRows(original, "_ts_doc_versions", "a.collection=b.collection AND a.doc_id=b.doc_id");
    verifyRows(original, "_ts_oplog", "a.seq=b.seq");
  } finally {
    original.close();
  }
  requireStandalone(path);
  requireStandalone(output);
  linkSync(path, output);
  console.log({ originalBytes: statSync(source).size, compactBytes: statSync(output).size });
} finally {
  rmSync(dir, { recursive: true, force: true });
}
