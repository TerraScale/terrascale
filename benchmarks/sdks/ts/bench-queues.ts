import fs from "node:fs";
import path from "node:path";
import { createClient } from "terrascale";
import { check, emit, latencyResult, log, must, now, runtimeInfo, sleep, type BenchResult } from "./common.ts";

type Payload = {
  tag: string;
  id: string;
  pad: string;
};

type QueueStatsWire = {
  name: string;
  ready: number;
  delayed: number;
  inFlight: number;
  dead: number;
  enqueued: number;
  acknowledged: number;
};

type DeliveryWire = {
  id: string;
  lease: string;
  body: Payload;
  attempt: number;
  enqueuedAt: string;
  expiresAt: string;
};

type AckBatchWire = {
  acknowledged: number;
  lost: string[];
};

type ScenarioDef = {
  readonly op: string;
  readonly concurrency: number;
  readonly batchSize: number;
  readonly waitMs?: number;
};

type QueueConfig = {
  readonly runs: number;
  readonly warmupSeconds: number;
  readonly measureSeconds: number;
  readonly payloadBytes: number[];
  readonly variants: ("http" | "sdk")[];
  readonly scenarios: Record<string, ScenarioDef>;
};

type RunMetrics = {
  readonly ops: number;
  readonly totalMs: number;
  readonly opsPerSec: number;
  readonly cpuMs: number;
  readonly samples: number[];
  readonly acked: number;
  readonly verified: number;
};

type SampleCap = {
  readonly values: number[];
  count: number;
};

const MAX_SAMPLES = 10_000;
const MAX_PREFILL = 80_000;

function newSamples(): SampleCap {
  return { values: [], count: 0 };
}

function recordSample(cap: SampleCap, ms: number): void {
  cap.count++;
  if (cap.values.length < MAX_SAMPLES) {
    cap.values.push(ms);
  } else {
    const slot = cap.count % MAX_SAMPLES;
    if (slot < cap.values.length) {
      cap.values[slot] = ms;
    }
  }
}

function padForBytes(targetBytes: number): string {
  const sample: Payload = { tag: "qbench", id: "00000000", pad: "" };
  const overhead = Buffer.byteLength(JSON.stringify(sample), "utf8");
  const need = targetBytes - overhead;
  check(need >= 0, `payloadBytes ${targetBytes} smaller than envelope ${overhead}`);
  return "x".repeat(need);
}

function formatSeq(seq: number): string {
  return String(seq).padStart(8, "0");
}

function cpuNowMs(): number {
  const u = process.cpuUsage();
  return (u.user + u.system) / 1000;
}

function requiredEnv(name: string): string {
  const v = process.env[name];
  if (v === undefined || v.length === 0) {
    throw new Error(`missing environment variable ${name}`);
  }
  return v;
}

function loadConfig(): {
  url: string;
  apiKey: string;
  projectId: string;
  database: string;
  sdkLabel: string;
  runs: number;
  warmupSeconds: number;
  measureSeconds: number;
  payloads: number[];
  variants: ("http" | "sdk")[];
  scenarios: [string, ScenarioDef][];
} {
  const workloadPath = process.env["TS_BENCH_WORKLOAD"] ?? path.resolve(import.meta.dirname, "..", "workload.json");
  const workload = JSON.parse(fs.readFileSync(workloadPath, "utf8")) as { queues: QueueConfig };
  const qc = workload.queues;
  const runs = Number(process.env["TS_QUEUE_RUNS"] ?? qc.runs);
  const warmupSeconds = Number(process.env["TS_QUEUE_WARMUP_SECONDS"] ?? qc.warmupSeconds);
  const measureSeconds = Number(process.env["TS_QUEUE_MEASURE_SECONDS"] ?? qc.measureSeconds);
  const payloadsEnv = process.env["TS_QUEUE_PAYLOADS"];
  const payloads = payloadsEnv ? payloadsEnv.split(",").map((s) => Number(s.trim())).filter((n) => n > 0) : qc.payloadBytes;
  const variantsEnv = process.env["TS_QUEUE_VARIANTS"];
  const variants = (variantsEnv ? variantsEnv.split(",").map((s) => s.trim()) : qc.variants) as ("http" | "sdk")[];
  const onlyEnv = process.env["TS_QUEUE_ONLY"] ?? process.env["TS_BENCH_ONLY"] ?? "";
  const only = onlyEnv.trim().length > 0 ? new Set(onlyEnv.split(",").map((s) => s.trim())) : null;
  const scenarios = Object.entries(qc.scenarios).filter(([name]) => only === null || only.has(name));
  return {
    url: requiredEnv("TS_URL").replace(/\/+$/, ""),
    apiKey: requiredEnv("TS_KEY"),
    projectId: requiredEnv("TS_PROJECT"),
    database: requiredEnv("TS_DB"),
    sdkLabel: process.env["TS_BENCH_SDK"] ?? (typeof (globalThis as { Bun?: unknown }).Bun !== "undefined" ? "ts-bun" : "ts-node"),
    runs,
    warmupSeconds,
    measureSeconds,
    payloads,
    variants,
    scenarios,
  };
}

class PlainQueueHttp {
  readonly #base: string;
  readonly #headers: Record<string, string>;
  readonly #getHeaders: Record<string, string>;

  constructor(baseUrl: string, apiKey: string, projectId: string, database: string, queue: string) {
    this.#base = `${baseUrl}/projects/${encodeURIComponent(projectId)}/databases/${encodeURIComponent(database)}/queues/${encodeURIComponent(queue)}`;
    this.#headers = {
      authorization: `Bearer ${apiKey}`,
      "content-type": "application/json",
      accept: "application/json",
    };
    this.#getHeaders = {
      authorization: `Bearer ${apiKey}`,
      accept: "application/json",
    };
  }

  async send(body: Payload): Promise<{ id: string; duplicate: boolean }> {
    const res = await fetch(`${this.#base}/send`, {
      method: "POST",
      headers: this.#headers,
      body: JSON.stringify({ body }),
    });
    if (!res.ok) {
      throw new Error(`http send ${res.status}: ${await res.text()}`);
    }
    return (await res.json()) as { id: string; duplicate: boolean };
  }

  async sendBatch(bodies: Payload[]): Promise<{ messages: { id: string; duplicate: boolean }[] }> {
    const messages = new Array<{ body: Payload }>(bodies.length);
    for (let i = 0; i < bodies.length; i++) {
      messages[i] = { body: bodies[i] as Payload };
    }
    const res = await fetch(`${this.#base}/batch`, {
      method: "POST",
      headers: this.#headers,
      body: JSON.stringify({ messages }),
    });
    if (!res.ok) {
      throw new Error(`http batch ${res.status}: ${await res.text()}`);
    }
    return (await res.json()) as { messages: { id: string; duplicate: boolean }[] };
  }

  async receive(limit = 1, waitMs = 0): Promise<DeliveryWire[]> {
    const res = await fetch(`${this.#base}/receive`, {
      method: "POST",
      headers: this.#headers,
      body: JSON.stringify({ limit, waitMs }),
    });
    if (!res.ok) {
      throw new Error(`http receive ${res.status}: ${await res.text()}`);
    }
    const data = (await res.json()) as { messages: DeliveryWire[] };
    return data.messages;
  }

  async ack(id: string, lease: string): Promise<void> {
    const res = await fetch(`${this.#base}/ack`, {
      method: "POST",
      headers: this.#headers,
      body: JSON.stringify({ id, lease }),
    });
    if (!res.ok) {
      throw new Error(`http ack ${res.status}: ${await res.text()}`);
    }
    await res.text();
  }

  async ackBatch(messages: { id: string; lease: string }[]): Promise<AckBatchWire> {
    const res = await fetch(`${this.#base}/ack/batch`, {
      method: "POST",
      headers: this.#headers,
      body: JSON.stringify({ messages }),
    });
    if (!res.ok) {
      throw new Error(`http ack/batch ${res.status}: ${await res.text()}`);
    }
    return (await res.json()) as AckBatchWire;
  }

  async stats(): Promise<QueueStatsWire> {
    const res = await fetch(this.#base, { method: "GET", headers: this.#getHeaders });
    if (!res.ok) {
      throw new Error(`http stats ${res.status}: ${await res.text()}`);
    }
    return (await res.json()) as QueueStatsWire;
  }

  async deleteForce(): Promise<void> {
    const res = await fetch(`${this.#base}?force=true`, { method: "DELETE", headers: this.#getHeaders });
    if (!res.ok && res.status !== 404) {
      throw new Error(`http delete ${res.status}: ${await res.text()}`);
    }
    await res.text();
  }
}

async function prefillQueue(http: PlainQueueHttp, count: number, pad: string): Promise<void> {
  let sent = 0;
  while (sent < count) {
    const size = Math.min(250, count - sent);
    const batch: Payload[] = new Array(size);
    for (let i = 0; i < size; i++) {
      batch[i] = { tag: "qbench", id: formatSeq(sent + i), pad };
    }
    await http.sendBatch(batch);
    sent += size;
  }
}

function verifyBody(body: Payload, pad: string, seen: Uint8Array, expectedCount: number): void {
  check(body.tag === "qbench", `unexpected tag: ${body.tag}`);
  check(body.pad === pad, `payload mismatch len=${body.pad.length} expected=${pad.length}`);
  const seq = Number(body.id);
  check(Number.isInteger(seq) && seq >= 0 && seq < expectedCount, `out-of-range seq: ${body.id}`);
  check(seen[seq] === 0, `duplicate seq: ${seq}`);
  seen[seq] = 1;
}

async function drainAndVerify(http: PlainQueueHttp, expectedCount: number, pad: string, seen?: Uint8Array): Promise<number> {
  const tracker = seen ?? new Uint8Array(expectedCount);
  let verified = 0;
  let acked = 0;
  if (seen !== undefined) {
    for (let i = 0; i < seen.length; i++) {
      if (seen[i] === 1) {
        verified++;
      }
    }
  }
  let empty = 0;
  while (acked < expectedCount) {
    const batch = await http.receive(100, 0);
    if (batch.length === 0) {
      empty++;
      if (empty > 20) {
        break;
      }
      await sleep(5);
      continue;
    }
    empty = 0;
    const refs = new Array<{ id: string; lease: string }>(batch.length);
    for (let i = 0; i < batch.length; i++) {
      const m = batch[i] as DeliveryWire;
      verifyBody(m.body, pad, tracker, expectedCount);
      verified++;
      refs[i] = { id: m.id, lease: m.lease };
    }
    const ackedRes = await http.ackBatch(refs);
    check(ackedRes.lost.length === 0, `drain lost ${ackedRes.lost.length} leases`);
    acked += ackedRes.acknowledged;
  }
  check(verified === expectedCount, `drain verified ${verified}, expected ${expectedCount}`);
  return acked;
}

async function assertEmptyStats(http: PlainQueueHttp, expected: number, label: string): Promise<void> {
  const stats = await http.stats();
  check(stats.enqueued === expected, `${label}: enqueued ${stats.enqueued} != ${expected}`);
  check(stats.acknowledged === expected, `${label}: acknowledged ${stats.acknowledged} != ${expected}`);
  check(stats.ready === 0 && stats.inFlight === 0 && stats.dead === 0, `${label}: leftover ready=${stats.ready} inFlight=${stats.inFlight} dead=${stats.dead}`);
}

type RunnerClient = {
  readonly url: string;
  readonly apiKey: string;
  readonly projectId: string;
  readonly database: string;
};

async function runSingle(
  rc: RunnerClient,
  queueName: string,
  variant: "http" | "sdk",
  def: ScenarioDef,
  payloadBytes: number,
  pad: string,
  measureMs: number,
  warmupMs: number,
): Promise<RunMetrics> {
  const http = new PlainQueueHttp(rc.url, rc.apiKey, rc.projectId, rc.database, queueName);
  const client = createClient({ url: rc.url, apiKey: rc.apiKey });
  const sdk = client.db(rc.projectId, rc.database).queue<Payload>(queueName);
  await http.deleteForce();

  const warmHttp = new PlainQueueHttp(rc.url, rc.apiKey, rc.projectId, rc.database, `${queueName}_w`);
  const warmSdk = client.db(rc.projectId, rc.database).queue<Payload>(`${queueName}_w`);
  await warmHttp.deleteForce();

  const sendOne = async (target: "http" | "sdk", isWarm: boolean, body: Payload): Promise<void> => {
    if (target === "http") {
      await (isWarm ? warmHttp : http).send(body);
    } else {
      must(await (isWarm ? warmSdk : sdk).send(body), "sdk send");
    }
  };

  if (def.op === "send_single") {
    const warmEnd = now() + warmupMs;
    let wseq = 0;
    await Promise.all(
      Array.from({ length: def.concurrency }, async () => {
        while (now() < warmEnd) {
          await sendOne(variant, true, { tag: "qbench", id: formatSeq(wseq++), pad });
        }
      }),
    );
    await warmHttp.deleteForce();
    let nextSeq = 0;
    const deadline = now() + measureMs;
    const samples = newSamples();
    const cpu0 = cpuNowMs();
    const t0 = now();
    await Promise.all(
      Array.from({ length: def.concurrency }, async () => {
        while (now() < deadline) {
          const seq = nextSeq++;
          const body: Payload = { tag: "qbench", id: formatSeq(seq), pad };
          const s0 = now();
          await sendOne(variant, false, body);
          recordSample(samples, now() - s0);
        }
      }),
    );
    const totalMs = now() - t0;
    const cpuMs = cpuNowMs() - cpu0;
    const sent = nextSeq;
    const acked = await drainAndVerify(http, sent, pad);
    await assertEmptyStats(http, sent, `${queueName}`);
    await http.deleteForce();
    return { ops: sent, totalMs, opsPerSec: sent / (totalMs / 1000), cpuMs, samples: samples.values, acked, verified: sent };
  }

  if (def.op === "send_batch") {
    const warmEnd = now() + warmupMs;
    let wseq = 0;
    while (now() < warmEnd) {
      const batch: Payload[] = new Array(def.batchSize);
      for (let i = 0; i < def.batchSize; i++) {
        batch[i] = { tag: "qbench", id: formatSeq(wseq++), pad };
      }
      if (variant === "http") {
        await warmHttp.sendBatch(batch);
      } else {
        must(await warmSdk.sendBatch(batch.map((body) => ({ body }))), "sdk sendBatch");
      }
    }
    await warmHttp.deleteForce();
    let sent = 0;
    const deadline = now() + measureMs;
    const samples = newSamples();
    const cpu0 = cpuNowMs();
    const t0 = now();
    while (now() < deadline) {
      const base = sent;
      const batch: Payload[] = new Array(def.batchSize);
      for (let i = 0; i < def.batchSize; i++) {
        batch[i] = { tag: "qbench", id: formatSeq(base + i), pad };
      }
      const s0 = now();
      if (variant === "http") {
        await http.sendBatch(batch);
      } else {
        must(await sdk.sendBatch(batch.map((body) => ({ body }))), "sdk sendBatch");
      }
      recordSample(samples, now() - s0);
      sent += def.batchSize;
    }
    const totalMs = now() - t0;
    const cpuMs = cpuNowMs() - cpu0;
    const acked = await drainAndVerify(http, sent, pad);
    await assertEmptyStats(http, sent, `${queueName}`);
    await http.deleteForce();
    return { ops: sent, totalMs, opsPerSec: sent / (totalMs / 1000), cpuMs, samples: samples.values, acked, verified: sent };
  }

  if (def.op === "receive_ack") {
    const warmCount = Math.min(2000, Math.max(200, def.concurrency * 20));
    await prefillQueue(warmHttp, warmCount, pad);
    const w0 = now();
    let wDone = 0;
    await Promise.all(
      Array.from({ length: def.concurrency }, async () => {
        while (true) {
          if (variant === "http") {
            const msgs = await warmHttp.receive(1, 0);
            if (msgs.length === 0) {
              break;
            }
            const m = msgs[0] as DeliveryWire;
            await warmHttp.ack(m.id, m.lease);
          } else {
            const msgs = must(await warmSdk.receive({ limit: 1, waitMs: 0 }), "sdk recv");
            if (msgs.length === 0) {
              break;
            }
            const m = msgs[0]!;
            must(await m.ack(), "sdk ack");
          }
          wDone++;
        }
      }),
    );
    const wRate = Math.max(50, wDone / Math.max(0.05, (now() - w0) / 1000));
    await warmHttp.deleteForce();

    const total = Math.max(def.concurrency * 10, Math.min(MAX_PREFILL, Math.ceil(wRate * (measureMs / 1000) * 1.1)));
    await prefillQueue(http, total, pad);
    const seen = new Uint8Array(total);
    let verified = 0;
    let acked = 0;
    const samples = newSamples();
    const cpu0 = cpuNowMs();
    const t0 = now();
    await Promise.all(
      Array.from({ length: def.concurrency }, async () => {
        while (true) {
          const s0 = now();
          if (variant === "http") {
            const msgs = await http.receive(1, 0);
            if (msgs.length === 0) {
              break;
            }
            const m = msgs[0] as DeliveryWire;
            verifyBody(m.body, pad, seen, total);
            await http.ack(m.id, m.lease);
          } else {
            const msgs = must(await sdk.receive({ limit: 1, waitMs: 0 }), "sdk recv");
            if (msgs.length === 0) {
              break;
            }
            const m = msgs[0]!;
            verifyBody(m.body, pad, seen, total);
            must(await m.ack(), "sdk ack");
          }
          recordSample(samples, now() - s0);
          verified++;
          acked++;
        }
      }),
    );
    const totalMs = now() - t0;
    const cpuMs = cpuNowMs() - cpu0;
    check(verified === total && acked === total, `${queueName}: got ${verified}/${total}`);
    await assertEmptyStats(http, total, `${queueName}`);
    await http.deleteForce();
    return { ops: acked, totalMs, opsPerSec: acked / (totalMs / 1000), cpuMs, samples: samples.values, acked, verified };
  }

  if (def.op === "consume") {
    const warmCount = Math.min(4000, Math.max(300, def.concurrency * 30));
    await prefillQueue(warmHttp, warmCount, pad);
    const w0 = now();
    if (variant === "http") {
      await consumePlainHttp(warmHttp, def.concurrency, warmCount, () => {});
    } else {
      must(await warmSdk.consume(() => {}, { concurrency: def.concurrency, maxMessages: warmCount, waitMs: 5000 }), "sdk warm consume");
    }
    const wRate = Math.max(100, warmCount / Math.max(0.05, (now() - w0) / 1000));
    await warmHttp.deleteForce();

    const total = Math.max(def.concurrency * 20, Math.min(MAX_PREFILL, Math.ceil(wRate * (measureMs / 1000) * 1.1)));
    await prefillQueue(http, total, pad);
    const seen = new Uint8Array(total);
    let verified = 0;
    let acked = 0;
    const samples = newSamples();
    const cpu0 = cpuNowMs();
    const t0 = now();
    if (variant === "http") {
      acked = await consumePlainHttp(http, def.concurrency, total, (body, elapsed) => {
        verifyBody(body, pad, seen, total);
        verified++;
        recordSample(samples, elapsed);
      });
    } else {
      const summary = must(
        await sdk.consume(
          (msg) => {
            verifyBody(msg.body, pad, seen, total);
            verified++;
          },
          { concurrency: def.concurrency, maxMessages: total, waitMs: 5000 },
        ),
        "sdk consume",
      );
      acked = summary.acknowledged;
    }
    const totalMs = now() - t0;
    const cpuMs = cpuNowMs() - cpu0;
    check(verified === total && acked === total, `${queueName}: verified=${verified} acked=${acked} total=${total}`);
    await assertEmptyStats(http, total, `${queueName}`);
    await http.deleteForce();
    return { ops: acked, totalMs, opsPerSec: acked / (totalMs / 1000), cpuMs, samples: samples.values, acked, verified };
  }

  if (def.op === "wakeup") {
    const waitMs = def.waitMs ?? 20_000;
    const warmIters = Math.max(5, Math.min(20, Math.ceil(warmupMs / 25)));
    for (let i = 0; i < warmIters; i++) {
      const consumer =
        variant === "http"
          ? warmHttp.receive(1, waitMs)
          : warmSdk.receive({ limit: 1, waitMs }).then((r) => must(r, "sdk wake warm"));
      await sleep(5);
      await warmHttp.send({ tag: "qbench", id: formatSeq(i), pad });
      const msgs = await consumer;
      check(msgs.length === 1, "wakeup warm empty");
      if (variant === "http") {
        const m = msgs[0] as DeliveryWire;
        await warmHttp.ack(m.id, m.lease);
      } else {
        must(await (msgs[0] as { ack: () => Promise<{ ok: true; data: unknown } | { ok: false; error: { code: string; message: string } }> }).ack(), "sdk wake warm ack");
      }
    }
    await warmHttp.deleteForce();

    const deadline = now() + measureMs;
    const maxIters = 1000;
    const seen = new Uint8Array(maxIters);
    let count = 0;
    let totalWakeMs = 0;
    const samples = newSamples();
    const cpu0 = cpuNowMs();
    while (now() < deadline && count < maxIters) {
      const body: Payload = { tag: "qbench", id: formatSeq(count), pad };
      const consumer =
        variant === "http"
          ? http.receive(1, waitMs)
          : sdk.receive({ limit: 1, waitMs }).then((r) => must(r, "sdk wake"));
      await sleep(5);
      const tSend = now();
      await http.send(body);
      const msgs = await consumer;
      const wakeMs = now() - tSend;
      check(msgs.length === 1, `wakeup got ${msgs.length}`);
      if (variant === "http") {
        const m = msgs[0] as DeliveryWire;
        verifyBody(m.body, pad, seen, maxIters);
        await http.ack(m.id, m.lease);
      } else {
        const m = msgs[0] as { body: Payload; ack: () => Promise<{ ok: true; data: unknown } | { ok: false; error: { code: string; message: string } }> };
        verifyBody(m.body, pad, seen, maxIters);
        must(await m.ack(), "sdk wake ack");
      }
      recordSample(samples, wakeMs);
      totalWakeMs += wakeMs;
      count++;
    }
    const cpuMs = cpuNowMs() - cpu0;
    await assertEmptyStats(http, count, `${queueName}`);
    await http.deleteForce();
    return { ops: count, totalMs: totalWakeMs, opsPerSec: count / (totalWakeMs / 1000), cpuMs, samples: samples.values, acked: count, verified: count };
  }

  throw new Error(`unknown queue op ${def.op}`);
}

async function consumePlainHttp(
  http: PlainQueueHttp,
  concurrency: number,
  maxMessages: number,
  onMessage: (body: Payload, elapsedMs: number) => void,
): Promise<number> {
  let received = 0;
  let acked = 0;
  const running = new Set<Promise<void>>();
  const ackBuf: { id: string; lease: string }[] = [];
  let flushScheduled = false;
  let flushing: Promise<void> | null = null;

  const flushAcks = async (): Promise<void> => {
    flushScheduled = false;
    while (ackBuf.length > 0) {
      const batch = ackBuf.splice(0, 250);
      const res = await http.ackBatch(batch);
      check(res.lost.length === 0, `plain http consume lost ${res.lost.length} leases`);
      acked += res.acknowledged;
    }
  };

  const scheduleFlush = (): void => {
    if (flushScheduled) {
      return;
    }
    flushScheduled = true;
    queueMicrotask(() => {
      if (flushing === null) {
        flushing = flushAcks().finally(() => {
          flushing = null;
          if (ackBuf.length > 0) {
            scheduleFlush();
          }
        });
      }
    });
  };

  while (received < maxMessages) {
    if (running.size >= concurrency) {
      await Promise.race(running);
      continue;
    }
    const room = Math.min(concurrency - running.size, maxMessages - received);
    const msgs = await http.receive(room, 5000);
    for (const m of msgs) {
      received++;
      const s0 = now();
      const task = Promise.resolve().then(() => {
        onMessage(m.body, now() - s0);
        ackBuf.push({ id: m.id, lease: m.lease });
        if (ackBuf.length >= 250) {
          if (flushing === null) {
            flushing = flushAcks().finally(() => {
              flushing = null;
            });
          }
        } else {
          scheduleFlush();
        }
      }).finally(() => {
        running.delete(task);
      });
      running.add(task);
    }
  }
  await Promise.all(running);
  if (flushing !== null) {
    await flushing;
  }
  await flushAcks();
  return acked;
}

function summarize(
  scenarioName: string,
  def: ScenarioDef,
  payloadBytes: number,
  variant: "http" | "sdk",
  runs: RunMetrics[],
): BenchResult {
  const rates = runs.map((r) => r.opsPerSec).sort((a, b) => a - b);
  const medianRate = rates[Math.floor(rates.length / 2)] ?? 0;
  const totalOps = runs.reduce((sum, r) => sum + r.ops, 0);
  const totalMs = runs.reduce((sum, r) => sum + r.totalMs, 0);
  const totalCpu = runs.reduce((sum, r) => sum + r.cpuMs, 0);
  const totalAcked = runs.reduce((sum, r) => sum + r.acked, 0);
  const totalVerified = runs.reduce((sum, r) => sum + r.verified, 0);
  const allSamples = runs.flatMap((r) => r.samples);
  const name = `${scenarioName}_${payloadBytes}b_${variant}`;
  const res = latencyResult(name, "real", allSamples, totalMs, totalOps, "msgs", {
    scenario: scenarioName,
    payloadBytes,
    variant,
    concurrency: def.concurrency,
    batchSize: def.batchSize,
    runs: runs.length,
    msgs: totalOps,
    acked: totalAcked,
    verified: totalVerified,
    cpuMsTotal: Math.round(totalCpu * 100) / 100,
    cpuMsPerMsg: Math.round((totalCpu / Math.max(1, totalOps)) * 10000) / 10000,
    allocBytesPerMsg: -1,
    medianOpsPerSec: Math.round(medianRate * 10) / 10,
    minOpsPerSec: Math.round((rates[0] ?? 0) * 10) / 10,
    maxOpsPerSec: Math.round((rates[rates.length - 1] ?? 0) * 10) / 10,
    runOpsPerSec: runs.map((r) => r.opsPerSec.toFixed(1)).join(","),
  });
  return { ...res, opsPerSec: Math.round(medianRate * 10) / 10 };
}

async function main(): Promise<number> {
  const cfg = loadConfig();
  const runtime = runtimeInfo();
  const startedAt = new Date().toISOString();
  const rc: RunnerClient = { url: cfg.url, apiKey: cfg.apiKey, projectId: cfg.projectId, database: cfg.database };
  log(`[${cfg.sdkLabel}] queue bench ${runtime.name} ${runtime.version} -> ${cfg.url} (runs=${cfg.runs}, measure=${cfg.measureSeconds}s, warmup=${cfg.warmupSeconds}s)`);
  const results: BenchResult[] = [];
  for (const [scenarioName, def] of cfg.scenarios) {
    for (const payloadBytes of cfg.payloads) {
      const pad = padForBytes(payloadBytes);
      const buckets: Record<"http" | "sdk", RunMetrics[]> = { http: [], sdk: [] };
      for (let r = 0; r < cfg.runs; r++) {
        const order = r % 2 === 0 ? cfg.variants : [...cfg.variants].reverse();
        for (const variant of order) {
          const queueName = `q_${scenarioName}_${payloadBytes}_${variant}_${r}`;
          const m = await runSingle(rc, queueName, variant, def, payloadBytes, pad, cfg.measureSeconds * 1000, cfg.warmupSeconds * 1000);
          buckets[variant].push(m);
          log(`  run ${r + 1}/${cfg.runs} ${scenarioName}_${payloadBytes}b_${variant}: ${m.opsPerSec.toFixed(1)} msg/s  cpu=${(m.cpuMs / Math.max(1, m.ops)).toFixed(4)}ms/msg  msgs=${m.ops}`);
        }
      }
      for (const variant of cfg.variants) {
        const row = summarize(scenarioName, def, payloadBytes, variant, buckets[variant]);
        log(`=> ${row.name.padEnd(34)} med ${String(row.opsPerSec).padStart(9)} msg/s  p50 ${row.p50Ms}ms  p95 ${row.p95Ms}ms  p99 ${row.p99Ms}ms  cpu ${row.extra["cpuMsPerMsg"]}ms/msg`);
        results.push(row);
      }
    }
  }
  emit({ sdk: cfg.sdkLabel, suite: "bench", runtime, startedAt, finishedAt: new Date().toISOString(), benchmarks: results, e2e: null });
  return 0;
}

process.exitCode = await main().catch((error: unknown) => {
  log(error instanceof Error ? (error.stack ?? error.message) : String(error));
  return 1;
});
