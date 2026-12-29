import { createHash } from "node:crypto";
import { Connection, type Reply } from "./client.ts";
import type { ServerNode, Snapshot } from "./node.ts";

export type Result = {
  readonly name: string;
  readonly operations: number;
  readonly concurrency: number;
  readonly p50Ms: number;
  readonly p99Ms: number;
  readonly perSecond: number;
  readonly perCoreSecond: number;
  readonly cpuUs: number;
  readonly instructions: number;
  readonly allocated: number;
  readonly diskBytes: number;
  readonly responseBytes?: number;
  readonly snapshotOpens?: number;
  readonly gen0: number;
  readonly pauseMsPerSecond: number;
  readonly contention: number;
  readonly jitted: number;
  readonly digest: string;
};

export type Load = {
  readonly name: string;
  readonly concurrency: number;
  readonly operations: number;
  readonly warmup: number;
  readonly request: (index: number) => Buffer;
  readonly status: number;
  readonly digest?: (reply: Reply) => string | Buffer;
  readonly deferDigest?: boolean;
};

const windows = 5;

export const median = (values: readonly number[]): number => {
  const sorted = [...values].sort((a, b) => a - b);
  const middle = Math.floor(sorted.length / 2);
  return sorted.length === 0 ? 0 : sorted.length % 2 === 1 ? (sorted[middle] ?? 0) : ((sorted[middle - 1] ?? 0) + (sorted[middle] ?? 0)) / 2;
};

const percentile = (sorted: readonly number[], ratio: number): number =>
  sorted[Math.min(sorted.length - 1, Math.max(0, Math.ceil(sorted.length * ratio) - 1))] ?? 0;

export type Sample = { readonly operations: number; readonly before: readonly Snapshot[]; readonly after: readonly Snapshot[]; readonly wallMs: number };

const sum = (sample: Sample, pick: (snapshot: Snapshot) => number): number =>
  sample.after.reduce((total, snapshot) => total + pick(snapshot), 0) - sample.before.reduce((total, snapshot) => total + pick(snapshot), 0);

export function summarize(name: string, concurrency: number, latencies: number[], samples: readonly Sample[], digest: string): Result {
  const sorted = latencies.sort((a, b) => a - b);
  const perOperation = (pick: (snapshot: Snapshot) => number): number => median(samples.map((sample) => sum(sample, pick) / sample.operations));
  const total = (pick: (snapshot: Snapshot) => number): number => samples.reduce((all, sample) => all + sum(sample, pick), 0);
  const operations = samples.reduce((all, sample) => all + sample.operations, 0);
  const cpuMs = total((snapshot) => snapshot.userMs + snapshot.systemMs);
  return {
    name,
    operations,
    concurrency,
    p50Ms: percentile(sorted, 0.5),
    p99Ms: percentile(sorted, 0.99),
    perSecond: median(samples.map((sample) => (sample.operations / sample.wallMs) * 1_000)),
    perCoreSecond: cpuMs > 0 ? (operations / cpuMs) * 1_000 : 0,
    cpuUs: (cpuMs / operations) * 1_000,
    instructions: perOperation((snapshot) => snapshot.instructions),
    allocated: perOperation((snapshot) => snapshot.allocated),
    diskBytes: total((snapshot) => snapshot.writtenBytes) / operations,
    gen0: total((snapshot) => snapshot.gen0),
    pauseMsPerSecond: (total((snapshot) => snapshot.pauseMs) / samples.reduce((all, sample) => all + sample.wallMs, 0)) * 1_000,
    contention: total((snapshot) => snapshot.contention),
    jitted: total((snapshot) => snapshot.jitted),
    digest,
  };
}

export const snapshots = (nodes: readonly ServerNode[]): Promise<Snapshot[]> => Promise.all(nodes.map((node) => node.snapshot()));

export async function measure(url: string, nodes: readonly ServerNode[], load: Load): Promise<Result> {
  const connections = await Promise.all(Array.from({ length: load.concurrency }, () => Connection.open(url)));
  const drive = async (from: number, to: number, record?: (index: number, elapsed: number, reply: Reply) => void): Promise<void> => {
    let next = from;
    await Promise.all(connections.map(async (connection) => {
      while (next < to) {
        const index = next++;
        const payload = load.request(index);
        const started = performance.now();
        const reply = await connection.send(payload);
        const elapsed = performance.now() - started;
        if (reply.status !== load.status) {
          throw new Error(`${load.name} #${index}: ${reply.status} ${reply.body.toString("utf8", 0, 400)}`);
        }
        record?.(index, elapsed, reply);
      }
    }));
  };
  try {
    await drive(0, load.warmup);
    const latencies: number[] = [];
    const digests: string[] = [];
    const samples: Sample[] = [];
    let received = 0;
    const size = Math.ceil(load.operations / windows);
    for (let window = 0; window < windows; window++) {
      const from = load.warmup + window * size;
      const pending = load.deferDigest ? new Array<Reply>(size) : undefined;
      const before = await snapshots(nodes);
      const started = performance.now();
      await drive(from, from + size, (index, elapsed, reply) => {
        latencies.push(elapsed);
        received += reply.wireBytes;
        if (pending !== undefined) {
          pending[index - from] = reply;
        } else if (load.digest !== undefined) {
          digests[index - load.warmup] = createHash("sha1").update(load.digest(reply)).digest("base64");
        }
      });
      const wallMs = performance.now() - started;
      samples.push({ operations: size, before, after: await snapshots(nodes), wallMs });
      if (pending !== undefined && load.digest !== undefined) {
        for (const reply of pending) digests.push(createHash("sha1").update(load.digest(reply)).digest("base64"));
      }
    }
    const digest = load.digest === undefined ? "" : createHash("sha1").update(digests.join("")).digest("hex").slice(0, 16);
    return { ...summarize(load.name, load.concurrency, latencies, samples, digest), responseBytes: received / latencies.length };
  } finally {
    for (const connection of connections) {
      connection.close();
    }
  }
}
