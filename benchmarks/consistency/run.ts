import { type HttpClient } from "../../e2e/src/http.ts";
import { startStrongCluster, waitFor } from "../../e2e/src/strong-cluster.ts";

const seconds = Number(process.env["BENCH_SECONDS"] ?? 4);
const inRegionMs = Number(process.env["BENCH_IN_REGION_ONE_WAY_MS"] ?? 0.4);
const acrossMs = Number(process.env["BENCH_ACROSS_ONE_WAY_MS"] ?? 90);
const cluster = await startStrongCluster(["gru", "gru", "sjc"], (from, to) => (from === to ? inRegionMs : acrossMs));
const token = cluster.tenant.key;
const modes = process.env["BENCH_DEFAULT_ONLY"] === undefined ? [["fast", "eventual", "default"], ["sure", "strong", "strong"]] as const : [["fast", "eventual", "default"]] as const;
const quantile = (sorted: readonly number[], q: number): string => sorted[Math.min(sorted.length - 1, Math.floor(sorted.length * q))]!.toFixed(1);

async function must(client: HttpClient, method: string, path: string, json?: unknown): Promise<void> {
  await waitFor(`${method} ${path}`, 30_000, async () => {
    const res = await client.send(method, path, { token, ...(json === undefined ? {} : { json }) });
    if (res.status >= 300) throw new Error(`${res.status} ${res.text}`);
  });
}

async function measure(label: string, clients: readonly HttpClient[], request: (client: HttpClient, worker: number, n: number) => Promise<{ status: number }>): Promise<void> {
  const times: number[] = [];
  let failed = 0;
  const end = performance.now() + seconds * 1_000;
  await Promise.all(clients.map(async (client, worker) => {
    for (let n = 0; performance.now() < end; n++) {
      const start = performance.now();
      const res = await request(client, worker, n);
      if (res.status < 300) times.push(performance.now() - start);
      else failed++;
    }
  }));
  times.sort((a, b) => a - b);
  console.log(`${label.padEnd(58)} p50 ${quantile(times, 0.5).padStart(7)} ms  p95 ${quantile(times, 0.95).padStart(7)} ms  ${(times.length / seconds).toFixed(0).padStart(6)}/s  failed ${failed}`);
}

try {
  const [first, second, far] = cluster.clients as [HttpClient, HttpClient, HttpClient];
  for (const [name, consistency] of modes) {
    await must(first, "POST", "/databases", { name, regions: ["gru", "sjc"], consistency });
    await must(first, "POST", `/databases/${name}/collections`, { name: "items", mode: "Schema", fields: [{ name: "n", type: "Whole" }] });
    for (let i = 0; i < 16; i++) await must(first, "POST", `/databases/${name}/collections/items/documents`, { id: `d${i}`, n: 0 });
    for (const client of cluster.clients) await must(client, "GET", `/databases/${name}/collections/items/documents/d15`);
  }
  const strong = modes.length === 2;
  if (strong && await cluster.ownerOf("sure") !== "gru-1") await cluster.move("sure", "gru-1");
  const patch = (db: string) => (c: HttpClient, w: number, n: number) => c.send("PATCH", `/databases/${db}/collections/items/documents/d${w}`, { token, json: { n } });
  const read = (db: string) => (c: HttpClient, w: number) => c.get(`/databases/${db}/collections/items/documents/d${w}`, { token });
  const order = (db: string) => (c: HttpClient, w: number, n: number) => c.post(`/databases/${db}/transactions`, { operations: [
    { op: "Update", collection: "items", id: `d${w}`, data: { n } }, { op: "Create", collection: "items", data: { n } }, { op: "Create", collection: "items", data: { n } },
  ] }, { token });
  console.log(`simulated one way: ${inRegionMs} ms in a region, ${acrossMs} ms between regions; ${seconds} s per row`);
  if (strong) await must(first, "PATCH", "/databases/sure/collections/items/documents/d0", { n: 0 });
  for (const [db, , mode] of modes) {
    await measure(`${mode} write, 1 client, owner's server`, [first], patch(db));
    await measure(`${mode} write, 1 client, other server in the region`, [second], patch(db));
    await measure(`${mode} write, 1 client, other region`, [far], patch(db));
    await measure(`${mode} write, 16 clients, owner's server`, Array.from({ length: 16 }, () => first), patch(db));
    await measure(`${mode} transaction of 3, 1 client, owner's server`, [first], order(db));
    await measure(`${mode} read, 1 client, owner's server`, [first], read(db));
    await measure(`${mode} read, 1 client, other server in the region`, [second], read(db));
    await measure(`${mode} read, 1 client, other region`, [far], read(db));
  }
  if (strong) {
    await cluster.nodes[1]!.stop();
    await must(first, "PATCH", "/databases/sure/collections/items/documents/d0", { n: 0 });
    await measure("strong write, 1 client, second copy in the other region", [first], patch("sure"));
  }
} finally {
  await cluster.stop();
}
