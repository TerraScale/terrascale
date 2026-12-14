import { randomBytes } from "node:crypto";
import fs from "node:fs";
import path from "node:path";
import { seedDisposableScaleMetadata } from "./seeder.ts";
import {
  BenchServer,
  PEER_HEADER,
  computeLatencyStats,
  createDisposableRoot,
  delay,
  expectJson,
  reservePorts,
  roundMs,
  upgradeUserToPro,
  waitForVerificationToken,
  writeSecretFile,
} from "./server.ts";
import type { BenchConfig, JsonObject, ReplicationScaleReport } from "./types.ts";

async function waitUntilConverged(label: string, timeoutMs: number, check: () => Promise<boolean>): Promise<number> {
  const startedAt = performance.now();
  const deadline = Date.now() + timeoutMs;
  while (Date.now() < deadline) {
    if (await check()) {
      return roundMs(performance.now() - startedAt);
    }
    await delay(40);
  }
  throw new Error(`${label} did not converge within ${timeoutMs}ms`);
}

export async function runReplicationScaleCheck(config: BenchConfig): Promise<ReplicationScaleReport> {
  const rootDir = createDisposableRoot("ts-bench-repl-");
  const secretsDir = path.join(rootDir, "secrets");
  const mailDir = path.join(rootDir, "mail");
  const n1Data = path.join(rootDir, "gru-1-data");
  const n2Data = path.join(rootDir, "fra-1-data");
  const n1S3 = path.join(rootDir, "gru-1-s3");
  const n2S3 = path.join(rootDir, "fra-1-s3");
  for (const dir of [secretsDir, mailDir, n1Data, n2Data, n1S3, n2S3]) {
    fs.mkdirSync(dir, { recursive: true });
  }

  const master = writeSecretFile(secretsDir, "master_key");
  const peer = writeSecretFile(secretsDir, "peer_secret");
  const [p1, i1, p2, i2] = await reservePorts(4);
  if (p1 === undefined || i1 === undefined || p2 === undefined || i2 === undefined) {
    throw new Error("Could not reserve ports for 2-node replication benchmark");
  }

  const peersFile = path.join(rootDir, "peers.json");
  fs.writeFileSync(
    peersFile,
    JSON.stringify([
      { nodeId: "gru-1", region: "gru", host: "127.0.0.1", internalHttpPort: i1 },
      { nodeId: "fra-1", region: "fra", host: "127.0.0.1", internalHttpPort: i2 },
    ]),
  );

  const sharedExtra = {
    TS_REPLICATION_INTERVAL_MS: "250",
    TS_OIDC_ISSUER: "http://repl-bench.test",
    TS_PLATFORM_SPLIT: "true",
    TS_TENANCY_AUTHORITY_NODE: "gru-1",
  };
  const n1 = new BenchServer({
    serverDll: config.serverDll,
    rootDir,
    name: "gru-1",
    region: "gru",
    port: p1,
    internalPort: i1,
    dataDir: n1Data,
    s3Dir: n1S3,
    mailDir,
    peerSecret: peer.value,
    masterKeyFile: master.path,
    peerSecretFile: peer.path,
    peersFile,
    extraEnv: sharedExtra,
  });
  const n2 = new BenchServer({
    serverDll: config.serverDll,
    rootDir,
    name: "fra-1",
    region: "fra",
    port: p2,
    internalPort: i2,
    dataDir: n2Data,
    s3Dir: n2S3,
    mailDir,
    peerSecret: peer.value,
    masterKeyFile: master.path,
    peerSecretFile: peer.path,
    peersFile,
    extraEnv: sharedExtra,
  });

  try {
    await Promise.all([n1.startAndWaitReady(), n2.startAndWaitReady()]);

    const email = `repl-bench-${randomBytes(4).toString("hex")}@example.com`;
    const registered = expectJson(
      await n1.http.post("/auth/register", { email, password: "correct-horse-battery-staple", name: "Repl Owner" }),
      201,
      "register repl owner",
    );
    const token = String(registered["token"] ?? "");
    const userId = String((registered["user"] as JsonObject)["id"] ?? "");
    const verifyToken = await waitForVerificationToken(mailDir, email);
    expectJson(await n1.http.post("/auth/verify-email", { token: verifyToken }, token), 200, "verify repl owner");
    await upgradeUserToPro(n1.http, userId);

    const project = expectJson(await n1.http.post("/projects", { name: "repl_scale" }, token), 201, "create repl project");
    const projectId = String(project["id"] ?? "");

    expectJson(
      await n1.http.put(
        `/projects/${projectId}/tenancy`,
        {
          personalDatabases: false,
          types: [
            {
              key: "org",
              label: "Organization",
              databases: [
                { name: "app", environment: "production", service: "core", regions: ["gru", "fra"] },
                { name: "analytics", environment: "staging", service: "events", regions: ["gru", "fra"] },
              ].slice(0, config.dbsPerTenant),
            },
          ],
        },
        token,
      ),
      200,
      "configure repl tenancy",
    );

    await waitUntilConverged("fra-1 receives project and tenancy settings", 15_000, async () => {
      const reply = await n2.http.get(`/projects/${projectId}/tenancy`, token);
      return reply.status === 200 && Array.isArray(reply.json?.["types"]) && (reply.json?.["types"] as unknown[]).length > 0;
    });

    const preSeedTenant = expectJson(
      await n1.http.post(
        `/projects/${projectId}/tenants`,
        { type: "org", externalId: `repl_pre_${randomBytes(4).toString("hex")}`, displayName: "Repl Pre Org" },
        token,
      ),
      200,
      "create pre-seed replicated tenant",
    );
    const preTenantId = String(preSeedTenant["id"] ?? "");
    const preDir = expectJson(
      await n1.http.get(`/projects/${projectId}/database-directory?tenantId=${encodeURIComponent(preTenantId)}&limit=10`, token),
      200,
      "list pre-seed tenant dbs",
    );
    const dbHandle = String((((preDir["items"] as JsonObject[]) ?? [])[0]?.["database"] as JsonObject)?.["name"] ?? "");
    expectJson(
      await n1.http.post(`/projects/${projectId}/databases/${dbHandle}/collections`, { name: "events", mode: "Schemaless" }, token),
      201,
      "create replicated collection",
    );
    expectJson(
      await n1.http.post(
        `/projects/${projectId}/databases/${dbHandle}/collections/events/documents`,
        { id: "ev_1", kind: "seed" },
        token,
      ),
      201,
      "write doc ev_1 on gru-1",
    );
    await waitUntilConverged("ev_1 replicated to fra-1 before seed", 15_000, async () => {
      const reply = await n2.http.get(
        `/projects/${projectId}/databases/${dbHandle}/collections/events/documents/ev_1`,
        token,
      );
      return reply.status === 200;
    });
    const backup = expectJson(
      await n1.http.post(`/projects/${projectId}/databases/${dbHandle}/backups`, { label: "repl-restore" }, token),
      201,
      "backup on gru-1",
    );
    const backupId = String(backup["id"] ?? "");
    expectJson(
      await n1.http.post(
        `/projects/${projectId}/databases/${dbHandle}/collections/events/documents`,
        { id: "ev_post", kind: "rewind" },
        token,
      ),
      201,
      "write ev_post on gru-1",
    );
    await waitUntilConverged("ev_post replicated to fra-1 before seed", 15_000, async () => {
      const reply = await n2.http.get(
        `/projects/${projectId}/databases/${dbHandle}/collections/events/documents/ev_post`,
        token,
      );
      return reply.status === 200;
    });

    await Promise.all([n1.stop(), n2.stop()]);

    const seededTenants = config.largeTenants;
    seedDisposableScaleMetadata({
      dataDir: n1Data,
      nodeId: "gru-1",
      region: "gru",
      projectId,
      targetTenants: seededTenants,
      existingSeededTenants: 1,
      dbsPerTenant: config.dbsPerTenant,
      analyticsDbs: Math.min(config.analyticsDbs, 2000),
      ordinaryDbNames: [],
      templateName: "none",
      templateVersion: 1,
    });
    seedDisposableScaleMetadata({
      dataDir: n2Data,
      nodeId: "fra-1",
      region: "fra",
      projectId,
      targetTenants: seededTenants,
      existingSeededTenants: 1,
      dbsPerTenant: config.dbsPerTenant,
      analyticsDbs: Math.min(config.analyticsDbs, 2000),
      ordinaryDbNames: [],
      templateName: "none",
      templateVersion: 1,
    });

    const [node1StartupMs, node2StartupMs] = await Promise.all([n1.startAndWaitReady(), n2.startAndWaitReady()]);

    const liveExt = `repl_live_${randomBytes(4).toString("hex")}`;
    const createdTenant = expectJson(
      await n1.http.post(
        `/projects/${projectId}/tenants`,
        { type: "org", externalId: liveExt, displayName: "Repl Live Org" },
        token,
      ),
      200,
      "create replicated tenant",
    );
    const liveTenantId = String(createdTenant["id"] ?? "");
    const tenantCreateLagMs = await waitUntilConverged("tenant visible on fra-1", 15_000, async () => {
      const reply = await n2.http.get(`/projects/${projectId}/tenants/${liveTenantId}`, token);
      return reply.status === 200;
    });

    expectJson(
      await n1.http.post(
        `/projects/${projectId}/databases/${dbHandle}/collections/events/documents`,
        { id: "ev_100k", kind: "post-seed" },
        token,
        undefined,
        10_000,
      ),
      201,
      "write ev_100k on gru-1",
    );
    const hotWriteLagMs = await waitUntilConverged("ev_100k replicated to fra-1", 15_000, async () => {
      const reply = await n2.http.get(
        `/projects/${projectId}/databases/${dbHandle}/collections/events/documents/ev_100k`,
        token,
      );
      return reply.status === 200;
    });

    expectJson(
      await n1.http.post(`/projects/${projectId}/databases/${dbHandle}/backups/${backupId}/restore`, {}, token),
      200,
      "restore on gru-1",
    );
    const singleDbRestoreLagMs = await waitUntilConverged("restore converged on fra-1", 15_000, async () => {
      const reply = await n2.http.get(
        `/projects/${projectId}/databases/${dbHandle}/collections/events/documents/ev_post`,
        token,
      );
      return reply.status === 404;
    });

    const statusTimes: number[] = [];
    for (let i = 0; i < Math.min(config.samples, 25); i++) {
      const t0 = performance.now();
      expectJson(
        await n1.internalHttp.get("/internal/replication/status", undefined, { [PEER_HEADER]: peer.value }),
        200,
        "GET /internal/replication/status",
      );
      statusTimes.push(performance.now() - t0);
    }

    const [snap1, snap2] = await Promise.all([n1.captureSnapshot(), n2.captureSnapshot()]);
    return {
      platformSplit: true,
      seededTenants,
      seededDbs: seededTenants * config.dbsPerTenant,
      node1StartupMs,
      node2StartupMs,
      tenantCreateLagMs,
      hotWriteLagMs,
      singleDbRestoreLagMs,
      statusEndpointLatency: computeLatencyStats(statusTimes, 1, 1),
      node1ActiveDatabases: snap1.activeReplicationDatabases,
      node2ActiveDatabases: snap2.activeReplicationDatabases,
      node1OpenDatabases: snap1.engineOpenDatabases,
      node2OpenDatabases: snap2.engineOpenDatabases,
      node1RssBytes: snap1.rssBytes,
      node2RssBytes: snap2.rssBytes,
    };
  } finally {
    await Promise.all([n1.stop(), n2.stop()]);
    fs.rmSync(rootDir, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 });
  }
}
