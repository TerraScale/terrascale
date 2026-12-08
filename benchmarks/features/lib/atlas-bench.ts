import { randomBytes } from "node:crypto";
import type { BenchCluster } from "./cluster.ts";
import type { FeatureBenchRow, FeatureRunnerReport } from "./report.ts";
import type { WorkerdAtlas } from "./atlas-workerd.ts";
import { apiCall, eventDocumentId, expectApi, itemIds, openEventStream, type Json, type Tenant } from "./setup.ts";

export type AtlasWorkload = {
  readonly publishRuns: number;
  readonly discoveryRequests: number;
  readonly discoveryConcurrency: number;
  readonly resolveRequests: number;
  readonly resolveConcurrency: number;
  readonly geoSteerRequests: number;
  readonly edgeConcurrentWriters: number;
  readonly edgeConcurrentTotal: number;
  readonly edgeSdkReads: number;
  readonly edgeSdkWrites: number;
  readonly failoverProbes: number;
};

export type CatchupWorkload = {
  readonly offlineCatchupDocs: number;
  readonly timeoutMs: number;
};

const ATLAS_DEFAULTS: AtlasWorkload = {
  publishRuns: 40,
  discoveryRequests: 300,
  discoveryConcurrency: 16,
  resolveRequests: 200,
  resolveConcurrency: 16,
  geoSteerRequests: 80,
  edgeConcurrentWriters: 16,
  edgeConcurrentTotal: 160,
  edgeSdkReads: 120,
  edgeSdkWrites: 40,
  failoverProbes: 15,
};

const DEGRADE_HOLD_MS = 30_000;
const GRU_HEADERS = { "X-Debug-Cf-Lat": "-23.55", "X-Debug-Cf-Lon": "-46.63", "X-Debug-Cf-Colo": "GRU" } as const;
const EZE_HEADERS = { "X-Debug-Cf-Lat": "-34.60", "X-Debug-Cf-Lon": "-58.38", "X-Debug-Cf-Colo": "EZE" } as const;
const FRA_HEADERS = { "X-Debug-Cf-Lat": "50.11", "X-Debug-Cf-Lon": "8.68", "X-Debug-Cf-Colo": "FRA" } as const;

const positive = (value: unknown, fallback: number): number =>
  typeof value === "number" && Number.isFinite(value) && value > 0 ? Math.floor(value) : fallback;

const record = (value: unknown): Json => (typeof value === "object" && value !== null && !Array.isArray(value) ? (value as Json) : {});

export function atlasWorkloadOf(raw: unknown): AtlasWorkload {
  const source = record(raw);
  const entries = Object.entries(ATLAS_DEFAULTS).map(([key, fallback]) => [key, positive(source[key], fallback)] as const);
  return Object.fromEntries(entries) as AtlasWorkload;
}

export function catchupWorkloadOf(raw: unknown): CatchupWorkload {
  const source = record(raw);
  return { offlineCatchupDocs: positive(source["offlineCatchupDocs"], 25), timeoutMs: positive(source["timeoutMs"], 25_000) };
}

const now = (): number => performance.now();
const delay = (ms: number): Promise<void> => new Promise((resolve) => setTimeout(resolve, ms));

const round = (value: number, places = 3): number => {
  const factor = 10 ** places;
  return Math.round(value * factor) / factor;
};

const percentile = (sorted: readonly number[], p: number): number => {
  if (sorted.length === 0) {
    return 0;
  }
  const index = Math.min(sorted.length - 1, Math.max(0, Math.ceil((p / 100) * sorted.length) - 1));
  return sorted[index] ?? 0;
};

export function statRow(
  feature: string,
  name: string,
  samples: readonly number[],
  totalMs: number,
  ops: number,
  unit: string,
  extra: Record<string, number | string> = {},
): FeatureBenchRow {
  const sorted = [...samples].sort((a, b) => a - b);
  const count = sorted.length;
  const mean = count > 0 ? sorted.reduce((acc, v) => acc + v, 0) / count : 0;
  const variance = count > 1 ? sorted.reduce((acc, v) => acc + (v - mean) ** 2, 0) / (count - 1) : 0;
  const seconds = Math.max(totalMs / 1000, 1e-6);
  const stat = (value: number): number | null => (count > 0 ? round(value, 3) : null);
  return {
    feature,
    name,
    status: "ok",
    ops,
    totalMs: round(totalMs, 2),
    opsPerSec: round(ops / seconds, 1),
    unit,
    minMs: stat(sorted[0] ?? 0),
    meanMs: stat(mean),
    maxMs: stat(sorted[count - 1] ?? 0),
    stddevMs: stat(Math.sqrt(variance)),
    p50Ms: stat(percentile(sorted, 50)),
    p95Ms: count >= 20 ? round(percentile(sorted, 95), 3) : null,
    p99Ms: count >= 100 ? round(percentile(sorted, 99), 3) : null,
    mbPerSec: null,
    extra: { samples: count, ...extra },
  };
}

export function failedStatRow(feature: string, name: string, error: unknown): FeatureBenchRow {
  return {
    feature,
    name,
    status: "failed",
    ops: 0,
    totalMs: 0,
    opsPerSec: 0,
    unit: "ops",
    minMs: null,
    meanMs: null,
    maxMs: null,
    stddevMs: null,
    p50Ms: null,
    p95Ms: null,
    p99Ms: null,
    mbPerSec: null,
    extra: {},
    error: error instanceof Error ? error.message : String(error),
  };
}

function check(condition: boolean, message: string): asserts condition {
  if (!condition) {
    throw new Error(`atlas assertion failed: ${message}`);
  }
}

async function getJson(url: string, headers: Readonly<Record<string, string>> = {}): Promise<{ res: Response; body: Json }> {
  const res = await fetch(url, { headers, signal: AbortSignal.timeout(5_000) });
  if (res.status !== 200) {
    const detail = await res.text();
    throw new Error(`GET ${url} -> ${res.status}: ${detail.slice(0, 300)}`);
  }
  return { res, body: record(await res.json()) };
}

async function edgeGet(atlas: WorkerdAtlas, route: string, headers: Readonly<Record<string, string>>, timeoutMs = 10_000): Promise<Response> {
  const res = await fetch(`${atlas.edgeUrl}${route}`, { headers, signal: AbortSignal.timeout(timeoutMs) });
  await res.arrayBuffer();
  return res;
}

const b64urlBytes = (value: string): Uint8Array<ArrayBuffer> => new Uint8Array(Buffer.from(value, "base64url"));
const b64urlJson = (value: string): Json => record(JSON.parse(Buffer.from(value, "base64url").toString("utf8")));

type PinKey = { readonly key: CryptoKey; readonly kid: string };

async function importPinKey(atlas: WorkerdAtlas): Promise<PinKey> {
  const { body } = await getJson(`${atlas.atlasUrl}/keys`);
  const keys = body["keys"];
  check(Array.isArray(keys) && keys.length >= 1, "JWKS must expose at least one pin signing key");
  const jwk = record(keys[0]);
  check(jwk["kty"] === "EC" && jwk["crv"] === "P-256" && jwk["alg"] === "ES256", `JWKS key must be EC P-256 ES256, got ${JSON.stringify(jwk)}`);
  check(typeof jwk["x"] === "string" && typeof jwk["y"] === "string" && typeof jwk["kid"] === "string", "JWKS key must carry x, y and kid");
  const key = await crypto.subtle.importKey(
    "jwk",
    { kty: "EC", crv: "P-256", x: jwk["x"], y: jwk["y"] },
    { name: "ECDSA", namedCurve: "P-256" },
    false,
    ["verify"],
  );
  return { key, kid: jwk["kid"] };
}

async function verifyPin(pin: PinKey, token: string, expected: { project: string; database: string; region: string; url: string }): Promise<void> {
  const parts = token.split(".");
  check(parts.length === 3, "pin must be a compact JWS with 3 segments");
  const [headerPart, payloadPart, sigPart] = parts as [string, string, string];
  const header = b64urlJson(headerPart);
  check(header["alg"] === "ES256" && header["kid"] === pin.kid, `pin header alg/kid mismatch: ${JSON.stringify(header)}`);
  const signature = b64urlBytes(sigPart);
  check(signature.length === 64, `ES256 signature must be 64 bytes, got ${signature.length}`);
  const signed = new TextEncoder().encode(`${headerPart}.${payloadPart}`);
  const valid = await crypto.subtle.verify({ name: "ECDSA", hash: "SHA-256" }, pin.key, signature, signed);
  check(valid, "pin ES256 signature did not verify against /atlas/keys");
  const claims = b64urlJson(payloadPart);
  const iat = claims["iat"];
  const exp = claims["exp"];
  check(claims["project"] === expected.project, `pin project ${String(claims["project"])}`);
  check(claims["database"] === expected.database, `pin database ${String(claims["database"])}`);
  check(claims["region"] === expected.region, `pin region ${String(claims["region"])}`);
  check(claims["url"] === expected.url, `pin url ${String(claims["url"])}`);
  check(typeof iat === "number" && typeof exp === "number" && exp > iat, `pin exp ${String(exp)} must exceed iat ${String(iat)}`);
  check(exp > Date.now() / 1000, "pin already expired");
}

type RegionState = { readonly updated: number; readonly gruHealth: string };

async function regionState(atlas: WorkerdAtlas): Promise<RegionState> {
  const { body } = await getJson(`${atlas.atlasUrl}/regions`);
  const regions = Array.isArray(body["regions"]) ? body["regions"].map(record) : [];
  const gru = regions.find((entry) => entry["id"] === "gru");
  return { updated: typeof body["updated"] === "number" ? body["updated"] : 0, gruHealth: typeof gru?.["health"] === "string" ? gru["health"] : "missing" };
}

async function restoreTopology(atlas: WorkerdAtlas, cluster: BenchCluster, deadlineMs: number): Promise<number> {
  let publishes = 0;
  while (Date.now() < deadlineMs) {
    const state = await regionState(atlas);
    if (state.gruHealth === "ok") {
      return publishes;
    }
    const updated = Math.max(Math.floor(Date.now() / 1000), state.updated + 1);
    await atlas.publish({ topology: atlas.buildTopology(cluster.gruInfo, cluster.fraInfo, updated) });
    publishes++;
    await delay(1_000);
  }
  throw new Error("gru did not return to health=ok in /atlas/regions before the recovery deadline");
}

async function preflight(atlas: WorkerdAtlas): Promise<void> {
  await getJson(`${atlas.atlasUrl}/health`);
  await getJson(`${atlas.atlasUrl}/ready`);
  const regions = await getJson(`${atlas.atlasUrl}/regions`);
  const regionList = Array.isArray(regions.body["regions"]) ? regions.body["regions"].map(record) : [];
  check(regionList.length === 2, `/atlas/regions must list 2 regions, got ${regionList.length}`);
  check(regionList.every((entry) => entry["health"] === "ok"), `/atlas/regions health ${JSON.stringify(regionList.map((e) => e["health"]))}`);
  check(["HIT", "MISS"].includes(regions.res.headers.get("x-terrascale-cache") ?? ""), "/atlas/regions must send X-TerraScale-Cache");
  const services = await getJson(`${atlas.atlasUrl}/services`);
  const ids = (Array.isArray(services.body["services"]) ? services.body["services"].map(record) : []).map((s) => s["id"]);
  check(ids.includes("terrascale") && ids.includes("docs"), `/atlas/services must list terrascale and docs, got ${JSON.stringify(ids)}`);
}

async function createCollection(tenant: Tenant, name: string): Promise<string> {
  const base = `/projects/${tenant.projectId}/databases/${tenant.mainDb}`;
  await expectApi(tenant.url, "POST", `${base}/collections`, tenant.apiKey, 201, { name, mode: "Schemaless" });
  return `${base}/collections/${name}`;
}

export async function runAtlasBenchmarks(
  atlas: WorkerdAtlas,
  cluster: BenchCluster,
  tenant: Tenant,
  workload: AtlasWorkload,
): Promise<FeatureRunnerReport> {
  const startedAt = new Date().toISOString();
  console.log(`\n▶ workerd-atlas (${atlas.workerdVersion}) Worker Atlas & Edge benchmarks`);
  const benchmarks: FeatureBenchRow[] = [];
  const projectId = tenant.projectId;
  const database = tenant.mainDb;
  const feature = "atlas_workerd";

  const runOne = async (name: string, fn: () => Promise<FeatureBenchRow>): Promise<void> => {
    try {
      const row = await fn();
      console.log(
        `  ${feature.padEnd(14)} ${name.padEnd(30)} ${String(row.opsPerSec).padStart(9)} ${row.unit}/s  p50 ${row.p50Ms}ms  p95 ${row.p95Ms ?? "-"}ms`,
      );
      benchmarks.push(row);
    } catch (error) {
      console.log(`  ${feature.padEnd(14)} ${name.padEnd(30)} FAILED ${error instanceof Error ? error.message : String(error)}`);
      benchmarks.push(failedStatRow(feature, name, error));
    }
  };
  const report = (): FeatureRunnerReport => ({
    sdk: "workerd-atlas",
    runtime: { name: "workerd", version: atlas.workerdVersion.replace(/^workerd\s+/, "") },
    startedAt,
    finishedAt: new Date().toISOString(),
    benchmarks,
  });

  try {
    await preflight(atlas);
  } catch (error) {
    console.log(`  ${feature.padEnd(14)} ${"atlas_preflight".padEnd(30)} FAILED ${error instanceof Error ? error.message : String(error)}`);
    benchmarks.push(failedStatRow(feature, "atlas_preflight", error));
    return report();
  }

  await runOne("atlas_publish_do", async () => {
    const runs = workload.publishRuns;
    const samples: number[] = [];
    const baseVersion = Math.floor(Date.now() / 1000);
    const started = now();
    for (let i = 0; i < runs; i++) {
      const t0 = now();
      const res = await atlas.publish({
        placements: [{ project: projectId, database: `bench_place_${i}`, region: i % 2 === 0 ? "gru" : "fra", updated: baseVersion + i + 1 }],
      });
      samples.push(now() - t0);
      const placements = Array.isArray(res["placements"]) ? res["placements"].map(record) : [];
      check(placements[0]?.["result"] === "updated", `placement ${i} result was ${String(placements[0]?.["result"] ?? "missing")}`);
    }
    return statRow(feature, "atlas_publish_do", samples, now() - started, runs, "publishes");
  });

  await runOne("atlas_publish_reject", async () => {
    const samples: number[] = [];
    const started = now();
    const nowTs = String(Math.floor(Date.now() / 1000));
    const placementBody = JSON.stringify({ placements: [{ project: projectId, database: "reject_probe", region: "gru", updated: Number(nowTs) }] });
    const badSig = randomBytes(64).toString("base64url");
    const staleTs = String(Number(nowTs) - 400);
    const invalidTopology = JSON.stringify({ topology: { updated: Number(nowTs), regions: [], services: [] } });
    const cases: readonly { label: string; body: string; ts: string; sig: () => Promise<string>; status: number; code: string }[] = [
      { label: "bad signature", body: placementBody, ts: nowTs, sig: async () => badSig, status: 401, code: "invalid_signature" },
      { label: "stale timestamp", body: placementBody, ts: staleTs, sig: () => atlas.signPublish(placementBody, staleTs), status: 401, code: "invalid_signature" },
      { label: "invalid topology", body: invalidTopology, ts: nowTs, sig: () => atlas.signPublish(invalidTopology, nowTs), status: 400, code: "invalid_topology" },
    ];
    for (const entry of cases) {
      const signature = await entry.sig();
      const t0 = now();
      const res = await atlas.publishRaw(entry.body, entry.ts, signature);
      samples.push(now() - t0);
      check(res.status === entry.status, `${entry.label}: expected ${entry.status}, got ${res.status} ${res.text.slice(0, 200)}`);
      const code = record(record(JSON.parse(res.text))["error"])["code"];
      check(code === entry.code, `${entry.label}: expected error.code ${entry.code}, got ${String(code)}`);
    }
    return statRow(feature, "atlas_publish_reject", samples, now() - started, cases.length, "rejects", { cases: cases.length });
  });

  await runOne("atlas_discovery_kv", async () => {
    const total = workload.discoveryRequests;
    const workers = Math.max(1, Math.min(workload.discoveryConcurrency, total));
    let next = 0;
    let hits = 0;
    const samples: number[] = [];
    const started = now();
    await Promise.all(
      Array.from({ length: workers }, async () => {
        while (next < total) {
          next++;
          const t0 = now();
          const res = await fetch(`${atlas.atlasUrl}/discovery`, { signal: AbortSignal.timeout(5_000) });
          check(res.status === 200, `/atlas/discovery status ${res.status}`);
          const body = record(await res.json());
          samples.push(now() - t0);
          const regions = Array.isArray(body["regions"]) ? body["regions"] : [];
          check(body["closest"] === "gru" && regions.length === 2, `/atlas/discovery closest=${String(body["closest"])} regions=${regions.length}`);
          const cache = res.headers.get("x-terrascale-cache");
          check(cache === "HIT" || cache === "MISS", `/atlas/discovery X-TerraScale-Cache=${cache ?? "null"}`);
          if (cache === "HIT") {
            hits++;
          }
        }
      }),
    );
    return statRow(feature, "atlas_discovery_kv", samples, now() - started, samples.length, "reqs", { workers, cacheHits: hits });
  });

  await runOne("atlas_resolve_pin", async () => {
    await atlas.publish({ placements: [{ project: projectId, database, region: "gru", updated: Math.floor(Date.now() / 1000) + 10 }] });
    const pinKey = await importPinKey(atlas);
    const expected = { project: projectId, database, region: "gru", url: cluster.gruInfo.url };
    const total = workload.resolveRequests;
    const workers = Math.max(1, Math.min(workload.resolveConcurrency, total));
    let next = 0;
    const pins: string[] = [];
    const samples: number[] = [];
    const route = `${atlas.atlasUrl}/resolve?project=${encodeURIComponent(projectId)}&database=${encodeURIComponent(database)}`;
    const started = now();
    await Promise.all(
      Array.from({ length: workers }, async () => {
        while (next < total) {
          next++;
          const t0 = now();
          const res = await fetch(route, { signal: AbortSignal.timeout(5_000) });
          check(res.status === 200, `/atlas/resolve status ${res.status}`);
          const body = record(await res.json());
          samples.push(now() - t0);
          check(body["region"] === "gru" && typeof body["pin"] === "string", `resolve region=${String(body["region"])}`);
          pins.push(body["pin"]);
        }
      }),
    );
    const totalMs = now() - started;
    for (const pin of pins) {
      await verifyPin(pinKey, pin, expected);
    }
    return statRow(feature, "atlas_resolve_pin", samples, totalMs, samples.length, "pins", { workers, verifiedPins: pins.length });
  });

  await runOne("atlas_edge_geo_steer", async () => {
    const count = workload.geoSteerRequests;
    const samples: number[] = [];
    const started = now();
    for (let i = 0; i < count; i++) {
      const wantGru = i % 2 === 0;
      const t0 = now();
      const res = await edgeGet(atlas, "/ready", wantGru ? GRU_HEADERS : FRA_HEADERS, 5_000);
      samples.push(now() - t0);
      const served = res.headers.get("x-terrascale-region");
      check(res.status === 200 && served === (wantGru ? "gru" : "fra"), `geo steer expected ${wantGru ? "gru" : "fra"}, got ${res.status} ${served ?? "null"}`);
    }
    return statRow(feature, "atlas_edge_geo_steer", samples, now() - started, count, "reqs");
  });

  await runOne("atlas_edge_region_pin", async () => {
    const count = Math.max(2, workload.geoSteerRequests);
    const samples: number[] = [];
    const started = now();
    for (let i = 0; i < count; i++) {
      const pinFra = i % 2 === 0;
      const headers = pinFra ? { ...GRU_HEADERS, "X-TerraScale-Region": "fra" } : { ...FRA_HEADERS, "X-TerraScale-Region": "gru" };
      const t0 = now();
      const res = await edgeGet(atlas, "/ready", headers, 5_000);
      samples.push(now() - t0);
      const served = res.headers.get("x-terrascale-region");
      const want = pinFra ? "fra" : "gru";
      check(res.status === 200 && served === want, `region pin ${want} overrode geo? got ${res.status} ${served ?? "null"}`);
      check(res.headers.get("x-terrascale-failover") === null, "region pin must not fail over");
    }
    return statRow(feature, "atlas_edge_region_pin", samples, now() - started, count, "reqs");
  });

  await runOne("atlas_edge_concurrent_writes", async () => {
    const collection = await createCollection(tenant, `edge_writes_${randomBytes(3).toString("hex")}`);
    const total = workload.edgeConcurrentTotal;
    const workers = Math.max(1, Math.min(workload.edgeConcurrentWriters, total));
    let next = 0;
    const samples: number[] = [];
    const started = now();
    await Promise.all(
      Array.from({ length: workers }, async () => {
        while (next < total) {
          const i = next++;
          const t0 = now();
          const res = await fetch(`${atlas.edgeUrl}${collection}/documents`, {
            method: "POST",
            headers: { ...GRU_HEADERS, "X-TerraScale-Region": "gru", authorization: `Bearer ${tenant.apiKey}`, "content-type": "application/json" },
            body: JSON.stringify({ id: `ew_${String(i).padStart(5, "0")}`, seq: i, note: "edge concurrent write" }),
            signal: AbortSignal.timeout(15_000),
          });
          const detail = await res.text();
          samples.push(now() - t0);
          check(res.status === 201, `edge write ${i} -> ${res.status} ${detail.slice(0, 200)}`);
          check(res.headers.get("x-terrascale-region") === "gru", `edge write ${i} served by ${res.headers.get("x-terrascale-region") ?? "null"}`);
        }
      }),
    );
    const totalMs = now() - started;
    const stored = await expectApi(tenant.url, "POST", `${collection}/query`, tenant.apiKey, 200, { limit: Math.min(total, 1000) });
    const ids = itemIds(stored);
    check(ids.length === Math.min(total, 1000), `gru-1 holds ${ids.length} of ${total} edge writes`);
    return statRow(feature, "atlas_edge_concurrent_writes", samples, totalMs, total, "writes", { workers });
  });

  await runOne("atlas_edge_sse_proxy", async () => {
    const collection = await createCollection(tenant, `edge_sse_${randomBytes(3).toString("hex")}`);
    const count = workload.edgeSdkWrites;
    const stream = await openEventStream(`${atlas.edgeUrl}${collection}/events`, tenant.apiKey, { headers: GRU_HEADERS });
    try {
      check(stream.headers.get("x-terrascale-region") === "gru", `SSE served by ${stream.headers.get("x-terrascale-region") ?? "null"}`);
      check((stream.headers.get("cache-control") ?? "").includes("no-cache"), "edge SSE must send Cache-Control: no-cache");
      const seen = (): Set<string> => new Set(stream.events.map(eventDocumentId).filter((id): id is string => id !== null));
      let primed = false;
      for (let attempt = 0; attempt < 3 && !primed; attempt++) {
        const id = `prime_${attempt}`;
        await expectApi(tenant.url, "POST", `${collection}/documents`, tenant.apiKey, 201, { id, prime: true });
        primed = await stream.until(() => seen().has(id), 5_000, "SSE primer").then(() => true, () => false);
      }
      check(primed, "SSE stream through /edge never delivered the primer event");
      const samples: number[] = [];
      const started = now();
      for (let i = 0; i < count; i++) {
        const id = `sse_${String(i).padStart(5, "0")}`;
        const t0 = now();
        await expectApi(tenant.url, "POST", `${collection}/documents`, tenant.apiKey, 201, { id, seq: i });
        await stream.until(() => seen().has(id), 10_000, `SSE event ${id}`);
        samples.push(now() - t0);
      }
      return statRow(feature, "atlas_edge_sse_proxy", samples, now() - started, count, "events", { events: stream.events.length });
    } finally {
      stream.close();
    }
  });

  let degradedSeenAt = 0;
  await cluster.stopNode(cluster.gru);
  try {
    await runOne("atlas_edge_failover_detect", async () => {
      const samples: number[] = [];
      const started = now();
      for (const colo of [GRU_HEADERS, EZE_HEADERS]) {
        for (let attempt = 0; attempt < 3; attempt++) {
          const t0 = now();
          const res = await edgeGet(atlas, "/ready", colo);
          samples.push(now() - t0);
          const served = res.headers.get("x-terrascale-region");
          const failover = res.headers.get("x-terrascale-failover") ?? "";
          check(res.status === 200 && served === "fra", `${colo["X-Debug-Cf-Colo"]} attempt ${attempt + 1}: ${res.status} region=${served ?? "null"}`);
          check(failover.split(",").includes("gru"), `${colo["X-Debug-Cf-Colo"]} attempt ${attempt + 1}: X-TerraScale-Failover=${failover || "absent"}`);
        }
      }
      const probesMs = now() - started;
      const deadline = Date.now() + 15_000;
      let state = await regionState(atlas);
      while (state.gruHealth !== "down" && Date.now() < deadline) {
        await delay(200);
        state = await regionState(atlas);
      }
      check(state.gruHealth === "down", `2-colo quorum did not mark gru down (health=${state.gruHealth})`);
      degradedSeenAt = Date.now();
      return statRow(feature, "atlas_edge_failover_detect", samples, probesMs, samples.length, "probes", {
        colos: 2,
        quorumMs: round(now() - started, 1),
        primaryDown: "gru",
      });
    });

    await runOne("atlas_edge_failover_steady", async () => {
      const probes = workload.failoverProbes;
      const samples: number[] = [];
      const started = now();
      for (let i = 0; i < probes; i++) {
        const t0 = now();
        const res = await edgeGet(atlas, "/ready", GRU_HEADERS);
        samples.push(now() - t0);
        const served = res.headers.get("x-terrascale-region");
        const failover = res.headers.get("x-terrascale-failover");
        check(res.status === 200 && served === "fra", `steady probe ${i}: ${res.status} region=${served ?? "null"}`);
        check(failover === null, `steady probe ${i} retried a failed region: ${failover ?? ""}`);
      }
      return statRow(feature, "atlas_edge_failover_steady", samples, now() - started, probes, "probes", { servedBy: "fra" });
    });

    await runOne("atlas_edge_recovery", async () => {
      const started = now();
      await cluster.ensureRunning(cluster.gru, 30_000);
      const readyMs = now() - started;
      const holdEnds = (degradedSeenAt > 0 ? degradedSeenAt : Date.now()) + DEGRADE_HOLD_MS + 500;
      if (Date.now() < holdEnds) {
        await delay(holdEnds - Date.now());
      }
      const publishes = await restoreTopology(atlas, cluster, Date.now() + 30_000);
      const samples: number[] = [];
      let served = "";
      for (let i = 0; i < 50 && served !== "gru"; i++) {
        const t0 = now();
        const res = await edgeGet(atlas, "/ready", GRU_HEADERS);
        samples.push(now() - t0);
        served = res.headers.get("x-terrascale-region") ?? "";
        if (served !== "gru") {
          await delay(200);
        }
      }
      check(served === "gru", `traffic did not steer back to gru (last region ${served || "null"})`);
      const recoveryMs = now() - started;
      return statRow(feature, "atlas_edge_recovery", samples, recoveryMs, 1, "recoveries", {
        gruReadyMs: round(readyMs, 1),
        recoveryMs: round(recoveryMs, 1),
        republishes: publishes,
        probes: samples.length,
      });
    });
  } finally {
    await cluster.ensureRunning(cluster.gru, 30_000);
    await restoreTopology(atlas, cluster, Date.now() + DEGRADE_HOLD_MS + 20_000).catch((error: unknown) => {
      console.log(`  topology restore failed: ${error instanceof Error ? error.message : String(error)}`);
    });
  }

  return report();
}

export async function runOfflineCatchup(cluster: BenchCluster, tenant: Tenant, workload: CatchupWorkload): Promise<FeatureBenchRow> {
  const feature = "replication";
  const name = "repl_offline_catchup";
  try {
    const docs = workload.offlineCatchupDocs;
    const base = `/projects/${tenant.projectId}/databases/${tenant.replDb}`;
    const collection = `catchup_${randomBytes(3).toString("hex")}`;
    await expectApi(cluster.gruInfo.url, "POST", `${base}/collections`, tenant.apiKey, 201, { name: collection, mode: "Schemaless" });
    await cluster.stopNode(cluster.fra);
    let restartAt = 0;
    let readyAt = 0;
    try {
      const writeStarted = now();
      for (let i = 0; i < docs; i++) {
        await expectApi(cluster.gruInfo.url, "POST", `${base}/collections/${collection}/documents`, tenant.apiKey, 201, {
          id: `off_${String(i).padStart(5, "0")}`,
          seq: i,
        });
      }
      const writeMs = now() - writeStarted;
      restartAt = now();
      await cluster.ensureRunning(cluster.fra, 30_000);
      readyAt = now();
      const deadline = Date.now() + workload.timeoutMs;
      let seen = 0;
      let polls = 0;
      while (Date.now() < deadline) {
        polls++;
        const res = await apiCall(cluster.fraInfo.url, "POST", `${base}/collections/${collection}/query`, tenant.apiKey, { limit: Math.min(docs + 10, 1000) });
        seen = res.status === 200 ? itemIds(res.json).filter((id) => id.startsWith("off_")).length : 0;
        if (seen >= docs) {
          break;
        }
        await delay(25);
      }
      const convergedAt = now();
      check(seen >= docs, `fra-1 served ${seen} of ${docs} docs within ${workload.timeoutMs}ms of restart`);
      const totalMs = convergedAt - restartAt;
      const row = statRow(feature, name, [totalMs], totalMs, docs, "docs", {
        docs,
        writeWhileOfflineMs: round(writeMs, 1),
        restartToReadyMs: round(readyAt - restartAt, 1),
        readyToConvergedMs: round(convergedAt - readyAt, 1),
        polls,
      });
      console.log(`  ${feature.padEnd(14)} ${name.padEnd(30)} converged ${docs} docs in ${round(totalMs, 1)}ms (ready→converged ${round(convergedAt - readyAt, 1)}ms)`);
      return row;
    } finally {
      await cluster.ensureRunning(cluster.fra, 30_000);
    }
  } catch (error) {
    console.log(`  ${feature.padEnd(14)} ${name.padEnd(30)} FAILED ${error instanceof Error ? error.message : String(error)}`);
    return failedStatRow(feature, name, error);
  }
}
