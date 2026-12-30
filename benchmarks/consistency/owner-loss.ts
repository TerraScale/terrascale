import { startStrongCluster, waitFor } from "../../e2e/src/strong-cluster.ts";

const documents = Number(process.env["BENCH_DOCUMENTS"] ?? 300_000);
const cluster = await startStrongCluster(["gru", "gru", "gru"]);
const token = cluster.tenant.key;
const base = "/databases/big/collections";

try {
  const [first] = cluster.clients;
  const must = (method: string, path: string, json: unknown): Promise<void> => waitFor(`${method} ${path}`, 120_000, async () => {
    const res = await first!.send(method, path, { token, json, timeoutMs: 60_000 });
    if (res.status >= 300 && res.status !== 409) throw new Error(`${res.status} ${res.text}`);
  });
  await must("POST", "/databases", { name: "big", regions: ["gru"], consistency: process.env["BENCH_MODE"] ?? "strong" });
  await must("POST", base, { name: "items", mode: "Schema", fields: [{ name: "n", type: "Whole" }] });
  const started = performance.now();
  for (let n = 0; n < documents; n += 1000) {
    await must("POST", "/databases/big/transactions", { operations: Array.from({ length: 1000 }, (_, i) => ({ op: "Upsert", collection: "items", id: `d${n + i}`, data: { n: n + i } })) });
  }
  console.log(`${documents} documents written in ${((performance.now() - started) / 1000).toFixed(0)} s`);
  for (const client of cluster.clients) {
    await waitFor("every copy is current", 180_000, async () => {
      const res = await client.get(`${base}/items/documents/d${documents - 1}`, { token });
      if (res.status !== 200) throw new Error(res.text);
    });
  }
  await new Promise((resolve) => setTimeout(resolve, 25_000));
  const owner = await cluster.ownerOf("big");
  const index = cluster.nodes.findIndex((node) => node.spec.name === owner);
  await cluster.nodes[index]!.kill();
  const lost = performance.now();
  const living = cluster.clients.filter((_, i) => i !== index);
  await waitFor("a write after the loss", 400_000, async () => {
    const res = await living[0]!.send("PUT", `${base}/items/documents/after`, { token, json: { n: 1 }, timeoutMs: 10_000 });
    if (res.status >= 300) throw new Error(res.text);
  }, 50);
  console.log(`writes worked again ${((performance.now() - lost) / 1000).toFixed(1)} s after ${owner} was lost`);
} finally {
  await cluster.stop();
}
