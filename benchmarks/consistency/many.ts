import fs from "node:fs";
import { type HttpClient } from "../../e2e/src/http.ts";
import { startStrongCluster, waitFor } from "../../e2e/src/strong-cluster.ts";

const count = Number(process.env["BENCH_DATABASES"] ?? 1_000);
const mode = process.env["BENCH_MODE"] ?? "regional";
const idleSeconds = Number(process.env["BENCH_IDLE_SECONDS"] ?? 20);
const writeSeconds = Number(process.env["BENCH_SECONDS"] ?? 15);
const writesPerSecond = Number(process.env["BENCH_RATE"] ?? 50);
const memoryGiB = Number(process.env["BENCH_MEMORY_GIB"] ?? 4.75);
const quick = process.env["BENCH_QUICK"] !== undefined;
const cluster = await startStrongCluster(["gru", "gru"], undefined, {
  DOTNET_PROCESSOR_COUNT: "1",
  DOTNET_GCHeapHardLimit: `0x${Math.floor(memoryGiB * 0.75 * 2 ** 30).toString(16)}`,
});
const token = cluster.tenant.key;
const name = (n: number): string => `customer${n}`;
const seconds = (from: number): string => ((performance.now() - from) / 1000).toFixed(1);

async function forEach(limit: number, work: (n: number) => Promise<void>): Promise<void> {
  let next = 0;
  await Promise.all(Array.from({ length: limit }, async () => {
    while (next < count) await work(next++);
  }));
}

async function must(client: HttpClient, method: string, path: string, json: unknown): Promise<void> {
  await waitFor(`${method} ${path}`, 120_000, async () => {
    const res = await client.send(method, path, { token, json, timeoutMs: 30_000 });
    if (res.status >= 300 && !(res.status === 409 && res.text.includes(`"conflict"`))) throw new Error(`${res.status} ${res.text}`);
  });
}

function usage(): { cpu: number; memory: number }[] {
  return cluster.nodes.map((node) => {
    if (node.pid === undefined) return { cpu: 0, memory: 0 };
    const stat = fs.readFileSync(`/proc/${node.pid}/stat`, "utf8");
    const fields = stat.slice(stat.lastIndexOf(")") + 2).split(" ");
    const status = fs.readFileSync(`/proc/${node.pid}/status`, "utf8");
    const kib = (key: string): number => Number(new RegExp(`${key}:\\s+(\\d+)`).exec(status)?.[1] ?? 0);
    return { cpu: (Number(fields[11]) + Number(fields[12])) / 100, memory: (kib("VmRSS") + kib("VmSwap")) / 1024 };
  });
}

async function idle(label: string): Promise<void> {
  const before = usage();
  const start = performance.now();
  await new Promise((resolve) => setTimeout(resolve, idleSeconds * 1000));
  const elapsed = (performance.now() - start) / 1000;
  console.log(`${label.padEnd(34)} ${usage().map((now, i) => `${cluster.nodes[i]!.spec.name}: ${(((now.cpu - before[i]!.cpu) / elapsed) * 100).toFixed(1)} % of a processor, ${now.memory.toFixed(0)} MiB`).join("   ")}`);
}

async function writes(label: string, clients: readonly HttpClient[]): Promise<void> {
  const times: number[] = [];
  const running: Promise<void>[] = [];
  let failed = 0;
  const total = writeSeconds * writesPerSecond;
  const start = performance.now();
  for (let i = 0; i < total; i++) {
    const wait = start + (i * 1000) / writesPerSecond - performance.now();
    if (wait > 0) await new Promise((resolve) => setTimeout(resolve, wait));
    const sent = performance.now();
    running.push(clients[i % clients.length]!.send("PATCH", `/databases/${name(Math.floor(Math.random() * count))}/collections/items/documents/one`, { token, json: { n: i }, timeoutMs: 30_000 })
      .then((res) => { if (res.status < 300) times.push(performance.now() - sent); else failed++; }, () => { failed++; }));
  }
  await Promise.all(running);
  times.sort((a, b) => a - b);
  const at = (q: number): string => (times[Math.min(times.length - 1, Math.floor(times.length * q))] ?? 0).toFixed(1);
  console.log(`${label.padEnd(34)} p50 ${at(0.5)} ms  p95 ${at(0.95)} ms  p99 ${at(0.99)} ms  at ${writesPerSecond}/s  failed ${failed}`);
}

async function back(index: number, since: number): Promise<void> {
  const node = cluster.nodes[index]!;
  let last = "";
  let used = 0;
  await waitFor(`${node.spec.name} is ready`, 400_000, async () => {
    used = usage()[index]!.cpu;
    const res = await fetch(`${node.url}/ready`, { signal: AbortSignal.timeout(2_000) });
    const text = res.status === 200 ? "ready" : (await res.text()).replace(/"requestId":"[^"]*"/, "").slice(0, 260);
    if (text !== last) console.log(`  ${seconds(since)} s: ${text}`);
    last = text;
    if (res.status !== 200) throw new Error(text);
  }, 500);
  console.log(`${node.spec.name} ready again after ${seconds(since)} s and ${used.toFixed(0)} s of processor time`);
}

async function recovery(label: string, client: HttpClient, since: number): Promise<void> {
  const used: number[] = [];
  await Promise.all(Array.from({ length: 20 }, async () => {
    const n = Math.floor(Math.random() * count);
    await waitFor(`a write to ${name(n)}`, 120_000, async () => {
      const res = await client.send("PATCH", `/databases/${name(n)}/collections/items/documents/one`, { token, json: { n: -2 }, timeoutMs: 10_000 });
      if (res.status >= 300) throw new Error(`${res.status} ${res.text}`);
    }, 100);
    used.push(performance.now() - since);
  }));
  used.sort((a, b) => a - b);
  console.log(`${label.padEnd(34)} 20 databases in use take writes after ${(used[10]! / 1000).toFixed(1)} s (half) and ${(used[19]! / 1000).toFixed(1)} s (all)`);
  const times: number[] = [];
  await forEach(64, async (n) => {
    await waitFor(`a write to ${name(n)}`, 120_000, async () => {
      const res = await client.send("PATCH", `/databases/${name(n)}/collections/items/documents/one`, { token, json: { n: -1 }, timeoutMs: 10_000 });
      if (res.status >= 300) throw new Error(`${res.status} ${res.text}`);
    }, 100);
    times.push(performance.now() - since);
  });
  times.sort((a, b) => a - b);
  console.log(`${label.padEnd(34)} half of all databases take writes after ${(times[Math.floor(count / 2)]! / 1000).toFixed(1)} s, all after ${(times[count - 1]! / 1000).toFixed(1)} s`);
}

try {
  const [first, second] = cluster.clients as [HttpClient, HttpClient];
  console.log(`${count} ${mode} databases on two servers with one processor each`);
  if (!quick) await idle("no databases");
  let started = performance.now();
  await forEach(8, async (n) => {
    await must(first, "POST", "/databases", { name: name(n), regions: ["gru"], consistency: mode });
    await must(first, "POST", `/databases/${name(n)}/collections`, { name: "items", mode: "Schema", fields: [{ name: "n", type: "Whole" }] });
    await must(first, "PUT", `/databases/${name(n)}/collections/items/documents/one`, { n: 0 });
  });
  console.log(`created in ${seconds(started)} s`);
  await new Promise((resolve) => setTimeout(resolve, 15_000));
  if (!quick) {
    await idle("idle");
    await writes("writes across all databases", [first, second]);
    await idle("idle after writes");
  }
  started = performance.now();
  await cluster.nodes[0]!.stop();
  console.log(`gru-1 stopped in ${seconds(started)} s`);
  cluster.nodes[0]!.start();
  await Promise.all([back(0, started), recovery("planned restart of gru-1", second, started)]);
  await new Promise((resolve) => setTimeout(resolve, 15_000));
  await idle("idle after the restart");
  started = performance.now();
  await cluster.nodes[1]!.kill();
  cluster.nodes[1]!.start();
  await Promise.all([back(1, started), recovery("crash and return of gru-2", first, started)]);
} finally {
  await cluster.stop();
}
