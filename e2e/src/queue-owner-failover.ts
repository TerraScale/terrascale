import { equal, ok, str } from "./assert.ts";
import type { ClusterNode } from "./cluster.ts";
import { expectJson, type HttpClient } from "./http.ts";
import { startLimitMs } from "./server.ts";

export type FailoverBrokerSpec = {
  readonly name: string;
  readonly client: number;
  readonly proxy: number;
  readonly route: number;
  readonly http: number;
  readonly conf: string;
};

export type FailoverNodeSpec = {
  readonly name: string;
  readonly region: string;
  readonly port: number;
  readonly internalPort: number;
  readonly peerProxyPort: number;
};

export type FailoverClusterEnv = {
  readonly nodeSpecs: readonly FailoverNodeSpec[];
  readonly brokerSpecs: readonly FailoverBrokerSpec[];
  readonly brokers: import("node:child_process").ChildProcess[];
  readonly natsForwarders: readonly {
    setBlocked(blocked: boolean): void;
    armDropReplyOnce(needle: string, onDrop: () => void): void;
    clearDrop(): void;
    readonly droppedCount: number;
  }[];
  readonly nodes: readonly ClusterNode[];
  readonly clients: readonly HttpClient[];
  readonly tenantUserToken: string;
  readonly token: string;
  readonly peerSecret: string;
  readonly platformToken: string;
  readonly projectId: string;
  readonly dbId: string;
  readonly dbHash: string;
  readonly base: string;
  readonly sysDb0: string;
  readonly mark: (label: string) => void;
  readonly delay: (ms: number) => Promise<void>;
  readonly waitFor: <T>(label: string, timeoutMs: number, probe: () => Promise<T>, intervalMs?: number) => Promise<T>;
  readonly findDatabaseFile: (dataDir: string, suffix: string) => string;
  readonly sqliteQuery: (dbPath: string, sql: string) => string;
  readonly sqliteExec: (dbPath: string, sql: string) => void;
  readonly ownerKeyHash: (projectId: string, dbId: string) => string;
  readonly deleteOwnerBucket: (port: number) => Promise<void>;
  readonly readKvEntry: (port: number, key: string) => Promise<{ data: Record<string, unknown>; seq: number } | null>;
  readonly readKvEntryRetry: (specs: readonly FailoverBrokerSpec[], key: string, timeoutMs?: number) => Promise<{ data: Record<string, unknown>; seq: number }>;
  readonly putKvRaw: (port: number, key: string, payload: Record<string, unknown>) => Promise<void>;
  readonly spawnBroker: (spec: FailoverBrokerSpec) => import("node:child_process").ChildProcess;
  readonly waitNatsQuorum: (specs: readonly FailoverBrokerSpec[]) => Promise<void>;
  readonly stopProcess: (child: import("node:child_process").ChildProcess, signal?: NodeJS.Signals) => Promise<void>;
  readonly assertSingleOwner: (nodes: readonly ClusterNode[], base: string, queue: string, token: string, timeoutMs?: number) => Promise<string>;
  readonly drainQueue: (client: HttpClient, base: string, queue: string, token: string) => Promise<Set<string>>;
  readonly gracefulStop: (node: ClusterNode, timeoutMs?: number) => Promise<void>;
  readonly waitDirectStatus: (node: ClusterNode, base: string, queue: string, token: string, wanted: number, timeoutMs?: number) => Promise<void>;
};

export async function runQueueOwnerWipeAndRegion(env: FailoverClusterEnv): Promise<void> {
  const {
    nodeSpecs, brokerSpecs, natsForwarders, nodes, clients, token, platformToken,
    projectId, dbId, dbHash, base, mark, waitFor, findDatabaseFile,
    sqliteExec, deleteOwnerBucket, readKvEntry, putKvRaw, assertSingleOwner,
  } = env;
  const wipeOwner = await assertSingleOwner(nodes, base, "q1", token);
  const wipeOwnerIdx = nodeSpecs.findIndex((s) => s.name === wipeOwner);
  const staleIdx = wipeOwnerIdx === 0 ? 1 : 0;
  const staleName = nodeSpecs[staleIdx]!.name;
  await clients[staleIdx]!.post("/platform/queue-owners/move", { projectId, database: "qodb", toNode: staleName }, { token: platformToken });
  equal(await assertSingleOwner(nodes, base, "q1", token), staleName, "stale baseline owner");
  natsForwarders[staleIdx]!.setBlocked(true);
  await clients[wipeOwnerIdx]!.post("/platform/queue-owners/move", { projectId, database: "qodb", toNode: wipeOwner }, { token: platformToken });
  const realEntry = (await readKvEntry(brokerSpecs[0]!.client, dbHash))!;
  equal(str(realEntry.data["owner"], "realOwner"), wipeOwner, "real owner moved while stale blocked");
  const realTerm = Number(realEntry.data["term"]);
  await deleteOwnerBucket(brokerSpecs[0]!.client);
  await waitFor("bucket recreated", 10_000, async () => {
    if (!(await readKvEntry(brokerSpecs[0]!.client, "meta.bucket"))) throw new Error("meta.bucket missing");
  });
  const newMeta = (await readKvEntry(brokerSpecs[0]!.client, "meta.bucket"))!;
  natsForwarders[staleIdx]!.setBlocked(false);
  await putKvRaw(brokerSpecs[0]!.client, dbHash, { state: "serving", owner: staleName, region: nodeSpecs[staleIdx]!.region, term: realTerm - 1, bucketId: str(newMeta.data["bucketId"], "bid"), projectId, databaseId: dbId, databaseName: "qodb" });
  await waitFor("higher term wins after wipe", 10_000, async () => {
    const cur = await readKvEntry(brokerSpecs[0]!.client, dbHash);
    if (!cur || cur.data["owner"] !== wipeOwner || Number(cur.data["term"]) !== realTerm) throw new Error(`got ${JSON.stringify(cur?.data)}`);
  });
  equal(await assertSingleOwner(nodes, base, "q1", token), wipeOwner, "single owner after wipe with mixed terms");
  mark("wipe mixed terms ok");

  await nodes[wipeOwnerIdx]!.kill();
  await deleteOwnerBucket(brokerSpecs[0]!.client);
  nodes[wipeOwnerIdx]!.start();
  await nodes[wipeOwnerIdx]!.waitReady(startLimitMs);
  equal(await assertSingleOwner(nodes, base, "q1", token), wipeOwner, "owner restored from what the other servers remember");
  equal(Number((await readKvEntry(brokerSpecs[0]!.client, dbHash))!.data["term"]), realTerm, "restored with its term");
  mark("wipe with owner restart ok");

  await Promise.all(nodes.map((n) => n.stop()));
  for (const n of nodes) n.start();
  await Promise.all(nodes.map((n) => n.waitReady(startLimitMs)));
  const afterFullRestart = await assertSingleOwner(nodes, base, "q1", token);
  ok(nodeSpecs.some((s) => s.name === afterFullRestart), `single owner after full restart: ${afterFullRestart}`);
  mark(`full restart ok (${afterFullRestart})`);

  await clients[0]!.post("/platform/queue-owners/move", { projectId, database: "qodb", toNode: "fra-1" }, { token: platformToken });
  equal(await assertSingleOwner(nodes, base, "q1", token), "fra-1", "on fra-1 before region removal");
  await Promise.all(nodes.map((n) => n.stop()));
  for (const n of nodes) sqliteExec(findDatabaseFile(n.spec.dataDir, "_system.db"), "UPDATE col_databases SET f_regions = '[\"gru\",\"sjc\"]' WHERE f_name = 'qodb';");
  for (const n of nodes) n.start();
  await Promise.all(nodes.map((n) => n.waitReady(startLimitMs)));
  await waitFor("trigger region move", 25_000, async () => {
    const res = await clients[0]!.post(`${base}/queues/q1/send`, { body: { seq: "after-region" } }, { token });
    if (res.status !== 200) throw new Error(`HTTP ${res.status}: ${res.text}`);
  }, 250);
  const postRegion = await assertSingleOwner(nodes, base, "q1", token);
  ok(postRegion === "gru-1" || postRegion === "sjc-1", `moved off excluded fra-1 to ${postRegion}`);
  mark(`region move ok (${postRegion})`);
}

export async function runQueueOwnerFailoverCases(env: FailoverClusterEnv): Promise<void> {
  const {
    nodeSpecs, brokerSpecs, brokers, nodes, clients, tenantUserToken, token, projectId,
    sysDb0, mark, delay, waitFor, findDatabaseFile, sqliteQuery, ownerKeyHash,
    readKvEntryRetry, spawnBroker, waitNatsQuorum, stopProcess, assertSingleOwner,
    drainQueue, gracefulStop, waitDirectStatus,
  } = env;

  expectJson(await clients[0]!.post(`/projects/${projectId}/databases`, { name: "qfail", regions: ["gru", "fra", "sjc"] }, { token: tenantUserToken }), 201, "create qfail");
  const qfailBase = "/databases/qfail";
  const qsoloBase = "/databases/qsolo";
  const qfailId = sqliteQuery(sysDb0, "SELECT id FROM col_databases WHERE f_name = 'qfail' LIMIT 1;");
  const qfailHash = ownerKeyHash(projectId, qfailId);
  for (let i = 0; i < 6; i++) {
    expectJson(await clients[0]!.post(`${qfailBase}/queues/work/send`, { body: { seq: `f-${i}` } }, { token }), 200, `qfail seed ${i}`);
  }
  const qfailOwner0 = await assertSingleOwner(nodes, qfailBase, "work", token);
  const qfailOwner0Idx = nodeSpecs.findIndex((s) => s.name === qfailOwner0);
  const soloRegion = nodeSpecs[qfailOwner0Idx]!.region;
  const soloOtherIdx = qfailOwner0Idx === 0 ? 1 : 0;
  expectJson(await clients[qfailOwner0Idx]!.post(`/projects/${projectId}/databases`, { name: "qsolo", regions: [soloRegion] }, { token: tenantUserToken }), 201, "create qsolo");
  expectJson(await clients[qfailOwner0Idx]!.post(`${qsoloBase}/queues/solo/send`, { body: { seq: "solo-0" } }, { token }), 200, "qsolo seed");
  await waitFor("qfail replicated", 15_000, async () => {
    for (const n of nodes) {
      const cnt = Number(sqliteQuery(findDatabaseFile(n.spec.dataDir, "qfail.db"), "SELECT COUNT(*) FROM _ts_jobs WHERE queue='work';"));
      if (cnt < 6) throw new Error(`${n.spec.name} has ${cnt}/6 jobs`);
    }
  }, 200);

  await Promise.all(brokers.map((b) => stopProcess(b, "SIGTERM")));
  const outageStart = Date.now();
  let outageOps = 0;
  while (Date.now() - outageStart < 12_000) {
    const res = await clients[qfailOwner0Idx]!.post(`${qfailBase}/queues/work/send`, { body: { seq: `brk-${outageOps}` } }, { token });
    equal(res.status, 200, `queue send must succeed during broker outage (+${Date.now() - outageStart}ms)`);
    outageOps++;
    await delay(500);
  }
  ok(outageOps >= 10, `expected sustained writes during broker loss, got ${outageOps}`);
  for (let i = 0; i < brokerSpecs.length; i++) brokers[i] = spawnBroker(brokerSpecs[i]!);
  await waitNatsQuorum(brokerSpecs);
  equal(await assertSingleOwner(nodes, qfailBase, "work", token), qfailOwner0, "owner kept across broker loss");
  mark(`broker loss http lease ok (ops=${outageOps})`);

  const termBeforeStop = Number((await readKvEntryRetry(brokerSpecs, qfailHash)).data["term"]);
  const tStop = Date.now();
  await gracefulStop(nodes[qfailOwner0Idx]!, 20_000);
  const stopMs = Date.now() - tStop;
  const afterStopOwner = await assertSingleOwner(nodes, qfailBase, "work", token, 30_000);
  ok(afterStopOwner !== qfailOwner0, `planned stop handed over off ${qfailOwner0} to ${afterStopOwner}`);
  ok(Number((await readKvEntryRetry(brokerSpecs, qfailHash)).data["term"]) > termBeforeStop, "term bumped after planned stop");
  const afterStopIdx = nodeSpecs.findIndex((s) => s.name === afterStopOwner);
  const postStopSend = await clients[afterStopIdx]!.post(`${qfailBase}/queues/work/send`, { body: { seq: "after-stop" } }, { token });
  equal(postStopSend.status, 200, "new owner serves immediately after planned stop");
  const soloRes = await clients[soloOtherIdx]!.post(`${qsoloBase}/queues/solo/send`, { body: { seq: "solo-down" } }, { token });
  equal(soloRes.status, 503, "single-server db returns 503 when owner is down");
  equal(soloRes.headers.get("retry-after"), "2", "single-server db sets Retry-After: 2");
  ok(soloRes.text.includes("single server"), `expected single-server message, got ${soloRes.text}`);
  nodes[qfailOwner0Idx]!.start();
  await nodes[qfailOwner0Idx]!.waitReady(startLimitMs);
  await waitDirectStatus(nodes[qfailOwner0Idx]!, qfailBase, "work", token, 503);
  mark(`planned stop (${stopMs}ms) and single-server 503 ok`);

  const curKillOwner = await assertSingleOwner(nodes, qfailBase, "work", token);
  const curKillIdx = nodeSpecs.findIndex((s) => s.name === curKillOwner);
  const termBeforeKill = Number((await readKvEntryRetry(brokerSpecs, qfailHash)).data["term"]);
  await nodes[curKillIdx]!.kill();
  const tKill = Date.now();
  const afterKillOwner = await waitFor("automatic takeover after SIGKILL", 30_000, async () => {
    const picked = await assertSingleOwner(nodes, qfailBase, "work", token, 2_000);
    if (picked === curKillOwner) throw new Error("still old owner");
    return picked;
  }, 300);
  const killTakeoverMs = Date.now() - tKill;
  ok(Number((await readKvEntryRetry(brokerSpecs, qfailHash)).data["term"]) > termBeforeKill, "term bumped after SIGKILL takeover");
  const afterKillIdx = nodeSpecs.findIndex((s) => s.name === afterKillOwner);
  const deliveredAfterKill = await drainQueue(clients[afterKillIdx]!, qfailBase, "work", token);
  for (let i = 0; i < 6; i++) ok(deliveredAfterKill.has(`f-${i}`), `missing f-${i} after SIGKILL`);
  for (let i = 0; i < outageOps; i++) ok(deliveredAfterKill.has(`brk-${i}`), `missing brk-${i} after SIGKILL`);
  ok(deliveredAfterKill.has("after-stop"), "missing after-stop after SIGKILL");
  nodes[curKillIdx]!.start();
  await nodes[curKillIdx]!.waitReady(startLimitMs);
  await waitDirectStatus(nodes[curKillIdx]!, qfailBase, "work", token, 503);
  equal((await clients[curKillIdx]!.get(`${qfailBase}/queues/work`, { token })).status, 200, "restarted old owner forwards to new owner");
  mark(`SIGKILL auto-failover ok (${killTakeoverMs}ms -> ${afterKillOwner})`);

  const sigOwner = await assertSingleOwner(nodes, qfailBase, "work", token);
  const sigIdx = nodeSpecs.findIndex((s) => s.name === sigOwner);
  const sigPid = nodes[sigIdx]!.pid;
  ok(sigPid !== undefined, "sigOwner pid");
  const survivorIdx = sigIdx === 0 ? 1 : 0;
  expectJson(await clients[sigIdx]!.post(`${qfailBase}/queues/work/send`, { body: { seq: "pre-stop" } }, { token }), 200, "pre-SIGSTOP send");
  await waitFor("pre-stop replicated", 10_000, async () => {
    const cnt = Number(sqliteQuery(findDatabaseFile(nodes[survivorIdx]!.spec.dataDir, "qfail.db"), "SELECT COUNT(*) FROM _ts_jobs WHERE queue='work';"));
    if (cnt < 1) throw new Error("pre-stop not replicated");
  }, 100);
  process.kill(sigPid!, "SIGSTOP");
  try {
    const afterSig = await waitFor("automatic takeover after SIGSTOP", 30_000, async () => {
      const picked = await assertSingleOwner(nodes.filter((_, i) => i !== sigIdx), qfailBase, "work", token, 2_000);
      if (picked === sigOwner) throw new Error("still paused owner");
      return picked;
    }, 300);
    const afterSigIdx = nodeSpecs.findIndex((s) => s.name === afterSig);
    const leased = await drainQueue(clients[afterSigIdx]!, qfailBase, "work", token);
    ok(leased.has("pre-stop"), "new owner delivered pre-stop while old owner paused");
    process.kill(sigPid!, "SIGCONT");
    await waitDirectStatus(nodes[sigIdx]!, qfailBase, "work", token, 503);
    const afterCont = await drainQueue(clients[sigIdx]!, qfailBase, "work", token);
    ok(!afterCont.has("pre-stop"), "acknowledged message did not come back on resumed old owner");
    mark(`SIGSTOP auto-failover ok (-> ${afterSig})`);
  } finally {
    try { process.kill(sigPid!, "SIGCONT"); } catch { }
  }
}
