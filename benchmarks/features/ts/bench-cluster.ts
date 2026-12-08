import { createHmac } from "node:crypto";
import http from "node:http";
import { isMfaChallenge, verifyWebhookSignature, WEBHOOK_SIGNATURE_HEADER, type StoredDocument } from "@terrascale/sdk";
import type { FeatureBenchRow } from "../lib/report.ts";
import {
  check,
  createRunner,
  ensureCollections,
  log,
  must,
  now,
  resetRegions,
  seqRow,
  sleep,
  timed,
  waitUntil,
  wallRow,
  warm,
  type BenchClients,
  type BenchEnv,
  type RegionTally,
} from "./common.ts";
import { replOrdersDef, webhookItemsDef } from "./schema.ts";

type WebhookReceiver = {
  readonly url: string;
  readonly received: Map<string, { readonly at: number; readonly verified: boolean }>;
  readonly stats: { deliveries: number; duplicates: number; parseErrors: number };
  close(): Promise<void>;
};

async function startWebhookReceiver(secretRef: { secret: string }): Promise<WebhookReceiver> {
  const received = new Map<string, { at: number; verified: boolean }>();
  const stats = { deliveries: 0, duplicates: 0, parseErrors: 0 };
  const server = http.createServer((req, res) => {
    const chunks: Buffer[] = [];
    req.on("data", (chunk: Buffer) => chunks.push(chunk));
    req.on("end", () => {
      const t = now();
      const raw = Buffer.concat(chunks).toString("utf8");
      const header = req.headers[WEBHOOK_SIGNATURE_HEADER.toLowerCase()];
      const sigHeader = Array.isArray(header) ? (header[0] ?? null) : (header ?? null);
      void (async () => {
        stats.deliveries++;
        const verified = secretRef.secret.length > 0 && (await verifyWebhookSignature(secretRef.secret, sigHeader, raw, { toleranceSeconds: 300 })).ok;
        let marker: unknown = undefined;
        let problem: string | null = null;
        try {
          const parsed = JSON.parse(raw) as { data?: { document?: { marker?: unknown; data?: { marker?: unknown } }; data?: { marker?: unknown } } };
          marker = parsed.data?.document?.marker ?? parsed.data?.document?.data?.marker ?? parsed.data?.data?.marker;
        } catch (error) {
          problem = `could not parse payload: ${error instanceof Error ? error.message : String(error)}`;
        }
        if (typeof marker === "string" && marker.length > 0) {
          if (received.has(marker)) {
            stats.duplicates++;
          } else {
            received.set(marker, { at: t, verified });
          }
        } else {
          stats.parseErrors++;
          if (stats.parseErrors <= 3) {
            log(`  webhooks     receiver ${problem ?? `payload had no marker: ${raw.slice(0, 200)}`}`);
          }
        }
        res.statusCode = 204;
        res.end();
      })();
    });
  });
  await new Promise<void>((resolve) => server.listen(0, "127.0.0.1", resolve));
  const address = server.address();
  if (address === null || typeof address === "string") {
    throw new Error("webhook receiver failed to bind port");
  }
  return {
    url: `http://127.0.0.1:${address.port}/hook`,
    received,
    stats,
    close: () => new Promise<void>((resolve) => server.close(() => resolve())),
  };
}

function signWebhook(secret: string, timestamp: number, body: string): string {
  return `t=${timestamp},v1=${createHmac("sha256", secret).update(`${timestamp}.${body}`).digest("hex")}`;
}

function regionExtra(tally: RegionTally): Record<string, number> {
  const extra: Record<string, number> = { regionMatched: tally.matched };
  for (const [region, count] of tally.served) {
    extra[`served_${region}`] = count;
  }
  return extra;
}

function checkRegions(tally: RegionTally, expected: number, label: string): void {
  check(
    tally.missing === 0 && tally.mismatched === 0 && tally.matched === expected,
    `${label}: X-TerraScale-Region matched ${tally.matched}/${expected}, mismatched ${tally.mismatched}, missing ${tally.missing}`,
  );
}

export type ClusterSelection = { readonly webhooks: boolean; readonly replication: boolean; readonly platform: boolean; readonly edge: boolean };

export async function runClusterBenchmarks(env: BenchEnv, clients: BenchClients, selection: ClusterSelection): Promise<FeatureBenchRow[]> {
  const rows: FeatureBenchRow[] = [];
  const runOne = createRunner(rows);
  const tag = env.runTag;

  if (selection.webhooks) {
    const db = clients.main.db(env.projectId, env.mainDb);
    await ensureCollections(db, [webhookItemsDef]);
    const col = db.collection(webhookItemsDef);
    const webhooks = clients.main.webhooks(env.projectId);
    const secretRef = { secret: "" };
    const receiver = await startWebhookReceiver(secretRef);
    let webhookId = "";
    try {
      await runOne("webhooks", "webhook_e2e_delivery", async () => {
        const created = must(await webhooks.create({ url: receiver.url, events: ["document.created"], description: `bench-${env.sdk}-${tag}` }), "create webhook");
        webhookId = created.id;
        secretRef.secret = created.secret;
        const { deliveries, timeoutMs } = env.workload.webhooks;
        const issued = new Map<string, number>();
        const started = now();
        for (let i = 0; i < deliveries; i++) {
          const marker = `wh-${tag}-${i}`;
          issued.set(marker, now());
          must(await col.insert({ marker, seq: i }), `webhook insert ${i}`);
        }
        await waitUntil(
          () => [...issued.keys()].every((m) => receiver.received.has(m)),
          timeoutMs,
          () => `webhook delivery stalled at ${receiver.received.size}/${deliveries} (parse errors ${receiver.stats.parseErrors})`,
          10,
        );
        let verified = 0;
        let last = started;
        const samples: number[] = [];
        for (const [marker, t0] of issued) {
          const rec = receiver.received.get(marker);
          if (rec !== undefined) {
            verified += rec.verified ? 1 : 0;
            samples.push(rec.at - t0);
            last = Math.max(last, rec.at);
          }
        }
        check(receiver.stats.parseErrors === 0, `webhook receiver hit ${receiver.stats.parseErrors} parse errors`);
        check(verified === deliveries, `expected ${deliveries} verified signatures, got ${verified}`);
        return wallRow("webhooks", "webhook_e2e_delivery", samples, last - started, deliveries, "deliveries", {
          deliveries: receiver.stats.deliveries,
          duplicates: receiver.stats.duplicates,
          verified,
          parseErrors: receiver.stats.parseErrors,
        });
      });
    } finally {
      if (webhookId.length > 0) {
        await webhooks.delete(webhookId);
      }
      await receiver.close();
    }

    await runOne("webhooks", "webhook_sig_reject", async () => {
      const secret = secretRef.secret.length > 0 ? secretRef.secret : `whsec_bench_${tag}`;
      const runs = Math.max(20, env.workload.webhooks.deliveries * 4);
      const samples: number[] = [];
      const rejected = { tampered: 0, wrongSecret: 0, stale: 0 };
      for (let i = 0; i < runs; i++) {
        const body = JSON.stringify({ event: "document.created", data: { document: { marker: `sig-${i}` } } });
        const ts = Math.floor(Date.now() / 1000);
        const header = signWebhook(secret, ts, body);
        const valid = await timed(() => verifyWebhookSignature(secret, header, body, { toleranceSeconds: 300 }));
        check(valid.value.ok, `valid signature ${i} was rejected`);
        const tampered = await timed(() => verifyWebhookSignature(secret, header, body.replace(`sig-${i}`, `sig-${i}x`), { toleranceSeconds: 300 }));
        const wrong = await timed(() => verifyWebhookSignature(`${secret}_wrong`, header, body, { toleranceSeconds: 300 }));
        const staleHeader = signWebhook(secret, ts - 3600, body);
        const stale = await timed(() => verifyWebhookSignature(secret, staleHeader, body, { toleranceSeconds: 300 }));
        check(!tampered.value.ok && tampered.value.error.code === "signature_mismatch", `tampered body ${i} accepted`);
        check(!wrong.value.ok && wrong.value.error.code === "signature_mismatch", `wrong secret ${i} accepted`);
        check(!stale.value.ok && stale.value.error.code === "signature_expired", `stale timestamp ${i} accepted`);
        rejected.tampered++;
        rejected.wrongSecret++;
        rejected.stale++;
        samples.push(valid.ms, tampered.ms, wrong.ms, stale.ms);
      }
      return seqRow("webhooks", "webhook_sig_reject", samples, runs * 4, "verifies", rejected);
    });
  }

  if (selection.replication) {
    const gru = clients.main;
    const fra = clients.peer;
    const gruDb = gru.db(env.projectId, env.replDb);
    const fraDb = fra.db(env.projectId, env.replDb);
    await ensureCollections(gruDb, [replOrdersDef]);
    const gruCol = gruDb.collection(replOrdersDef);
    const fraCol = fraDb.collection(replOrdersDef);
    const { timeoutMs } = env.workload.replication;
    fra.setBookmark(gru.bookmark);

    await runOne("replication", "repl_causal_read", async () => {
      const roundtrip = async (i: number): Promise<number> => {
        const code = `gru-${tag}-${i}`;
        const t0 = now();
        const created = must(await gruCol.insert({ code, origin: "gru", amount: 100 + i }), `gru insert ${i}`);
        fra.setBookmark(gru.bookmark);
        const replicated = must(await fraCol.get(created.id), `fra causal get ${i}`);
        const ms = now() - t0;
        check(replicated.data.code === code, `fra replicated mismatch ${replicated.data.code}`);
        return ms;
      };
      await warm(2, (k) => roundtrip(100_000 + k));
      const samples: number[] = [];
      for (let i = 0; i < env.workload.replication.causalReads; i++) {
        samples.push(await roundtrip(i));
      }
      return seqRow("replication", "repl_causal_read", samples, samples.length, "roundtrips");
    });

    await runOne("replication", "repl_bidirectional", async () => {
      const samples: number[] = [];
      for (let i = 0; i < env.workload.replication.bidirectional; i++) {
        const t0 = now();
        if (i % 2 === 0) {
          const doc = must(await gruCol.insert({ code: `bi-gru-${tag}-${i}`, origin: "gru", amount: i }), `bi gru ${i}`);
          fra.setBookmark(gru.bookmark);
          check(must(await fraCol.get(doc.id), `bi fra read ${i}`).data.origin === "gru", "bi gru origin");
        } else {
          const doc = must(await fraCol.insert({ code: `bi-fra-${tag}-${i}`, origin: "fra", amount: i }), `bi fra ${i}`);
          gru.setBookmark(fra.bookmark);
          check(must(await gruCol.get(doc.id), `bi gru read ${i}`).data.origin === "fra", "bi fra origin");
        }
        samples.push(now() - t0);
      }
      return seqRow("replication", "repl_bidirectional", samples, samples.length, "roundtrips");
    });

    await runOne("replication", "repl_lww_conflict", async () => {
      const samples: number[] = [];
      let gruWins = 0;
      let fraWins = 0;
      const same = (a: StoredDocument<{ origin: string; amount: number }>, b: StoredDocument<{ origin: string; amount: number }>): boolean =>
        a.data.amount === b.data.amount && a.data.origin === b.data.origin;
      for (let i = 0; i < env.workload.replication.lwwConflicts; i++) {
        const seed = must(await gruCol.insert({ code: `lww-${tag}-${i}`, origin: "seed", amount: 0 }), `lww seed ${i}`);
        fra.setBookmark(gru.bookmark);
        must(await fraCol.get(seed.id), `lww seed visible on fra ${i}`);
        const gruValue = { origin: "gru-write", amount: 10_000 + i * 2 };
        const fraValue = { origin: "fra-write", amount: 10_001 + i * 2 };
        const t0 = now();
        const [gruRes, fraRes] = await Promise.all([gruCol.update(seed.id, gruValue), fraCol.update(seed.id, fraValue)]);
        must(gruRes, `lww gru update ${i}`);
        must(fraRes, `lww fra update ${i}`);
        let gruDoc = must(await gruCol.get(seed.id), `lww gru read ${i}`);
        let fraDoc = must(await fraCol.get(seed.id), `lww fra read ${i}`);
        const deadline = now() + timeoutMs;
        while (!same(gruDoc, fraDoc)) {
          check(now() < deadline, `lww ${i} did not converge: gru=${gruDoc.data.origin}/${gruDoc.data.amount} fra=${fraDoc.data.origin}/${fraDoc.data.amount}`);
          await sleep(2);
          const [g, f] = await Promise.all([gruCol.get(seed.id), fraCol.get(seed.id)]);
          gruDoc = must(g, `lww gru poll ${i}`);
          fraDoc = must(f, `lww fra poll ${i}`);
        }
        samples.push(now() - t0);
        const winner = gruDoc.data;
        const gruWon = winner.origin === gruValue.origin && winner.amount === gruValue.amount;
        const fraWon = winner.origin === fraValue.origin && winner.amount === fraValue.amount;
        check(gruWon || fraWon, `lww ${i} converged on a value nobody wrote: ${winner.origin}/${winner.amount}`);
        gruWins += gruWon ? 1 : 0;
        fraWins += fraWon ? 1 : 0;
        await sleep(20);
        const [gruAgain, fraAgain] = await Promise.all([gruCol.get(seed.id), fraCol.get(seed.id)]);
        check(same(must(gruAgain, `lww gru recheck ${i}`), gruDoc) && same(must(fraAgain, `lww fra recheck ${i}`), gruDoc), `lww ${i} flipped after convergence`);
      }
      return seqRow("replication", "repl_lww_conflict", samples, samples.length, "conflicts", { gruWins, fraWins });
    });

    await runOne("replication", "repl_live_cross_node", async () => {
      const { crossNodeLive } = env.workload.replication;
      const origin = `live_${tag}`;
      const session = fraDb.live();
      const handle = session.query(replOrdersDef, { where: { origin }, limit: 500 });
      const issued = new Map<string, number>();
      const seen = new Map<string, number>();
      const observe = (): void => {
        const t = now();
        for (const row of handle.get().items) {
          if (issued.has(row.data.code) && !seen.has(row.data.code)) {
            seen.set(row.data.code, t);
          }
        }
      };
      const unsubscribe = handle.subscribe(observe);
      try {
        await waitUntil(() => handle.get().status === "live", timeoutMs, () => `cross-node live not ready (${handle.get().status})`, 5);
        const started = now();
        for (let i = 0; i < crossNodeLive; i++) {
          const code = `xnode-${tag}-${i}`;
          issued.set(code, now());
          must(await gruCol.insert({ code, origin, amount: i }), `xnode insert ${i}`);
        }
        await waitUntil(
          () => {
            observe();
            return seen.size >= crossNodeLive;
          },
          timeoutMs,
          () => `cross-node live stalled at ${seen.size}/${crossNodeLive}`,
        );
        const samples = [...seen].map(([code, t]) => t - (issued.get(code) ?? t));
        return wallRow("replication", "repl_live_cross_node", samples, Math.max(...seen.values()) - started, crossNodeLive, "events");
      } finally {
        unsubscribe();
        handle.close();
        session.close();
      }
    });
  }

  if (selection.platform) {
    const p = env.workload.platform;
    await runOne("platform", "auth_login", async () => {
      const samples: number[] = [];
      for (let i = 0; i < p.logins; i++) {
        const { value: res, ms } = await timed(async () => must(await clients.anon.auth.login({ email: env.email, password: env.password }, { persistToken: false }), `login ${i}`));
        samples.push(ms);
        check(!isMfaChallenge(res) && res.token.length > 0, `login ${i} returned no token`);
      }
      return seqRow("platform", "auth_login", samples, p.logins, "logins");
    });

    await runOne("platform", "discovery_read", async () => {
      await warm(2, async (k) => must(await clients.main.discovery.discovery(), `warm discovery ${k}`));
      const samples: number[] = [];
      for (let i = 0; i < p.discoveryCount; i++) {
        const { value: disc, ms } = await timed(async () => must(await clients.main.discovery.discovery(), `discovery ${i}`));
        samples.push(ms);
        check(disc.regions.length > 0, `discovery ${i} returned no regions`);
      }
      return seqRow("platform", "discovery_read", samples, p.discoveryCount, "reads");
    });

    await runOne("platform", "analytics_read", async () => {
      await warm(2, async (k) => must(await clients.main.analytics.getAnalytics(env.projectId, { range: "1h" }), `warm analytics ${k}`));
      const samples: number[] = [];
      for (let i = 0; i < p.analyticsCount; i++) {
        const { value: an, ms } = await timed(async () => must(await clients.main.analytics.getAnalytics(env.projectId, { range: "1h" }), `analytics ${i}`));
        samples.push(ms);
        check(an.projectId === env.projectId, `analytics ${i} returned project ${an.projectId}`);
      }
      return seqRow("platform", "analytics_read", samples, p.analyticsCount, "reads");
    });
  }

  if (selection.edge) {
    const edgeGru = clients.edge.withHeaders({ "X-Debug-Cf-Lat": "-23.55", "X-Debug-Cf-Lon": "-46.63", "X-Debug-Cf-Colo": "GRU" });
    const edgeFra = clients.edge.withHeaders({ "X-Debug-Cf-Lat": "50.11", "X-Debug-Cf-Lon": "8.68", "X-Debug-Cf-Colo": "FRA" });
    const gruDb = edgeGru.db(env.projectId, env.replDb);
    await ensureCollections(gruDb, [replOrdersDef]);
    const gruCol = gruDb.collection(replOrdersDef);
    const fraCol = edgeFra.db(env.projectId, env.replDb).collection(replOrdersDef);
    const tally = clients.edgeRegions;
    const a = env.workload.atlas;
    const ids: string[] = [];

    await runOne("atlas_edge", "edge_sdk_write", async () => {
      await warm(2, async (k) => must(await gruCol.insert({ code: `edge-warm-${tag}-${k}`, origin: "edge-gru", amount: k }), `warm edge write ${k}`));
      resetRegions(tally);
      const samples: number[] = [];
      for (let i = 0; i < a.edgeSdkWrites; i++) {
        const { value: doc, ms } = await timed(async () => must(await gruCol.insert({ code: `edge-${tag}-${i}`, origin: "edge-gru", amount: i }), `edge write ${i}`));
        samples.push(ms);
        ids.push(doc.id);
      }
      checkRegions(tally, a.edgeSdkWrites, "edge writes");
      return seqRow("atlas_edge", "edge_sdk_write", samples, a.edgeSdkWrites, "writes", regionExtra(tally));
    });

    await runOne("atlas_edge", "edge_sdk_read", async () => {
      check(ids.length > 0, "no edge-written documents to read");
      edgeFra.setBookmark(edgeGru.bookmark);
      await warm(2, async (k) => must(await (k % 2 === 0 ? gruCol : fraCol).get(ids[0] ?? ""), `warm edge read ${k}`));
      resetRegions(tally);
      const samples: number[] = [];
      for (let i = 0; i < a.edgeSdkReads; i++) {
        const id = ids[i % ids.length] ?? "";
        const target = i % 2 === 0 ? gruCol : fraCol;
        const { value: doc, ms } = await timed(async () => must(await target.get(id), `edge read ${i}`));
        samples.push(ms);
        check(doc.id === id, `edge read id mismatch ${doc.id}`);
      }
      checkRegions(tally, a.edgeSdkReads, "edge reads");
      return seqRow("atlas_edge", "edge_sdk_read", samples, a.edgeSdkReads, "reads", regionExtra(tally));
    });
  }

  return rows;
}
