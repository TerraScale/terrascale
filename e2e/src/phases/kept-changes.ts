import { randomBytes } from "node:crypto";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { DatabaseSync } from "node:sqlite";
import { zstdDecompressSync } from "node:zlib";
import { equal, obj, ok, str } from "../assert.ts";
import { ClusterNode } from "../cluster.ts";
import type { Context } from "../context.ts";
import { expectJson, expectStatus, HttpClient } from "../http.ts";
import type { Step } from "../runner.ts";
import { reservePorts, resolveDotnetRoot, resolveServerBinary, startLimitMs } from "../server.ts";

const names = ["gru-1", "gru-2", "gru-3"] as const;

type Name = (typeof names)[number];

const delay = (ms: number): Promise<void> => new Promise((resolve) => setTimeout(resolve, ms));

export async function keptChangesPhase(_ctx: Context, step: Step): Promise<void> {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), "terrascale-kept-changes-"));
  const nodes = new Map<Name, ClusterNode>();
  try {
    await runKeptChanges(root, nodes, step);
  } finally {
    await Promise.all([...nodes.values()].map((node) => node.stop()));
    fs.rmSync(root, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 });
  }
}

async function runKeptChanges(root: string, nodes: Map<Name, ClusterNode>, step: Step): Promise<void> {
  const { ports } = await reservePorts(names.length * 2);
  const objects = path.join(root, "objects");
  const listOf = (viewer: Name): string => path.join(root, `${viewer}-peers.json`);
  const setList = (viewer: Name, members: readonly Name[]): void => {
    const text = JSON.stringify(members.map((nodeId) => ({ nodeId, region: "gru", host: "127.0.0.1", internalHttpPort: ports[names.indexOf(nodeId) * 2 + 1] })));
    fs.writeFileSync(`${listOf(viewer)}.new`, text);
    fs.renameSync(`${listOf(viewer)}.new`, listOf(viewer));
  };
  const shared = {
    TS_MASTER_KEY: randomBytes(24).toString("hex"),
    TS_PEER_SECRET: randomBytes(24).toString("hex"),
    TS_INTERNAL_BIND: "127.0.0.1",
    TS_REPLICATION_INTERVAL_MS: "250",
    TS_OPLOG_COMPACTION_INTERVAL_SECONDS: "1",
    TS_OIDC_ISSUER: "http://kept-changes.test",
    TS_AUTH_RATE_LIMIT_PER_MINUTE: "6000",
    TS_TENANCY_AUTHORITY_NODE: "gru-1",
    TS_S3_LOCAL_DIR: objects,
  };
  for (const [i, name] of names.entries()) {
    setList(name, names);
    const dataDir = path.join(root, name);
    fs.mkdirSync(dataDir);
    const internalPort = ports[i * 2 + 1] ?? 0;
    nodes.set(name, new ClusterNode(resolveServerBinary(), resolveDotnetRoot(), {
      name, region: "gru", port: ports[i * 2] ?? 0, internalPort, dataDir,
      env: { ...shared, TS_PEERS_FILE: listOf(name), TS_INTERNAL_PORT: String(internalPort) },
    }));
  }
  const node = (name: Name): ClusterNode => {
    const found = nodes.get(name);
    ok(found !== undefined, name);
    return found;
  };
  const at = (name: Name): HttpClient => new HttpClient(node(name).url);
  const up = async (...which: readonly Name[]): Promise<void> => {
    which.forEach((name) => node(name).start());
    await Promise.all(which.map((name) => node(name).waitReady(startLimitMs)));
  };
  const stayers: readonly Name[] = ["gru-1", "gru-2"];
  const project = { id: "", token: "", base: "" };
  const items = (): string => `${project.base}/collections/items/documents`;
  const until = async (label: string, probe: () => boolean | Promise<boolean>): Promise<void> => {
    const deadline = Date.now() + 40_000;
    while (!(await probe())) {
      ok(Date.now() < deadline, label);
      await delay(100);
    }
  };
  const value = async (name: Name, id: string): Promise<string> => {
    const answer = await at(name).get(`${items()}/${id}`, { token: project.token });
    return answer.status === 200 ? String(obj(obj(answer.body, "document")["data"], "data")["v"]) : String(answer.status);
  };
  const put = async (id: string, v: string): Promise<void> => {
    expectJson(await at("gru-1").post(items(), { id, v }, { token: project.token }), 201, `insert ${id}`);
  };
  const change = async (round: number): Promise<void> => {
    for (let k = round * 5; k < round * 5 + 5; k++) {
      expectStatus(await at("gru-1").send("PATCH", `${items()}/d${k}`, { token: project.token, json: { v: "changed" } }), 200, `change d${k}`);
      expectStatus(await at("gru-1").delete(`${items()}/d${100 + k}`, { token: project.token }), 200, `delete d${100 + k}`);
      await put(`new${k}`, "new");
    }
  };
  const expected = (rounds: number): Readonly<Record<string, string>> => Object.fromEntries(
    Array.from({ length: rounds * 5 }, (_, k) => [[`d${k}`, "changed"], [`d${100 + k}`, "404"], [`new${k}`, "new"]] as const).flat(),
  );
  const values = async (name: Name, rounds: number): Promise<Readonly<Record<string, string>>> =>
    Object.fromEntries(await Promise.all(Object.keys(expected(rounds)).map(async (id) => [id, await value(name, id)] as const)));
  const withFile = <T>(name: Name, run: (db: DatabaseSync) => T, readOnly = true): T => {
    const [file] = fs.globSync(`**/p_${project.id}_main.db`, { cwd: node(name).spec.dataDir });
    ok(file !== undefined, `the file of main on ${name}`);
    const db = new DatabaseSync(path.join(node(name).spec.dataDir, file), { readOnly });
    try {
      return run(db);
    } finally {
      db.close();
    }
  };
  const count = (db: DatabaseSync, where: string): number => Number(db.prepare(`SELECT COUNT(*) AS n FROM _ts_oplog WHERE ${where}`).get()?.["n"]);

  await step("a backup of a server with peers keeps the change list", async () => {
    await up(...names);
    project.token = str(expectJson(await at("gru-1").post("/auth/register", { email: `kept-${randomBytes(4).toString("hex")}@example.com`, password: "correct-horse-battery-staple", name: "Kept" }), 201, "register")["token"], "token");
    project.id = str(expectJson(await at("gru-1").post("/projects", { name: "kept" }, { token: project.token }), 201, "create project")["id"], "project id");
    project.base = `/projects/${project.id}/databases/main`;
    expectJson(await at("gru-1").post(`/projects/${project.id}/databases`, { name: "main" }, { token: project.token }), 201, "create main");
    expectJson(await at("gru-1").post(`${project.base}/collections`, { name: "items", mode: "Schemaless" }, { token: project.token }), 201, "create items");
    for (let part = 0; part < 7; part++) {
      const documents = Array.from({ length: 100 }, (_, k) => ({ id: `d${part * 100 + k}`, v: "first" }));
      expectJson(await at("gru-1").post(`${project.base}/collections/items/bulk/insert`, { documents }, { token: project.token }), 201, "fill items");
    }
    for (const name of names) await until(`the documents reach ${name}`, async () => (await value(name, "d699")) === "first");
    const backup = expectJson(await at("gru-1").post(`${project.base}/backups`, {}, { token: project.token }), 201, "back up");
    const [stored] = fs.globSync(`**/${str(backup["objectKey"], "object key")}`, { cwd: objects });
    ok(stored !== undefined, "the stored backup");
    const copy = path.join(root, "backup.db");
    fs.writeFileSync(copy, zstdDecompressSync(fs.readFileSync(path.join(objects, stored))));
    const db = new DatabaseSync(copy, { readOnly: true });
    try {
      equal(count(db, "kind = 'doc_insert' AND collection = 'items'"), 700, "changes in the backup");
    } finally {
      db.close();
    }
  });

  await step("a server that left the list while it ran and comes back days later with an older disk gets every change and delete", async () => {
    const image = path.join(root, "image");
    await node("gru-3").stop();
    fs.cpSync(node("gru-3").spec.dataDir, image, { recursive: true });
    await up("gru-3");
    await change(0);
    await until("the first changes reach gru-3", async () => JSON.stringify(await values("gru-3", 1)) === JSON.stringify(expected(1)));
    stayers.forEach((name) => setList(name, stayers));
    await until("the others forget gru-3", () => stayers.every((name) => /Replication (drained departed|forgot) peer gru-3/.test(node(name).logs.dump())));
    await node("gru-3").stop();
    await change(1);
    for (const v of ["1", "2", "3"]) expectStatus(await at("gru-1").send("PATCH", `${items()}/d600`, { token: project.token, json: { v } }), 200, "overwrite d600");
    await until("the changes reach gru-2", async () => JSON.stringify(await values("gru-2", 2)) === JSON.stringify(expected(2)) && (await value("gru-2", "d600")) === "3");
    await Promise.all(stayers.map((name) => node(name).stop()));
    for (const name of stayers) {
      withFile(name, (db) => db.exec("UPDATE _ts_oplog SET created_at = strftime('%Y-%m-%dT%H:%M:', created_at, CASE seq % 2 WHEN 0 THEN '-10 hours' ELSE '-3 days' END) || substr(created_at, 18)"), false);
    }
    await up(...stayers);
    await put("today", "today");
    await until("today reaches gru-2", async () => (await value("gru-2", "today")) === "today");
    for (const name of stayers) {
      await until(`overwritten versions are removed on ${name}`, () => withFile(name, (db) => count(db, "doc_id = 'd600'")) <= 1);
    }
    await delay(5_000);
    for (const name of stayers) {
      equal(withFile(name, (db) => count(db, "kind = 'doc_delete' AND collection = 'items'")), 10, `deletes in the list of ${name}`);
      ok(withFile(name, (db) => count(db, "kind = 'doc_insert' AND collection = 'items'")) > 600, `documents in the list of ${name}`);
      ok(withFile(name, (db) => count(db, "kind = 'doc_insert' AND collection = 'items' AND created_at BETWEEN strftime('%Y-%m-%dT%H:%M:%fZ', 'now', '-23 hours') AND strftime('%Y-%m-%dT%H:%M:%fZ', 'now', '-7 hours')")) > 300, `documents between 7 and 23 hours old in the list of ${name}`);
    }
    fs.rmSync(node("gru-3").spec.dataDir, { recursive: true });
    fs.cpSync(image, node("gru-3").spec.dataDir, { recursive: true });
    stayers.forEach((name) => setList(name, names));
    await up("gru-3");
    let seen = await values("gru-3", 2);
    const deadline = Date.now() + 30_000;
    while (JSON.stringify(seen) !== JSON.stringify(expected(2)) && Date.now() < deadline) {
      await delay(250);
      seen = await values("gru-3", 2);
    }
    equal(seen, expected(2), "documents on gru-3");
    equal([await value("gru-3", "d600"), await value("gru-3", "today")], ["3", "today"], "the overwritten and the newest document on gru-3");
  });
}
