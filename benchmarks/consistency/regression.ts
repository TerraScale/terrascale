import { spawn } from "node:child_process";
import { type HttpClient } from "../../e2e/src/http.ts";
import { startStrongCluster, waitFor } from "../../e2e/src/strong-cluster.ts";

const count = Number(process.env["BENCH_REQUESTS"] ?? 3000);
const label = process.env["BENCH_LABEL"] ?? "server";
const cluster = await startStrongCluster(["gru", "gru"]);
const token = cluster.tenant.key;
const client = cluster.clients[0]!;
const pid = cluster.nodes[0]!.pid!;
const base = "/databases/plain";

async function instructions(run: () => Promise<void>): Promise<number> {
  const perf = spawn("sudo", ["-n", "perf", "stat", "-x", ",", "-e", "instructions:u", "-p", String(pid)], { stdio: ["ignore", "ignore", "pipe"] });
  let text = "";
  perf.stderr.on("data", (chunk: Buffer) => { text += chunk.toString(); });
  await new Promise((resolve) => setTimeout(resolve, 300));
  await run();
  const closed = new Promise((resolve) => perf.once("exit", resolve));
  spawn("sudo", ["-n", "pkill", "-INT", "-f", `perf stat -x , -e instructions:u -p ${pid}`]);
  await closed;
  const line = text.split("\n").find((entry) => entry.includes("instructions"));
  return Number(line?.split(",")[0]);
}

async function batch(workers: number, total: number, request: (c: HttpClient, n: number) => Promise<{ status: number; text: string }>): Promise<number[]> {
  const times: number[] = [];
  let next = 0;
  await Promise.all(Array.from({ length: workers }, async () => {
    while (next < total) {
      const n = next++;
      const start = performance.now();
      const res = await request(client, n);
      if (res.status >= 300) throw new Error(`${res.status} ${res.text}`);
      times.push(performance.now() - start);
    }
  }));
  return times.sort((a, b) => a - b);
}

try {
  await waitFor("collection", 20_000, async () => {
    const res = await client.post(`${base}/collections`, { name: "items", mode: "Schema", fields: [{ name: "n", type: "Whole" }, { name: "t", type: "Text" }] }, { token });
    if (res.status !== 201 && res.status !== 409) throw new Error(res.text);
  });
  for (let i = 0; i < 64; i++) await client.post(`${base}/collections/items/documents`, { id: `d${i}`, n: i, t: "x" }, { token });
  let unique = 0;
  const every: [string, number, (c: HttpClient, n: number) => Promise<{ status: number; text: string }>][] = [
    ["insert", 1, (c) => c.post(`${base}/collections/items/documents`, { n: unique++, t: "hello" }, { token })],
    ["patch", 1, (c, n) => c.send("PATCH", `${base}/collections/items/documents/d${n % 64}`, { token, json: { n } })],
    ["patch x16", 16, (c, n) => c.send("PATCH", `${base}/collections/items/documents/d${n % 64}`, { token, json: { n } })],
    ["transaction of 3", 1, (c, n) => c.post(`${base}/transactions`, { operations: [{ op: "Update", collection: "items", id: `d${n % 64}`, data: { n } }, { op: "Create", collection: "items", data: { n } }, { op: "Create", collection: "items", data: { n } }] }, { token })],
    ["get", 1, (c, n) => c.get(`${base}/collections/items/documents/d${n % 64}`, { token })],
    ["query", 1, (c, n) => c.post(`${base}/collections/items/query`, { where: { op: "Eq", field: "n", value: n % 64 }, limit: 10 }, { token })],
    ["queue send", 1, (c, n) => c.post(`${base}/queues/bench/send`, { body: { n } }, { token })],
  ];
  const only = process.env["BENCH_ONLY"]?.split(",");
  const work = every.filter(([name]) => only === undefined || only.includes(name));
  for (const [, workers, request] of work) await batch(workers, count, request);
  await new Promise((resolve) => setTimeout(resolve, 1_500));
  for (const [name, workers, request] of work) {
    let times: number[] = [];
    const used = await instructions(async () => { times = await batch(workers, count, request); });
    console.log(["ROW", label, name, Math.round(used / count / 1000), times[Math.floor(times.length * 0.5)]!.toFixed(2), times[Math.floor(times.length * 0.95)]!.toFixed(2)].join("|"));
  }
} finally {
  await cluster.stop();
}
