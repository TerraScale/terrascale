import { spawn } from "node:child_process";
import fs from "node:fs";
import path from "node:path";
import { Api, decoded, encodeRequest } from "./client.ts";
import { measure, type Result } from "./measure.ts";
import type { ServerNode } from "./node.ts";
import { articleId, authorId, eventId, sizes, type Seed } from "./seed.ts";

async function countOpens(file: string, marker: string, run: () => Promise<Result>): Promise<Result> {
  const monitor = spawn("inotifywait", ["-m", "-e", "open,close_nowrite", "--format", "%e %w", file, marker], {
    env: { ...process.env, LC_ALL: "C" },
  });
  const failed = new Promise<never>((_, reject) => {
    monitor.once("error", reject);
    monitor.once("exit", () => reject(new Error("Snapshot file monitor exited early")));
  });
  const ready = new Promise<void>((resolve) => {
    let status = "";
    monitor.stderr.setEncoding("utf8");
    monitor.stderr.on("data", (chunk: string) => {
      status += chunk;
      if (status.includes("Watches established")) resolve();
    });
  });
  const waitFor = async (event: Promise<void>, label: string) => {
    let timer: ReturnType<typeof setTimeout> | undefined;
    const timeout = new Promise<never>((_, reject) => {
      timer = setTimeout(() => reject(new Error(`Snapshot file monitor timed out during ${label}`)), 10_000);
    });
    try {
      await Promise.race([event, failed, timeout]);
    } finally {
      clearTimeout(timer);
    }
  };
  let opened = 0;
  let closed = 0;
  let partial = "";
  const flushed = new Promise<void>((resolve) => {
    monitor.stdout.setEncoding("utf8");
    monitor.stdout.on("data", (data: string) => {
      const lines = (partial + data).split("\n");
      partial = lines.pop() ?? "";
      for (const line of lines) {
        if (line === `OPEN ${file}`) opened++;
        if (line.startsWith("CLOSE_NOWRITE") && line.endsWith(` ${file}`)) closed++;
        if (line === `OPEN ${marker}`) resolve();
      }
    });
  });
  try {
    await waitFor(ready, "startup");
    const result = await run();
    fs.closeSync(fs.openSync(marker, "r"));
    await waitFor(flushed, "flush");
    if (opened !== closed) throw new Error(`Unbalanced snapshot reads: ${opened} opens, ${closed} closes`);
    return { ...result, snapshotOpens: opened };
  } finally {
    monitor.kill();
  }
}

export async function coldReadCosts(node: ServerNode, seed: Seed, scale: number): Promise<Result[]> {
  const base = `/projects/${seed.projectId}/databases/shop`;
  const api = new Api(node.url, seed.token);
  const n = 5 * Math.ceil(90 * scale);
  if (n > Math.min(sizes.articles, sizes.events)) throw new Error("Reduce --scale to keep each pass distinct");
  const article = (i: number) => `articles/documents/${articleId((i * 7_919 + 13) % sizes.articles)}?select=title`;
  const event = (i: number) => `events/documents/${eventId((i * 7_919 + 13) % sizes.events)}?select=kind`;
  const passes = [
    ["article", article], ["article_repeat", article], ["event", event], ["event_repeat", event],
    ["article_return", article], ["event_return", event],
  ] as const;
  try {
    const eviction = await api.json(200, { method: "POST", path: `${base}/evict`, json: {} });
    if (eviction.tier !== "cold" || typeof eviction.s3Key !== "string") throw new Error("Expected a cold snapshot");
    const root = path.join(node.options.workDir, "s3");
    const [key] = fs.globSync(`**/${eviction.s3Key}`, { cwd: root });
    if (!key) throw new Error("Local snapshot was not found");
    const warmup = `${base}/collections/authors/documents/${authorId(0)}`;
    for (let i = 0; i < 100; i++) await api.expect(200, { method: "GET", path: warmup });
    const results: Result[] = [];
    for (const [name, lookup] of passes) {
      results.push(await countOpens(path.join(root, key), path.join(node.options.workDir, "seed.json"), () =>
        measure(node.url, [node], {
          name: `cold_read_cost_${name}`, warmup: 0, operations: n, concurrency: 1, status: 200, digest: decoded, deferDigest: true,
          request: i => encodeRequest({ method: "GET", path: `${base}/collections/${lookup(i)}`, token: seed.token }),
        })));
      const storage = await api.json(200, { method: "GET", path: `${base}/storage` });
      if (storage.tier !== "cold" || storage.localBytes !== 0) throw new Error("A cold read hydrated the database");
    }
    return results;
  } finally {
    api.close();
  }
}
