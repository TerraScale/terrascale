import { createHash } from "node:crypto";
import fs from "node:fs";
import path from "node:path";
import { DatabaseSync } from "node:sqlite";
import { regionOf } from "./fleet.ts";

export type Difference = { readonly database: string; readonly table: string; readonly server: string; readonly missing: number; readonly extra: number; readonly examples: readonly string[]; readonly columns: Readonly<Record<string, number>>; readonly changed: number };
export type Comparison = { readonly databases: number; readonly tables: number; readonly rows: number; readonly differences: readonly Difference[]; readonly absent: readonly string[]; readonly skipped: Readonly<Record<string, number>> };

const ownPerServer: Readonly<Record<string, string>> = {
  _ts_peer_cursors: "how far this server has read each other server",
  _ts_origin_watermarks: "how far this server has read each origin",
  _ts_queue_origins: "how far queue changes were read",
  _ts_queue_copied: "note of a full copy of a queue",
  _ts_local_consumers: "readers on this server",
  _ts_replication_backlogs: "what this server owes others",
  _ts_superseded_bookmarks: "bookmarks of this server",
  _ts_index_versions: "indexes built here",
  _ts_catalog_version: "counter of this server",
  _ts_delete_effects: "notes for 7 days on the server that deleted",
  file_peer_cursors: "how far files were read",
  file_peer_acks: "how far others have read files",
  file_reconcile_holds: "holds of this server",
  local_cache: "files kept near",
  catalog_meta: "settings of this server",
  sqlite_sequence: "counter of the file",
  sqlite_stat1: "statistics of the file",
  sqlite_stat4: "statistics of the file",
};

const ownColumns: Readonly<Record<string, readonly string[]>> = {
  _ts_oplog: ["seq", "created_at", "source_peer", "source_seq", "superseded"],
  file_oplog: ["seq", "created_at", "source_node", "source_seq"],
  _ts_jobs: ["seq"],
  _ts_meta: [],
  _ts_collections: ["created_at", "updated_at"],
  _ts_db_tombstones: ["deleted_at"],
};

const ownFiles = new Set(["_metrics.db"]);

const localMeta = /^(queue_lines_|log_life|log_read:|queue_oplog_compacted_through|oplog_|compacted|last_|local_|node|wal|instance|vacuum|size|stats|schema_version_applied)/;

export function openToRead(file: string): DatabaseSync {
  const db = new DatabaseSync(file, { readOnly: true });
  db.exec("PRAGMA busy_timeout = 10000");
  return db;
}

export function databaseFiles(dataDir: string): Map<string, string> {
  const files = new Map<string, string>();
  const walk = (dir: string): void => {
    for (const entry of fs.readdirSync(dir, { withFileTypes: true })) {
      const full = path.join(dir, entry.name);
      if (entry.isDirectory()) {
        if (!["replication", "containers", "backups", "cache", "strong"].includes(entry.name)) walk(full);
      } else if (/\.(db|sqlite)$/.test(entry.name) && !ownFiles.has(entry.name)) {
        files.set(entry.name.replace(/\.(db|sqlite)$/, ""), full);
      }
    }
  };
  walk(dataDir);
  return files;
}

const plain = (value: unknown): unknown => (value instanceof Uint8Array ? `#${createHash("sha256").update(value).digest("hex")}` : typeof value === "bigint" ? value.toString() : value);

type Row = { count: number; readonly sample: string; readonly columns: ReadonlyMap<string, unknown> };
type Table = Map<string, Row>;

function readTable(db: DatabaseSync, table: string): Table {
  const hidden = new Set(ownColumns[table] ?? []);
  const rows: Table = new Map();
  const statement = db.prepare(`SELECT * FROM "${table.replaceAll('"', '""')}"`);
  statement.setReadBigInts(true);
  for (const row of statement.iterate()) {
    const kept = Object.entries(row).filter(([column]) => !hidden.has(column)).sort(([a], [b]) => (a < b ? -1 : 1)).map(([column, value]) => [column, plain(value)]);
    if (table === "_ts_meta" && localMeta.test(String(row["key"]))) continue;
    const text = JSON.stringify(kept);
    const hash = createHash("sha256").update(text).digest("base64");
    const known = rows.get(hash);
    if (known === undefined) rows.set(hash, { count: 1, sample: text.slice(0, 420), columns: new Map(kept.map(([column, value]) => [String(column), typeof value === "string" && value.length > 200 ? createHash("sha256").update(value).digest("hex") : value])) });
    else known.count++;
  }
  return rows;
}

function tablesOf(db: DatabaseSync): string[] {
  const listed = db.prepare("SELECT name, sql FROM sqlite_master WHERE type = 'table' ORDER BY name").all() as { name: string; sql: string | null }[];
  const virtual = new Set(listed.filter((table) => /^CREATE VIRTUAL/i.test(table.sql ?? "")).map((table) => table.name));
  return listed.map((table) => table.name).filter((name) => !virtual.has(name) && !virtual.has(name.replace(/_[a-z]+$/, "")));
}

const primaryKey = (db: DatabaseSync, table: string): readonly string[] => {
  if (table === "_ts_oplog") return ["op_id"];
  return (db.prepare(`PRAGMA table_info("${table.replaceAll('"', '""')}")`).all() as { name: string; pk: number }[]).filter((column) => column.pk > 0).map((column) => column.name);
};

function pair(key: readonly string[], here: readonly Row[], there: readonly Row[]): { readonly columns: Record<string, number>; readonly changed: number } {
  const columns: Record<string, number> = {};
  if (key.length === 0) return { columns, changed: 0 };
  const idOf = (row: Row): string => JSON.stringify(key.map((column) => row.columns.get(column)));
  const others = new Map(there.map((row) => [idOf(row), row]));
  let changed = 0;
  for (const row of here) {
    const other = others.get(idOf(row));
    if (other === undefined) continue;
    changed++;
    for (const [column, value] of row.columns) if (other.columns.get(column) !== value) columns[column] = (columns[column] ?? 0) + 1;
  }
  return { columns, changed };
}

export type Expected = (database: string, region: string) => boolean;

export function compareServers(root: string, servers: readonly string[], expected: Expected, reference?: string): Comparison {
  const files = new Map(servers.map((server) => [server, databaseFiles(path.join(root, server))]));
  const keys = [...new Set([...files.values()].flatMap((found) => [...found.keys()]))].sort();
  const differences: Difference[] = [];
  const absent: string[] = [];
  const skipped: Record<string, number> = {};
  let [tables, rows, databases] = [0, 0, 0];
  for (const key of keys) {
    const holders = servers.filter((server) => files.get(server)?.has(key) === true);
    for (const server of servers) if (!holders.includes(server) && expected(key, regionOf(server))) absent.push(`${key} on ${server}`);
    for (const server of holders) if (!expected(key, regionOf(server))) absent.push(`${key} should not be on ${server}`);
    if (holders.length < 2) continue;
    databases++;
    const open = holders.map((server) => ({ server, db: openToRead(files.get(server)?.get(key) ?? "") })).map((each) => ({ ...each, names: new Set(tablesOf(each.db)) }));
    try {
      const lead = open.find((each) => each.server === reference) ?? open[0];
      if (lead === undefined) continue;
      const names = [...new Set(open.flatMap((each) => [...each.names]))].sort();
      for (const table of names) {
        if (table in ownPerServer) {
          skipped[table] = (skipped[table] ?? 0) + 1;
          continue;
        }
        tables++;
        const has = (each: { readonly names: ReadonlySet<string> }): boolean => each.names.has(table);
        const wanted: Table = has(lead) ? readTable(lead.db, table) : new Map();
        for (const { count } of wanted.values()) rows += count;
        for (const other of open) {
          if (other === lead) continue;
          const found: Table = has(other) ? readTable(other.db, table) : new Map();
          const examples: string[] = [];
          const [onlyHere, onlyThere]: [Row[], Row[]] = [[], []];
          let [missing, extra] = [0, 0];
          for (const [hash, { count, sample, columns }] of wanted) {
            const gap = count - (found.get(hash)?.count ?? 0);
            if (gap > 0) { missing += gap; onlyHere.push({ count, sample, columns }); if (examples.length < 2) examples.push(`- ${sample}`); }
          }
          for (const [hash, { count, sample, columns }] of found) {
            const gap = count - (wanted.get(hash)?.count ?? 0);
            if (gap > 0) { extra += gap; onlyThere.push({ count, sample, columns }); if (examples.length < 4) examples.push(`+ ${sample}`); }
          }
          if (missing + extra > 0) differences.push({ database: key, table, server: `${other.server} against ${lead.server}`, missing, extra, examples, ...pair(primaryKey(lead.db, table), onlyHere, onlyThere) });
        }
      }
    } finally {
      for (const { db } of open) db.close();
    }
  }
  return { databases, tables, rows, differences, absent, skipped };
}

export function summary(result: Comparison, examples = 2): string {
  const lines = [`${result.databases} databases on two or more servers, ${result.tables} tables, ${result.rows} rows compared; ${result.absent.length} wrong places; ${result.differences.length} tables differ`];
  for (const place of result.absent) lines.push(`  PLACE ${place}`);
  const grouped = new Map<string, { list: string[]; missing: number; extra: number; changed: number; columns: Record<string, number>; examples: readonly string[] }>();
  for (const each of result.differences) {
    const key = `${each.table} | ${each.server}`;
    const known = grouped.get(key) ?? { list: [], missing: 0, extra: 0, changed: 0, columns: {}, examples: each.examples };
    known.list.push(each.database.replace(/^p_[0-9A-Z]{26}_/, ""));
    known.missing += each.missing;
    known.extra += each.extra;
    known.changed += each.changed;
    for (const [column, count] of Object.entries(each.columns)) known.columns[column] = (known.columns[column] ?? 0) + count;
    grouped.set(key, known);
  }
  for (const [key, each] of grouped) {
    lines.push(`  DIFF ${key}: only there ${each.missing - each.changed}, only here ${each.extra - each.changed}, changed ${each.changed} ${JSON.stringify(each.columns)} in ${each.list.slice(0, 8).join(", ")}${each.list.length > 8 ? ` and ${each.list.length - 8} more` : ""}`);
    for (const example of each.examples.slice(0, examples)) lines.push(`       ${example.slice(0, 330)}`);
  }
  return lines.join("\n");
}
