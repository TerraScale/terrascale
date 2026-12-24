import { randomBytes } from "node:crypto";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { DatabaseSync } from "node:sqlite";
import { equal, num, ok, str } from "../assert.ts";
import { ClusterNode } from "../cluster.ts";
import type { Context } from "../context.ts";
import { expectJson, HttpClient } from "../http.ts";
import type { Step } from "../runner.ts";
import { reservePorts, resolveDotnetRoot, resolveServerBinary, startLimitMs } from "../server.ts";

const versions = 40_000;
const collection = "usage_requests";
const rows = ["hot_row", "late_row"];

const delay = (ms: number): Promise<void> => new Promise((resolve) => setTimeout(resolve, ms));

function withSystem<T>(file: string, use: (db: DatabaseSync) => T): T {
  const db = new DatabaseSync(file);
  try {
    db.exec("PRAGMA busy_timeout = 5000");
    return use(db);
  } finally {
    db.close();
  }
}

const countVersions = (file: string): number =>
  withSystem(file, (db) => num(db.prepare("SELECT COUNT(*) AS n FROM _ts_oplog WHERE collection = ? AND doc_id IN (?, ?)").get(collection, ...rows)?.["n"], "versions"));

function fillVersions(file: string): void {
  withSystem(file, (db) => {
    const first = BigInt(Date.now() - 86_400_000) << 16n;
    const at = new Date(Date.now() - 86_400_000).toISOString();
    const insert = db.prepare("INSERT INTO _ts_oplog (op_id, origin_node, hlc, kind, collection, doc_id, payload, created_at, superseded) VALUES (?, 'gru-1', ?, 'doc_upsert', ?, ?, ?, ?, ?)");
    db.exec("BEGIN IMMEDIATE");
    for (const [index, row] of rows.entries()) {
      for (let i = 0; i < versions; i++) {
        const arrivedLate = row === "late_row" && i < versions - 1;
        insert.run(`${row}_${i}`, first + BigInt(index * versions + i), collection, row, JSON.stringify({ id: row, data: { requests: i } }), at, arrivedLate ? 1 : 0);
      }
    }
    db.exec("COMMIT");
  });
}

export async function hotRowsPhase(_ctx: Context, step: Step): Promise<void> {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), "terrascale-hot-rows-"));
  const [port, internalPort] = (await reservePorts(2)).ports;
  ok(port !== undefined && internalPort !== undefined, "two reserved ports");
  const dataDir = path.join(root, "data");
  fs.mkdirSync(dataDir);
  const node = new ClusterNode(resolveServerBinary(), resolveDotnetRoot(), {
    name: "gru-1", region: "gru", port, internalPort, dataDir,
    env: {
      TS_MASTER_KEY: randomBytes(24).toString("hex"), TS_PEER_SECRET: randomBytes(24).toString("hex"),
      TS_INTERNAL_PORT: String(internalPort), TS_INTERNAL_BIND: "127.0.0.1", TS_PLATFORM_SPLIT: "true",
      TS_OPLOG_RETENTION_SECONDS: "1", TS_OPLOG_COMPACTION_INTERVAL_SECONDS: "1",
    },
  });
  const http = new HttpClient(node.url);
  const system = path.join(dataDir, "dbs", "_system.db");
  const stopCleanly = async (): Promise<void> => {
    process.kill(num(node.pid, "server pid"), "SIGTERM");
    equal((await node.waitExit(20_000))?.code, 0, "the server stops cleanly");
  };
  try {
    await step("rows written many thousands of times are compacted while the server works, also when old versions arrived late, and do not slow a restart", async () => {
      node.start();
      await node.waitReady(startLimitMs);
      const registered = expectJson(await http.post("/auth/register", { email: "hot@example.com", password: "correct-horse-battery-staple", name: "Hot" }), 201, "register");
      const token = str(registered["token"], "token");
      await stopCleanly();
      fillVersions(system);
      equal(countVersions(system), versions * rows.length, "versions before the start");
      node.start();
      await node.waitReady(startLimitMs);
      const deadline = Date.now() + 45_000;
      while (countVersions(system) > rows.length) {
        ok(Date.now() < deadline, `${countVersions(system)} of ${versions * rows.length} versions are left after 45 s`);
        expectJson(await http.get("/auth/me", { token }), 200, "the server answers during compaction");
        await delay(250);
      }
      await stopCleanly();
      const wal = `${system}-wal`;
      ok(!fs.existsSync(wal) || fs.statSync(wal).size === 0, "the write-ahead log is empty after a stop");
      node.start();
      await node.waitReady(startLimitMs);
    });
  } finally {
    await node.stop();
    fs.rmSync(root, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 });
  }
}
