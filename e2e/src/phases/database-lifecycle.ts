import { randomBytes } from "node:crypto";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { DatabaseSync } from "node:sqlite";
import { arr, equal, obj, ok, str } from "../assert.ts";
import { ClusterNode } from "../cluster.ts";
import type { Context } from "../context.ts";
import { expectJson, expectStatus, HttpClient, type HttpResponse } from "../http.ts";
import type { Step } from "../runner.ts";
import { reservePorts, resolveDotnetRoot, resolveServerBinary, serverLimits, startLimitMs } from "../server.ts";
import { upgradeToPro } from "./files-billing.ts";

const places = [["gru-1", "gru"], ["gru-2", "gru"], ["fra-1", "fra"]] as const;
const workers = 4;
const rounds = 6;
const collections = 3;

const delay = (ms: number): Promise<void> => new Promise((resolve) => setTimeout(resolve, ms));

async function eventually(label: string, timeoutMs: number, probe: () => string | undefined | Promise<string | undefined>, meanwhile: () => Promise<void> = () => delay(200)): Promise<void> {
  const deadline = Date.now() + timeoutMs;
  let last = await probe();
  while (last !== undefined) {
    ok(Date.now() < deadline, `${label}: ${last}`);
    await meanwhile();
    last = await probe();
  }
}

const filesOf = (node: ClusterNode, part: string): string[] =>
  fs.readdirSync(path.join(node.spec.dataDir, "dbs"), { recursive: true, encoding: "utf8" }).filter((file) => path.basename(file).includes(part));

function countInSystem(node: ClusterNode, sql: string): number {
  const db = new DatabaseSync(path.join(node.spec.dataDir, "dbs", "_system.db"), { readOnly: true });
  try {
    return Number(db.prepare(sql).get()?.["n"]);
  } finally {
    db.close();
  }
}

export async function databaseLifecyclePhase(_ctx: Context, step: Step): Promise<void> {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), "terrascale-database-lifecycle-"));
  const nodes: ClusterNode[] = [];
  try {
    await runDatabaseLifecycle(root, nodes, step);
  } finally {
    await Promise.all(nodes.map((node) => node.stop()));
    fs.rmSync(root, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 });
  }
}

async function runDatabaseLifecycle(root: string, nodes: ClusterNode[], step: Step): Promise<void> {
  const { ports } = await reservePorts(places.length * 2);
  const port = (index: number): number => {
    const found = ports[index];
    ok(found !== undefined, `reserved port ${index}`);
    return found;
  };
  const peersFile = path.join(root, "peers.json");
  fs.writeFileSync(peersFile, JSON.stringify(places.map(([nodeId, region], i) => ({ nodeId, region, host: "127.0.0.1", internalHttpPort: port(i * 2 + 1) }))));
  const shared = {
    TS_MASTER_KEY: randomBytes(24).toString("hex"),
    TS_PEER_SECRET: randomBytes(24).toString("hex"),
    TS_INTERNAL_BIND: "127.0.0.1",
    TS_PEERS_FILE: peersFile,
    TS_OIDC_ISSUER: "http://database-lifecycle.test",
    TS_AUTH_RATE_LIMIT_PER_MINUTE: "6000",
    TS_TENANCY_AUTHORITY_NODE: "gru-1",
    TS_STRIPE_WEBHOOK_SECRET: serverLimits.stripeWebhookSecret,
    TS_STRIPE_PRICE_PRO: serverLimits.stripeProPriceId,
    TS_OPLOG_RETENTION_SECONDS: "1",
    TS_OPLOG_PEER_HOLD_BOUND_SECONDS: "8",
    TS_OPLOG_COMPACTION_INTERVAL_SECONDS: "1",
    TS_DELETED_DATABASE_RETENTION_SECONDS: "1",
  };
  places.forEach(([name, region], i) => {
    const dataDir = path.join(root, name);
    fs.mkdirSync(dataDir, { recursive: true });
    nodes.push(new ClusterNode(resolveServerBinary(), resolveDotnetRoot(), { name, region, port: port(i * 2), internalPort: port(i * 2 + 1), dataDir, env: { ...shared, TS_INTERNAL_PORT: String(port(i * 2 + 1)) } }));
  });
  const http = nodes.map((node) => new HttpClient(node.url));
  const at = (index: number): HttpClient => {
    const found = http[index % http.length];
    ok(found !== undefined, "a server to call");
    return found;
  };
  const node = (index: number): ClusterNode => {
    const found = nodes[index];
    ok(found !== undefined, `node ${index}`);
    return found;
  };

  let token = "";
  let project = "";
  let base = "";
  await step("boot three servers in two regions", async () => {
    nodes.forEach((each) => each.start());
    await Promise.all(nodes.map((each) => each.waitReady(startLimitMs)));
    const registered = expectJson(await at(0).post("/auth/register", { email: `life-${randomBytes(4).toString("hex")}@example.com`, password: "correct-horse-battery-staple", name: "Life" }), 201, "register");
    const session = str(registered["token"], "session");
    await upgradeToPro(at(0), str(obj(registered["user"], "user")["id"], "user id"));
    project = str(expectJson(await at(0).post("/projects", { name: "life" }, { token: session }), 201, "create project")["id"], "project id");
    const key = expectJson(await at(0).post(`/projects/${project}/keys`, { name: "life", scopes: ["read", "write", "admin"] }, { token: session }), 201, "create key");
    token = str(key["secret"], "api key");
    base = `/projects/${project}/databases`;
    for (const each of http) {
      const deadline = Date.now() + 60_000;
      for (let seen = await each.get(base, { token }); seen.status !== 200; seen = await each.get(base, { token })) {
        ok(Date.now() < deadline, `key reaches ${each.baseUrl}: ${seen.status} ${seen.text}`);
        await delay(100);
      }
    }
  });

  const deletes: number[] = [];
  const remove = async (client: HttpClient, url: string, label: string): Promise<void> => {
    const started = performance.now();
    expectStatus(await client.delete(url, { token }), 200, label);
    deletes.push(performance.now() - started);
  };

  await step("a database and its collections work on every server right after the answer, also for delete", async () => {
    await Promise.all(Array.from({ length: workers }, async (_, worker) => {
      for (let round = 0; round < rounds; round++) {
        const name = `t${worker}_${round}`;
        const first = worker + round;
        const url = round % 2 === 0 ? `${base}/${name}` : `/databases/${name}`;
        const regions = round % 3 === 0 ? ["gru"] : ["gru", "fra"];
        expectJson(await at(regions.length === 1 ? first % 2 : first).post(base, { name, regions }, { token }), 201, `create ${name}`);
        if (round === rounds - 1) {
          await remove(at(first + 1), url, `delete ${name} at once elsewhere`);
          continue;
        }
        for (let c = 0; c < collections; c++) {
          expectJson(await at(first + c + 1).post(`${url}/collections`, { name: `c${c}`, mode: "Schemaless" }, { token }), 201, `create ${name}.c${c}`);
          expectJson(await at(first + c + 2).post(`${url}/collections/c${c}/documents`, { n: c }, { token }), 201, `insert into ${name}.c${c}`);
          expectJson(await at(first + c + 3).get(`${url}/collections/c${c}`, { token }), 200, `read ${name}.c${c}`);
        }
        const fresh = `late${round}`;
        expectJson(await at(first).post(`${url}/collections`, { name: fresh, mode: "Schemaless" }, { token }), 201, `create ${name}.${fresh}`);
        expectJson(await at(first + 1).post(`${url}/transactions`, { operations: [{ op: "Create", collection: fresh, data: { a: 1 } }, { op: "Create", collection: "c0", data: { a: 2 } }] }, { token }), 200, `transaction in ${name}`);
        expectJson(await at(first).post(`${url}/collections`, { name: "parent", mode: "Schema", fields: [{ name: "title", type: "Text" }] }, { token }), 201, `create ${name}.parent`);
        const child = (called: string) => ({ name: called, mode: "Schema", fields: [{ name: "parent_id", type: "Ref", refCollection: "parent" }] });
        expectJson(await at(first + 1).post(`${url}/collections`, child("child"), { token }), 201, `create ${name}.child elsewhere`);
        expectJson(await at(first).post(`${url}/collections`, { name: "other", mode: "Schemaless" }, { token }), 201, `create ${name}.other`);
        expectJson(await at(first + 2).post(`${url}/collections/bulk/create`, { collections: [{ ...child("many"), fields: [{ name: "other_id", type: "Ref", refCollection: "other" }] }, { name: "last", mode: "Schemaless" }] }, { token }), 201, `bulk create in ${name} elsewhere`);
        await remove(at(first + 2), url, `delete ${name}`);
      }
    }));
  });

  await step("a delete answers in well under half a second", async () => {
    deletes.sort((a, b) => a - b);
    const median = deletes[deletes.length >> 1] ?? Number.POSITIVE_INFINITY;
    ok(median < 500, `median delete took ${median.toFixed(0)} ms (slowest ${deletes.at(-1)?.toFixed(0)} ms)`);
  });

  await step("what does not exist is 404 on every server", async () => {
    expectJson(await at(0).post(base, { name: "real", regions: ["gru", "fra"] }, { token }), 201, "create real");
    for (const each of http) {
      const missing: HttpResponse = await each.get(`${base}/never`, { token });
      equal(expectJson(missing, 404, "unknown database")["code"], "database_not_found", "unknown database code");
      equal(expectJson(await each.get(`${base}/real/collections/never`, { token }), 404, "unknown collection")["code"], "collection_not_found", "unknown collection code");
    }
  });

  await step("a server whose disk is slow answers for a new database instead of refusing it", async () => {
    const ledger = new DatabaseSync(path.join(node(1).spec.dataDir, "replication", "unfinished-copies.db"));
    const patient = { token, timeoutMs: 60_000 };
    const slowDown = async (): Promise<void> => {
      await eventually("the list of unfinished copies of gru-2 is free", 60_000, () => {
        try {
          ledger.exec("BEGIN IMMEDIATE");
          return undefined;
        } catch (error) {
          return String(error);
        }
      });
    };
    try {
      ledger.exec("PRAGMA busy_timeout = 1000");
      for (const [kind, entries] of [["blank", 0], ["small", 6]] as const) {
        let answered = false;
        for (let round = 0; round < 3 && !answered; round++) {
          const name = `${kind}${round}`;
          const url = `${base}/${name}`;
          await slowDown();
          expectJson(await at(0).post(base, { name, regions: ["gru", "fra"] }, patient), 201, `create ${name}`);
          if (entries > 0) {
            expectJson(await at(0).post(`${url}/collections`, { name: "c", mode: "Schemaless" }, patient), 201, `create c in ${name}`);
          }
          for (let i = 0; i < entries; i++) {
            expectJson(await at(0).post(`${url}/collections/c/documents`, { id: `d${i}` }, patient), 201, `insert ${i} into ${name}`);
          }
          const release = setTimeout(() => ledger.exec("ROLLBACK"), 3_400);
          const first = await at(1).get(`${url}/collections`, patient);
          answered = first.status === 200;
          if (answered) {
            equal(arr(expectJson(first, 200, `collections of ${name}`)["items"], "items").length, entries > 0 ? 1 : 0, `collections of ${name}`);
            for (let i = 0; i < entries; i++) {
              expectJson(await at(1).get(`${url}/collections/c/documents/d${i}`, patient), 200, `document ${i} of ${name} on gru-2`);
            }
          } else {
            equal(expectJson(first, 503, `collections of ${name}`)["code"], "replication_catching_up", `refusal of ${name}`);
          }
          clearTimeout(release);
          if (ledger.isTransaction) {
            ledger.exec("ROLLBACK");
          }
          expectStatus(await at(0).delete(url, patient), 200, `delete ${name}`);
        }
        ok(answered, `gru-2 refused every new ${kind} database while its disk was slow`);
      }
    } finally {
      if (ledger.isTransaction) {
        ledger.exec("ROLLBACK");
      }
      ledger.close();
    }
  });

  await step("a name created again at once starts empty", async () => {
    for (let round = 0; round < 3; round++) {
      const url = `${base}/again`;
      expectJson(await at(0).post(base, { name: "again", regions: ["gru", "fra"] }, { token }), 201, `create again ${round}`);
      equal(arr(expectJson(await at(0).get(`${url}/collections`, { token }), 200, "list collections")["items"], "items").length, 0, `collections of round ${round}`);
      expectJson(await at(0).post(`${url}/collections`, { name: "c", mode: "Schemaless" }, { token }), 201, "create c");
      expectJson(await at(0).post(`${url}/collections/c/documents`, { round }, { token }), 201, "insert");
      expectStatus(await at(0).delete(url, { token }), 200, "delete again");
    }
  });

  await step("a database that others ask for during its delete does not come back on any server", async () => {
    for (let round = 0; round < 6; round++) {
      await Promise.all(Array.from({ length: 8 }, async (_, i) => {
        const url = `${base}/asked${round}_${i}`;
        expectJson(await at(0).post(base, { name: `asked${round}_${i}`, regions: ["gru", "fra"] }, { token }), 201, `create ${url}`);
        expectJson(await at(0).post(`${url}/collections`, { name: "c", mode: "Schemaless" }, { token }), 201, `create c in ${url}`);
        const asking = Array.from({ length: 8 }, async (_, turn) => {
          await delay(turn * 3);
          await at(1).get(`${url}/collections`, { token });
          await at(2).get(`${url}/collections`, { token });
        });
        expectStatus(await at(0).delete(url, { token }), 200, `delete ${url}`);
        await Promise.all(asking);
      }));
    }
    for (const each of nodes) {
      await eventually(`files on ${each.spec.name}`, 20_000, () => filesOf(each, `${project}_asked`).join(", ") || undefined);
    }
  });

  await step("a server that knows a delete before the record is gone does not make the database again for a reader, and serves the name once it is made again", async () => {
    const knows = async (index: number, from: string, mark: object, hlc: bigint): Promise<void> => {
      const internal = new HttpClient(str(node(index).internalUrl, `${node(index).spec.name} internal`));
      const headers = { "x-terrascale-peer-secret": shared.TS_PEER_SECRET, "x-terrascale-peer-node": from };
      const body = JSON.stringify({ sourceNode: from, databaseKey: "_system", entries: [mark], restoreEpoch: 0 }).replace('"hlc":0', `"hlc":${hlc}`);
      const answer = expectJson(await internal.send("POST", "/internal/replication/push", { headers, body, contentType: "application/json" }), 200, `the early delete on ${node(index).spec.name}`);
      equal(Number(answer["applied"]) + Number(answer["duplicates"]), 1, `the early delete is known on ${node(index).spec.name}`);
    };
    for (let round = 0; round < 3; round++) {
      const name = `marked${round}`;
      const url = `${base}/${name}`;
      const reachesEach = async (collection: string): Promise<void> => {
        for (const [index, each] of nodes.entries()) {
          await eventually(`${name}.${collection} on ${each.spec.name}`, 20_000, async () => {
            const { status } = await at(index).get(`${url}/collections/${collection}`, { token });
            return status === 200 ? undefined : `status ${status}`;
          }, () => delay(20));
        }
      };
      const recordId = str(expectJson(await at(0).post(base, { name, regions: ["gru", "fra"] }, { token }), 201, `create ${name}`)["id"], "record id");
      expectJson(await at(0).post(`${url}/collections`, { name: "before", mode: "Schemaless" }, { token }), 201, `first collection of ${name}`);
      await reachesEach("before");
      await delay(20);
      const mark = {
        seq: 1,
        opId: `marked-${randomBytes(12).toString("hex")}`,
        originNode: "gone-1",
        hlc: 0,
        kind: "db_delete",
        collection: "ts_databases",
        docId: null,
        payload: JSON.stringify({ databaseKey: `p_${project}_${name}`, recordId }),
        createdAt: new Date().toISOString(),
      };
      const hlc = BigInt(Date.now()) << 16n;
      await knows(1, "gru-1", mark, hlc);
      await eventually(`files of ${name} on gru-2`, 20_000, () => filesOf(node(1), `${project}_${name}`).join(", ") || undefined);
      for (let turn = 0; turn < 20; turn++) {
        await at(1).get(`${url}/collections`, { token });
        equal(filesOf(node(1), `${project}_${name}`), [], `files of ${name} on gru-2 after reader ${turn}`);
      }
      for (const index of [0, 2]) {
        await knows(index, "gru-2", mark, hlc);
        await eventually(`the early delete of ${name} settled on ${node(index).spec.name}`, 20_000, () => (countInSystem(node(index), `SELECT COUNT(*) AS n FROM _ts_pending_db_deletes WHERE database_key = 'p_${project}_${name}'`) === 0 ? undefined : "pending"), () => delay(20));
      }
      expectStatus(await at(0).delete(url, { token }), 200, `delete ${name}`);
      await eventually(`${name} made again`, 20_000, async () => {
        const { status } = await at(0).post(base, { name, regions: ["gru", "fra"] }, { token });
        return status === 201 ? undefined : `status ${status}`;
      });
      expectJson(await at(0).post(`${url}/collections`, { name: "after", mode: "Schemaless" }, { token }), 201, `new collection of ${name}`);
      await reachesEach("after");
      expectStatus(await at(0).delete(url, { token }), 200, `delete ${name} again`);
    }
    for (const each of nodes) {
      await eventually(`files on ${each.spec.name}`, 20_000, () => filesOf(each, `${project}_marked`).join(", ") || undefined);
    }
  });

  await step("servers go on copying databases whose name two of them gave away at once, also after one delete", async () => {
    const names = Array.from({ length: 20 }, (_, i) => `twin${i}`);
    const twins: string[] = [];
    for (const name of names) {
      const made = await Promise.all([at(0), at(1)].map((client) => client.post(base, { name, regions: ["gru", "fra"] }, { token })));
      if (made.every(({ status }) => status === 201)) {
        twins.push(name);
      }
    }
    ok(twins.length > 0, "two servers gave away the same name at least once");
    await delay(2_000);
    for (const name of twins) {
      expectStatus(await at(0).delete(`${base}/${name}`, { token }), 200, `delete ${name}`);
    }
    await delay(3_000);
    const written: string[] = [];
    for (const name of twins) {
      const url = `${base}/${name}`;
      if ((await at(1).get(url, { token })).status !== 200) {
        continue;
      }
      await eventually(`a collection in ${name}`, 20_000, async () => {
        const { status } = await at(1).post(`${url}/collections`, { name: "c", mode: "Schemaless" }, { token });
        return status === 201 || status === 409 ? undefined : `status ${status}`;
      });
      expectJson(await at(1).post(`${url}/collections/c/documents`, { id: "new" }, { token }), 201, `write into ${name} on gru-2`);
      written.push(name);
    }
    if (written.length > 0) {
      await eventually(`a write into one of ${written.length} databases on gru-1`, 20_000, async () => {
        const answers = await Promise.all(written.map((name) => at(0).get(`${base}/${name}/collections/c/documents/new`, { token })));
        return answers.some(({ status }) => status === 200) ? undefined : "none arrived";
      });
    }
    for (const name of names) {
      await eventually(`${name} gone`, 20_000, async () => {
        const { status } = await at(0).delete(`${base}/${name}`, { token });
        return status === 404 ? undefined : `status ${status}`;
      });
    }
  });

  await step("the first collection of a new database that others ask for reaches every server", async () => {
    const made: string[] = [];
    for (let round = 0; round < 12; round++) {
      await Promise.all(Array.from({ length: 8 }, async (_, i) => {
        const name = `early${round}_${i}`;
        const url = `${base}/${name}`;
        const maker = i % nodes.length;
        let asking = true;
        const askers = nodes.map(async (_, asked) => {
          while (asking) {
            await at(asked).get(`${url}/collections`, { token });
            await delay(2);
          }
        });
        try {
          expectJson(await at(maker).post(base, { name, regions: ["gru", "fra"] }, { token }), 201, `create ${name}`);
          await eventually(`the first collection of ${name}`, 20_000, async () => {
            const { status } = await at(maker).post(`${url}/collections`, { name: "c", mode: "Schemaless" }, { token });
            return status === 201 || status === 409 ? undefined : `status ${status}`;
          });
          await delay(60);
        } finally {
          asking = false;
          await Promise.all(askers);
        }
        made.push(name);
      }));
    }
    for (const [index, each] of nodes.entries()) {
      await eventually(`first collections on ${each.spec.name}`, 20_000, async () => {
        const missing: string[] = [];
        for (const name of made) {
          if ((await at(index).get(`${base}/${name}/collections/c`, { token })).status !== 200) {
            missing.push(name);
          }
        }
        return missing.join(", ") || undefined;
      });
    }
    await Promise.all(Array.from({ length: 8 }, async () => {
      for (let name = made.pop(); name !== undefined; name = made.pop()) {
        expectStatus(await at(0).delete(`${base}/${name}`, { token }), 200, `delete ${name}`);
      }
    }));
  });

  await step("a name made again on another server right after its delete holds nothing of the old database", async () => {
    const made: string[] = [];
    for (let round = 0; round < 10; round++) {
      await Promise.all(Array.from({ length: 4 }, async (_, i) => {
        const name = `anew${round}_${i}`;
        const url = `${base}/${name}`;
        const maker = 1 + (i % 2);
        expectJson(await at(0).post(base, { name, regions: ["gru", "fra"] }, { token }), 201, `create ${name}`);
        expectJson(await at(0).post(`${url}/collections`, { name: "before", mode: "Schemaless" }, { token }), 201, `first collection of ${name}`);
        for (const [index, each] of nodes.entries()) {
          await eventually(`${name} on ${each.spec.name}`, 20_000, async () => {
            const { status } = await at(index).get(`${url}/collections/before`, { token });
            return status === 200 ? undefined : `status ${status}`;
          }, () => delay(20));
        }
        const deleted = at(0).delete(url, { token });
        await eventually(`${name} made again`, 20_000, async () => {
          const { status } = await at(maker).post(base, { name, regions: ["gru", "fra"] }, { token });
          return status === 201 ? undefined : `status ${status}`;
        }, () => delay(1));
        await eventually(`the new collection of ${name}`, 20_000, async () => {
          const { status } = await at(maker).post(`${url}/collections`, { name: "after", mode: "Schemaless" }, { token });
          return status === 201 || status === 409 ? undefined : `status ${status}`;
        }, () => delay(5));
        expectStatus(await deleted, 200, `delete ${name}`);
        made.push(name);
      }));
    }
    for (const [index, each] of nodes.entries()) {
      await eventually(`databases made again on ${each.spec.name}`, 20_000, async () => {
        const wrong: string[] = [];
        for (const name of made) {
          const before = (await at(index).get(`${base}/${name}/collections/before`, { token })).status;
          const after = (await at(index).get(`${base}/${name}/collections/after`, { token })).status;
          if (before !== 404 || after !== 200) {
            wrong.push(`${name} (old ${before}, new ${after})`);
          }
        }
        return wrong.join(", ") || undefined;
      });
    }
    await Promise.all(made.map(async (name) => expectStatus(await at(0).delete(`${base}/${name}`, { token }), 200, `delete ${name}`)));
  });

  await step("an old delete that comes back to the server that made and forgot it leaves the database that was made again", async () => {
    const internal = new HttpClient(str(node(0).internalUrl, "gru-1 internal"));
    const headers = { "x-terrascale-peer-secret": shared.TS_PEER_SECRET, "x-terrascale-peer-node": "gru-2" };
    const url = `${base}/back`;
    const key = `p_${project}_back`;
    const make = async (collection: string): Promise<void> => {
      expectJson(await at(0).post(base, { name: "back", regions: ["gru", "fra"] }, { token }), 201, "create back");
      expectJson(await at(0).post(`${url}/collections`, { name: collection, mode: "Schemaless" }, { token }), 201, `create ${collection} in back`);
    };
    await make("before");
    expectStatus(await at(0).delete(url, { token }), 200, "delete back");
    const since = countInSystem(node(0), `SELECT COALESCE(MAX(seq), 1) - 1 AS n FROM _ts_oplog WHERE kind = 'db_delete' AND payload LIKE '%${key}%'`);
    const log = await internal.get(`/internal/replication/pull?db=_system&since=${since}&limit=1000`, { headers });
    expectStatus(log, 200, "log of gru-1");
    const quoted = JSON.parse(log.text.replace(/"(hlc|epochHlc)":(\d+)/g, '"$1":"#$2#"')) as Record<string, unknown>;
    const old = arr(quoted["entries"], "entries").map((entry) => obj(entry, "entry")).find((entry) => entry["kind"] === "db_delete" && str(entry["payload"], "payload").includes(key));
    ok(old !== undefined && old["originNode"] === "gru-1", "the delete of back in the log of gru-1");
    let writes = 0;
    await eventually("gru-1 forgets its delete", 60_000, () => {
      const left = countInSystem(node(0), `SELECT (SELECT COUNT(*) FROM _ts_oplog WHERE kind = 'db_delete' AND payload LIKE '%${key}%') + (SELECT COUNT(*) FROM _ts_db_tombstones WHERE database_key = '${key}') AS n`);
      return left === 0 ? undefined : `${left} left`;
    }, async () => {
      expectStatus(await at(0).post(base, { name: `forget${writes++}`, regions: ["gru"] }, { token }), 201, "later write");
      await delay(1_000);
    });
    await make("after");
    const documents = `${url}/collections/after/documents`;
    for (let i = 0; i < 5; i++) {
      expectJson(await at(0).post(documents, { id: `d${i}` }, { token }), 201, `insert ${i}`);
    }
    const fileOf = (): number => {
      const [file] = filesOf(node(0), key).filter((name) => name.endsWith(".db"));
      return file === undefined ? 0 : fs.statSync(path.join(node(0).spec.dataDir, "dbs", file)).ino;
    };
    const file = fileOf();
    ok(file !== 0, "the file of the new database on gru-1");
    const body = JSON.stringify({ sourceNode: "gru-2", databaseKey: "_system", entries: [{ ...old, seq: 1 }], restoreEpoch: 0 }).replace(/"#(\d+)#"/g, "$1");
    equal(expectJson(await internal.send("POST", "/internal/replication/push", { headers, body, contentType: "application/json" }), 200, "the old delete comes back")["applied"], 1, "gru-1 no longer knew the delete");
    const system = new DatabaseSync(path.join(node(0).spec.dataDir, "dbs", "_system.db"));
    try {
      system.exec("PRAGMA busy_timeout = 5000");
      const inserted = system.prepare(`INSERT INTO _ts_dead_letters
        (letter_id, op_id, source_peer, source_seq, origin_node, hlc, kind, collection, payload, created_at, reason_code, reason, attempts, first_attempt_at, last_attempt_at)
        SELECT 'db_newer_ops:' || ?, op_id, '', 0, origin_node, hlc, kind, collection, payload, created_at, 'db_newer_ops', 'conflict before recreation', 1, created_at, created_at
        FROM _ts_oplog WHERE kind = 'db_delete' AND json_extract(payload, '$.databaseKey') = ?`).run(key, key);
      equal(Number(inserted.changes), 1, "a conflict from the previous database remains");
    } finally {
      system.close();
    }
    await eventually("the obsolete conflict clears", 65_000, () =>
      countInSystem(node(0), `SELECT COUNT(*) AS n FROM _ts_dead_letters WHERE letter_id = 'db_newer_ops:${key}'`) === 0 ? undefined : "still recorded");
    for (let turn = 0; turn < 15; turn++) {
      equal(fileOf(), file, "the file of the new database stays");
      equal(arr(expectJson(await at(0).get(documents, { token }), 200, "documents of the new database")["items"], "items").length, 5, "confirmed documents");
      await delay(200);
    }
    equal(countInSystem(node(0), "SELECT COUNT(*) AS n FROM _ts_pending_db_deletes"), 0, "the old delete is settled");
    expectJson(await at(0).post(documents, { id: "later" }, { token }), 201, "the new database takes writes");
    expectStatus(await at(0).delete(url, { token }), 200, "delete back again");
    await Promise.all(Array.from({ length: writes }, async (_, i) => expectStatus(await at(0).delete(`${base}/forget${i}`, { token }), 200, `delete forget${i}`)));
    await eventually("files of back", 20_000, () => filesOf(node(0), key).join(", ") || undefined);
  });

  await step("entries of a deleted database that arrive late do not keep a server from reading the database made again under its name", async () => {
    const url = `${base}/late`;
    const key = `p_${project}_late`;
    const peers = [1, 2].map((index) => ({ name: node(index).spec.name, internal: new HttpClient(str(node(index).internalUrl, "internal url")) }));
    const own = new HttpClient(str(node(0).internalUrl, "gru-1 internal"));
    const headersOf = (name: string): Record<string, string> => ({ "x-terrascale-peer-secret": shared.TS_PEER_SECRET, "x-terrascale-peer-node": name });
    expectJson(await at(0).post(base, { name: "late", regions: ["gru", "fra"] }, { token }), 201, "create late");
    expectJson(await at(0).post(`${url}/collections`, { name: "before", mode: "Schemaless" }, { token }), 201, "first collection of late");
    for (let i = 0; i < 9; i++) {
      expectJson(await at(0).post(`${url}/collections/before/documents`, { id: `old${i}` }, { token }), 201, `old document ${i}`);
    }
    const lateLogs: { name: string; entries: string }[] = [];
    for (const { name, internal } of peers) {
      await eventually(`the old log on ${name}`, 20_000, async () => {
        const log = await internal.get(`/internal/replication/pull?db=${key}&since=0&limit=1000`, { headers: headersOf("gru-1") });
        const quoted = log.status === 200 ? JSON.parse(log.text.replace(/"(hlc|epochHlc)":(\d+)/g, '"$1":"#$2#"')) as Record<string, unknown> : {};
        const entries = Array.isArray(quoted["entries"]) ? quoted["entries"] : [];
        if (entries.length < 10) {
          return `${entries.length} entries`;
        }
        lateLogs.push({ name, entries: JSON.stringify(entries).replace(/"#(\d+)#"/g, "$1") });
        return undefined;
      });
    }
    expectStatus(await at(0).delete(url, { token }), 200, "delete late");
    await eventually("late made again on gru-2", 20_000, async () => {
      const { status } = await at(1).post(base, { name: "late", regions: ["gru", "fra"] }, { token });
      return status === 201 ? undefined : `status ${status}`;
    }, () => delay(5));
    await eventually("the empty new database on gru-1", 20_000, async () => {
      const { status } = await at(0).get(`${url}/collections`, { token });
      return status === 200 && filesOf(node(0), key).length > 0 ? undefined : `status ${status}`;
    }, () => delay(20));
    for (const { name, entries } of lateLogs) {
      const body = `{"sourceNode":"${name}","databaseKey":"${key}","entries":${entries},"restoreEpoch":0}`;
      equal(expectJson(await own.send("POST", "/internal/replication/push", { headers: headersOf(name), body, contentType: "application/json" }), 200, `late entries of ${name}`)["applied"], 0, "old entries applied");
    }
    await node(0).stop();
    expectJson(await at(1).post(`${url}/collections`, { name: "after", mode: "Schemaless" }, { token }), 201, "create after");
    for (let i = 0; i < 4; i++) {
      expectJson(await at(1).post(`${url}/collections/after/documents`, { id: `new${i}` }, { token }), 201, `new document ${i}`);
    }
    node(0).start();
    await node(0).waitReady(startLimitMs);
    await eventually("the new documents on gru-1", 20_000, async () => {
      const { status, text } = await at(0).get(`${url}/collections/after/documents`, { token });
      const count = status === 200 ? arr(obj(JSON.parse(text), "page")["items"], "items").length : 0;
      return count === 4 ? undefined : `status ${status}, ${count} of 4 documents`;
    });
    expectStatus(await at(0).get(`${url}/collections/before`, { token }), 404, "the old collection stays gone");
    expectStatus(await at(0).delete(url, { token }), 200, "delete late again");
  });

  await step("a server killed right after the answer finishes the delete when it starts again", async () => {
    const url = `${base}/crash`;
    expectJson(await at(0).post(base, { name: "crash", regions: ["gru", "fra"] }, { token }), 201, "create crash");
    expectJson(await at(0).post(`${url}/collections`, { name: "c", mode: "Schemaless" }, { token }), 201, "create c");
    expectStatus(await at(0).delete(url, { token }), 200, "delete crash");
    await node(0).kill();
    node(0).start();
    await node(0).waitReady(startLimitMs);
    expectStatus(await at(0).get(url, { token }), 404, "crash is gone after the restart");
  });

  await step("nothing of a deleted database stays on disk, in the system database or in its op log", async () => {
    expectStatus(await at(1).delete(`${base}/real`, { token }), 200, "delete real");
    for (const each of nodes) {
      await eventually(`files on ${each.spec.name}`, 20_000, () => filesOf(each, project).length === 0 ? undefined : filesOf(each, project).join(", "));
    }
    let writes = 0;
    const keepWriting = async (): Promise<void> => {
      expectStatus(await at(writes).post(base, { name: `later${writes++}`, regions: ["gru"] }, { token }), 201, "later write");
      await delay(1_000);
    };
    for (const each of nodes) {
      await eventually(`records on ${each.spec.name}`, 60_000, () => {
        const left = {
          conflictedDeletes: countInSystem(each, "SELECT COUNT(*) AS n FROM _ts_dead_letters WHERE reason_code = 'db_newer_ops'"),
          pending: countInSystem(each, "SELECT COUNT(*) AS n FROM _ts_pending_db_deletes"),
          markers: countInSystem(each, "SELECT COUNT(*) AS n FROM _ts_db_tombstones"),
          deletes: countInSystem(each, "SELECT COUNT(*) AS n FROM _ts_oplog WHERE (collection = 'databases' AND kind = 'doc_delete') OR kind = 'db_delete'"),
          creates: countInSystem(each, "SELECT COUNT(*) AS n FROM _ts_oplog WHERE collection = 'databases' AND kind = 'doc_insert' AND doc_id NOT IN (SELECT id FROM col_databases)"),
          versions: countInSystem(each, "SELECT COUNT(*) AS n FROM _ts_doc_versions WHERE collection = 'databases' AND deleted = 1"),
        };
        return Object.values(left).every((count) => count === 0) ? undefined : JSON.stringify(left);
      }, keepWriting);
    }
  });

  await step("a new server gets everything of a database that was made again under a deleted name, also when every server has forgotten the delete, and nothing of the first life comes back", async () => {
    const url = `${base}/again`;
    const key = `p_${project}_again`;
    const make = async (): Promise<void> => {
      expectJson(await at(0).post(base, { name: "again", regions: ["gru", "fra"] }, { token }), 201, "create again");
      expectJson(await at(0).post(`${url}/collections`, { name: "c", mode: "Schemaless" }, { token }), 201, "create c in again");
    };
    const internal = (index: number): HttpClient => new HttpClient(str(node(index).internalUrl, "internal url"));
    const as = (index: number): Record<string, string> => ({ "x-terrascale-peer-secret": shared.TS_PEER_SECRET, "x-terrascale-peer-node": node(index).spec.name });
    await make();
    expectJson(await at(0).post(`${url}/collections/c/documents`, { id: "old" }, { token }), 201, "insert old");
    const firstLife = await internal(0).get(`/internal/replication/pull?db=${key}&since=0&limit=1000`, { headers: as(1) });
    expectStatus(firstLife, 200, "log of the first life");
    const entries = JSON.stringify((JSON.parse(firstLife.text.replace(/"(hlc|epochHlc)":(\d+)/g, '"$1":"#$2#"')) as Record<string, unknown>)["entries"]).replace(/"#(\d+)#"/g, "$1");
    expectStatus(await at(0).delete(url, { token }), 200, "delete again");
    await make();
    for (let i = 0; i < 5; i++) {
      expectJson(await at(0).post(`${url}/collections/c/documents`, { id: `d${i}` }, { token }), 201, `insert ${i}`);
    }
    let writes = 0;
    for (const each of nodes) {
      await eventually(`${each.spec.name} forgets the delete`, 60_000, () => {
        const left = countInSystem(each, `SELECT COUNT(*) AS n FROM _ts_oplog WHERE kind = 'db_delete' AND payload LIKE '%${key}"%'`);
        return left === 0 ? undefined : `${left} left`;
      }, async () => {
        expectStatus(await at(0).post(base, { name: `filler${writes++}`, regions: ["gru"] }, { token }), 201, "later write");
        await delay(1_000);
      });
    }
    await node(2).stop();
    fs.rmSync(node(2).spec.dataDir, { recursive: true, force: true });
    fs.mkdirSync(node(2).spec.dataDir, { recursive: true });
    node(2).start();
    await node(2).waitReady(startLimitMs);
    await eventually("the documents on the new server", 20_000, async () => {
      const { status, text } = await at(2).get(`${url}/collections/c/documents`, { token });
      const count = status === 200 ? arr(obj(JSON.parse(text), "page")["items"], "items").length : 0;
      return count === 5 ? undefined : `status ${status}, ${count} of 5 documents`;
    });
    for (const index of [0, 2]) {
      const body = `{"sourceNode":"gru-2","databaseKey":"${key}","entries":${entries},"restoreEpoch":0}`;
      expectStatus(await internal(index).send("POST", "/internal/replication/push", { headers: as(1), body, contentType: "application/json" }), 200, "entries of the first life come back");
      expectStatus(await at(index).get(`${url}/collections/c/documents/old`, { token }), 404, `the first life stays gone on ${node(index).spec.name}`);
      expectStatus(await at(index).get(`${url}/collections/c/documents/d0`, { token }), 200, `the second life stays on ${node(index).spec.name}`);
    }
    const fillers = Array.from({ length: writes }, (_, i) => `filler${i}`);
    await Promise.all(["again", ...fillers].map(async (name) => expectStatus(await at(0).delete(`${base}/${name}`, { token }), 200, `delete ${name}`)));
  });
}
