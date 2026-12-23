import { Connection, encodeRequest } from "./client.ts";
import { measure, median, snapshots, summarize, type Result, type Sample } from "./measure.ts";
import type { ServerNode } from "./node.ts";
import { articleId, category, sizes, tenantName, type Seed } from "./seed.ts";

const delay = (ms: number): Promise<void> => new Promise((resolve) => setTimeout(resolve, ms));

class LiveStream {
  #socket: Bun.Socket<undefined> | undefined;
  #tail = "";
  readonly #waits = new Map<string, () => void>();
  frames = 0;

  static async open(url: string, payload: Buffer): Promise<LiveStream> {
    const stream = new LiveStream();
    const target = new URL(url);
    const opened = stream.wait("\"reset\":true");
    stream.#socket = await Bun.connect({
      hostname: target.hostname,
      port: Number(target.port),
      socket: { data: (_, chunk) => stream.#receive(chunk.toString("latin1")) },
    });
    stream.#socket.write(payload);
    await opened;
    return stream;
  }

  wait(text: string): Promise<void> {
    return new Promise((resolve) => this.#waits.set(text, resolve));
  }

  close(): void {
    this.#socket?.terminate();
  }

  #receive(chunk: string): void {
    const text = this.#tail + chunk;
    for (const [needle, resolve] of this.#waits) {
      if (text.includes(needle)) {
        this.#waits.delete(needle);
        resolve();
      }
    }
    this.frames += chunk.split("event: live").length - 1;
    this.#tail = text.slice(-256);
  }
}

export async function readsBesideScans(url: string, nodes: readonly ServerNode[], seed: Seed, operations: number): Promise<Result> {
  const base = `/projects/${seed.projectId}/databases/shop/collections`;
  const scan = await Connection.open(url);
  let stop = false;
  const background = (async (): Promise<void> => {
    for (let index = 0; !stop; index++) {
      const reply = await scan.send(encodeRequest({
        method: "POST",
        path: `${base}/events/query`,
        token: seed.token,
        json: { where: { "meta.device": "desktop", amount: { gte: index % 500 } }, sort: [{ field: "amount", direction: "Desc" }], limit: 20 },
      }));
      if (reply.status !== 200) {
        throw new Error(`background scan ${reply.status} ${reply.body.toString("utf8", 0, 300)}`);
      }
    }
  })();
  try {
    return await measure(url, nodes, {
      name: "reads_beside_scan",
      concurrency: 8,
      warmup: Math.ceil(operations / 4),
      operations,
      status: 200,
      digest: (reply) => reply.body,
      request: (index) => encodeRequest({ method: "GET", path: `${base}/events/documents?limit=50&offset=${(index * 7) % 2_500}`, token: seed.token }),
    });
  } finally {
    stop = true;
    await background;
    scan.close();
  }
}

export async function liveFanout(url: string, nodes: readonly ServerNode[], seed: Seed, streamCount: number, writes: number, readUrl = url, name = "live_update"): Promise<Result> {
  const base = `/projects/${seed.projectId}/databases/shop`;
  const streams = await Promise.all(Array.from({ length: streamCount }, (_, index) =>
    LiveStream.open(readUrl, encodeRequest({
      method: "POST",
      path: `${base}/live`,
      token: seed.token,
      json: {
        queries: {
          list: { collection: "articles", where: { category: category(index) }, sort: [{ field: "score", direction: "Desc" }], limit: 50 },
          one: { collection: "articles", id: articleId(index) },
        },
      },
    }))));
  const writer = await Connection.open(url);
  const latencies: number[] = [];
  const samples: Sample[] = [];
  const patch = async (index: number): Promise<number> => {
    const target = index % streamCount;
    const value = 1_000_000 + index;
    const seen = (streams[target] as LiveStream).wait(`["data","views"],${value}`);
    const started = performance.now();
    const reply = await writer.send(encodeRequest({ method: "PATCH", path: `${base}/collections/articles/documents/${articleId(target)}`, token: seed.token, json: { views: value } }));
    if (reply.status !== 200) {
      throw new Error(`live patch ${reply.status} ${reply.body.toString("utf8", 0, 300)}`);
    }
    await seen;
    return performance.now() - started;
  };
  try {
    const warmup = Math.max(writes, 2 * streamCount);
    for (let index = 0; index < warmup; index++) {
      await patch(index);
    }
    const size = Math.ceil(writes / 5);
    for (let window = 0; window < 5; window++) {
      const before = await snapshots(nodes);
      const started = performance.now();
      for (let index = 0; index < size; index++) {
        latencies.push(await patch(warmup + window * size + index));
      }
      const wallMs = performance.now() - started;
      samples.push({ operations: size, before, after: await snapshots(nodes), wallMs });
    }
    return summarize(name, 1, latencies, samples, "");
  } finally {
    writer.close();
    for (const stream of streams) {
      stream.close();
    }
  }
}

export const consoleTabs = ["overview", "projects", "databases", "explorer", "files", "keys", "metrics", "usage", "billing", "team", "auth", "audit"] as const;

export async function consolePages(url: string, nodes: readonly ServerNode[], seed: Seed, operations: number): Promise<Result[]> {
  const results: Result[] = [];
  for (const tab of consoleTabs) {
    const view = tab === "explorer" ? "&db=shop&col=articles" : "";
    const payload = encodeRequest({
      method: "GET",
      path: `/app/${tab}?projectId=${seed.projectId}${view}`,
      headers: { Cookie: `ts_session=${seed.session}; ts_project=${seed.projectId}`, Accept: "text/html", "Accept-Encoding": "gzip, deflate, br, zstd" },
    });
    results.push(await measure(url, nodes, { name: `console_${tab}`, concurrency: 1, warmup: 40, operations, status: 200, request: () => payload }));
  }
  return results;
}

export async function firstRequests(node: ServerNode, seed: Seed): Promise<Result> {
  const connection = await Connection.open(node.url);
  const request = (index: number): Buffer =>
    encodeRequest({ method: "GET", path: `/projects/${seed.projectId}/databases/${tenantName(index)}/collections/table_0/documents/row_1`, token: seed.token });
  const latencies: number[] = [];
  const samples: Sample[] = [];
  const warm = 15;
  try {
    for (let index = 0; index < sizes.tenants; index++) {
      const before = await snapshots([node]);
      const started = performance.now();
      const reply = await connection.send(request(index));
      const elapsed = performance.now() - started;
      if (reply.status !== 200) {
        throw new Error(`first request ${reply.status}`);
      }
      if (index >= warm) {
        latencies.push(elapsed);
        samples.push({ operations: 1, before, after: await snapshots([node]), wallMs: elapsed });
      }
    }
    return summarize("first_request_closed_database", 1, latencies, samples, "");
  } finally {
    connection.close();
  }
}

export type Idle = { readonly instructionsPerSecond: number; readonly cpuMsPerSecond: number; readonly allocatedPerSecond: number; readonly diskPerSecond: number };

export async function idle(node: ServerNode, seconds: number): Promise<Idle> {
  const seen: Idle[] = [];
  for (let slice = 0; slice < 3; slice++) {
    const before = await node.snapshot();
    const started = performance.now();
    await delay((seconds * 1_000) / 3);
    const after = await node.snapshot();
    const elapsed = (performance.now() - started) / 1_000;
    seen.push({
      instructionsPerSecond: (after.instructions - before.instructions) / elapsed,
      cpuMsPerSecond: (after.userMs + after.systemMs - before.userMs - before.systemMs) / elapsed,
      allocatedPerSecond: (after.allocated - before.allocated) / elapsed,
      diskPerSecond: (after.writtenBytes - before.writtenBytes) / elapsed,
    });
  }
  return {
    instructionsPerSecond: median(seen.map((slice) => slice.instructionsPerSecond)),
    cpuMsPerSecond: median(seen.map((slice) => slice.cpuMsPerSecond)),
    allocatedPerSecond: median(seen.map((slice) => slice.allocatedPerSecond)),
    diskPerSecond: median(seen.map((slice) => slice.diskPerSecond)),
  };
}

export async function replicatedReads(source: ServerNode, target: ServerNode, seed: Seed, writes: number): Promise<Result> {
  const writer = await Connection.open(source.url);
  const reader = await Connection.open(target.url);
  const base = `/projects/${seed.projectId}/databases/shop/collections/scratch/documents`;
  const latencies: number[] = [];
  const samples: Sample[] = [];
  const nodes = [source, target];
  const batch = `rep_${Date.now().toString(36)}`;
  const once = async (index: number): Promise<number> => {
    const started = performance.now();
    const written = await writer.send(encodeRequest({ method: "POST", path: base, token: seed.token, json: { id: `${batch}_${index}`, n: index } }));
    if (written.status !== 201) {
      throw new Error(`replicated write ${written.status} ${written.body.toString("utf8", 0, 300)}`);
    }
    for (;;) {
      const reply = await reader.send(encodeRequest({ method: "GET", path: `${base}/${batch}_${index}`, token: seed.token }));
      if (reply.status === 200) {
        return performance.now() - started;
      }
      if (reply.status !== 404 || performance.now() - started > 30_000) {
        throw new Error(`replicated read ${reply.status} ${reply.body.toString("utf8", 0, 300)}`);
      }
      await delay(1);
    }
  };
  try {
    const warmup = Math.ceil(writes / 3);
    for (let index = 0; index < warmup; index++) {
      await once(index);
    }
    const size = Math.ceil(writes / 5);
    for (let window = 0; window < 5; window++) {
      const before = await snapshots(nodes);
      const started = performance.now();
      for (let index = 0; index < size; index++) {
        latencies.push(await once(warmup + window * size + index));
      }
      const wallMs = performance.now() - started;
      samples.push({ operations: size, before, after: await snapshots(nodes), wallMs });
    }
    return summarize("replicated_write_visible", 1, latencies, samples, "");
  } finally {
    writer.close();
    reader.close();
  }
}
