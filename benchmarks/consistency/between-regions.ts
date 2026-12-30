import type { HttpClient } from "../../e2e/src/http.ts";
import { startStrongCluster, waitFor } from "../../e2e/src/strong-cluster.ts";

const seconds = Number(process.env["BENCH_SECONDS"] ?? 12);
const cluster = await startStrongCluster(["gru", "gru", "sjc", "sjc"], (from, to) => (from === to ? 0.4 : 90));
const token = cluster.tenant.key;
const pause = (ms: number): Promise<void> => new Promise((resolve) => setTimeout(resolve, ms));

try {
  const near = cluster.clients[0] as HttpClient;
  const far = cluster.clients[2] as HttpClient;
  for (const mode of ["eventual", "regional"]) {
    const base = `/databases/${mode}/collections`;
    const must = (client: HttpClient, method: string, path: string, json?: unknown): Promise<void> => waitFor(`${method} ${path}`, 60_000, async () => {
      const res = await client.send(method, path, { token, ...(json === undefined ? {} : { json }) });
      if (res.status >= 300 && res.status !== 409) throw new Error(`${res.status} ${res.text}`);
    });
    await must(near, "POST", "/databases", { name: mode, regions: ["gru", "sjc"], consistency: mode });
    await must(near, "POST", base, { name: "items", mode: "Schema", fields: [{ name: "n", type: "Whole" }] });
    for (const client of cluster.clients) await must(client, "PUT", `${base}/items/documents/warm`, { n: 0 });
    const times: number[] = [];
    let busy = true;
    const writers = [near, far].map(async (client, w) => {
      for (let n = 0; busy; n++) {
        await client.send("PUT", `${base}/items/documents/w${w}-${n % 50}`, { token, json: { n } });
        await pause(20);
      }
    });
    const end = performance.now() + seconds * 1_000;
    await Promise.all(Array.from({ length: 4 }, async (_, k) => {
      for (let n = 0; performance.now() < end; n++) {
        const path = `${base}/items/documents/probe-${k}-${n}`;
        await must(near, "PUT", path, { n });
        const start = performance.now();
        while ((await far.get(path, { token })).status !== 200 && performance.now() - start < 20_000) await pause(5);
        times.push(performance.now() - start);
      }
    }));
    busy = false;
    await Promise.all(writers);
    times.sort((a, b) => a - b);
    console.log(`${mode.padEnd(9)} seen in the other region: p50 ${times[Math.floor(times.length * 0.5)]!.toFixed(0)} ms  p95 ${times[Math.floor(times.length * 0.95)]!.toFixed(0)} ms  max ${times.at(-1)!.toFixed(0)} ms  samples ${times.length}`);
  }
} finally {
  await cluster.stop();
}
