import fs from "node:fs";
import http from "node:http";
import zlib from "node:zlib";
import { equal, fail, obj, ok, str, type JsonObject } from "../assert.ts";
import type { Context } from "../context.ts";
import { expectJson, expectStatus } from "../http.ts";
import type { Step } from "../runner.ts";
import { SseStream } from "../sse.ts";

type Answer = {
  readonly status: number;
  readonly encoding: string;
  readonly bytes: number;
  readonly vary: string;
  readonly text: string;
};

const encodings = ["gzip, br", "br", "gzip", "zstd", "identity", ""] as const;

const edgeHeaders = [{}, { "cf-ray": "8f00000000000000-GRU", "cf-connecting-ip": "203.0.113.9" }] as const;

const limitMs = 5_000;

const decode = (body: Buffer, encoding: string): string => {
  switch (encoding) {
    case "":
    case "identity":
      return body.toString("utf8");
    case "gzip":
      return zlib.gunzipSync(body).toString("utf8");
    case "br":
      return zlib.brotliDecompressSync(body).toString("utf8");
    case "zstd":
      return zlib.zstdDecompressSync(body).toString("utf8");
    default:
      return fail(`unexpected content-encoding ${encoding}`);
  }
};

type Route = {
  readonly label: string;
  readonly path: string;
  readonly minBytes: number;
  readonly json?: unknown;
  readonly token?: string;
};

const fetchRaw = (baseUrl: string, route: Route, token: string, headers: Readonly<Record<string, string>>, label: string): Promise<Answer> => {
  const url = new URL(baseUrl);
  const body = route.json === undefined ? undefined : Buffer.from(JSON.stringify(route.json));
  const sent: Record<string, string> = { ...headers, authorization: `Bearer ${route.token ?? token}` };
  if (body !== undefined) {
    sent["content-type"] = "application/json";
    sent["content-length"] = String(body.length);
  }
  return new Promise((resolve, reject) => {
    const req = http.request(
      { host: url.hostname, port: url.port, method: body === undefined ? "GET" : "POST", path: route.path, headers: sent },
      (res) => {
        const chunks: Buffer[] = [];
        res.on("data", (chunk: Buffer) => chunks.push(chunk));
        res.on("end", () => {
          clearTimeout(timer);
          const encoding = String(res.headers["content-encoding"] ?? "");
          try {
            const bytes = Buffer.concat(chunks);
            resolve({ status: res.statusCode ?? 0, encoding, bytes: bytes.length, vary: res.headers.vary ?? "", text: decode(bytes, encoding) });
          } catch (error) {
            reject(error instanceof Error ? error : new Error(String(error)));
          }
        });
        res.on("error", reject);
      },
    );
    const timer = setTimeout(() => req.destroy(new Error(`${label} gave no complete answer within ${limitMs}ms`)), limitMs);
    req.on("error", (error) => {
      clearTimeout(timer);
      reject(error);
    });
    req.end(body);
  });
};

const statFields = (path: string): string[] => {
  const stat = fs.readFileSync(path, "utf8");
  return stat.slice(stat.lastIndexOf(")") + 2).split(" ");
};

const compilerThread = ".NET Tiered JIT";

const cpuSeconds = (pid: number): number => {
  const ticks = (stat: string): number => {
    const fields = statFields(stat);
    return Number(fields[11]) + Number(fields[12]);
  };
  let compiling = 0;
  for (const tid of fs.readdirSync(`/proc/${pid}/task`)) {
    try {
      if (fs.readFileSync(`/proc/${pid}/task/${tid}/comm`, "utf8").trim() === compilerThread) {
        compiling += ticks(`/proc/${pid}/task/${tid}/stat`);
      }
    } catch {
      continue;
    }
  }
  return (ticks(`/proc/${pid}/stat`) - compiling) / 100;
};

const spinningWorkers = async (pid: number): Promise<number> => {
  const runnable = new Map<string, number>();
  const samples = 12;
  for (let i = 0; i < samples; i += 1) {
    for (const tid of fs.readdirSync(`/proc/${pid}/task`)) {
      try {
        if (fs.readFileSync(`/proc/${pid}/task/${tid}/comm`, "utf8").startsWith(".NET TP") && statFields(`/proc/${pid}/task/${tid}/stat`)[0] === "R") {
          runnable.set(tid, (runnable.get(tid) ?? 0) + 1);
        }
      } catch {
        continue;
      }
    }
    await new Promise((resolve) => setTimeout(resolve, 200));
  }
  return [...runnable.values()].filter((count) => count >= samples - 2).length;
};

const expectIdle = async (pid: number | undefined, label: string): Promise<void> => {
  if (pid === undefined) {
    return;
  }
  await new Promise((resolve) => setTimeout(resolve, 1_000));
  const spinning = await spinningWorkers(pid);
  equal(spinning, 0, `${label}: thread-pool threads still running without a request`);
  const deadline = Date.now() + 10_000;
  let idle: number;
  do {
    const before = cpuSeconds(pid);
    await new Promise((resolve) => setTimeout(resolve, 2_000));
    idle = cpuSeconds(pid) - before;
  } while (idle >= 1.5 && Date.now() < deadline);
  ok(idle < 1.5, `${label}: server used ${idle.toFixed(2)} s of CPU in 2 s without requests, and did not settle within 10 s`);
};

const serverPid = (dataDir: string): number | undefined => {
  if (!fs.existsSync("/proc/self/stat")) {
    return undefined;
  }
  for (const entry of fs.readdirSync("/proc")) {
    if (/^\d+$/.test(entry)) {
      try {
        if (fs.readlinkSync(`/proc/${entry}/cwd`) === dataDir && fs.readFileSync(`/proc/${entry}/comm`, "utf8").trim().startsWith("TerraScale")) {
          return Number(entry);
        }
      } catch {
        continue;
      }
    }
  }
  return undefined;
};

const template = (name: string, collections: number, fieldsPer: number): JsonObject => ({
  name,
  version: 1,
  collections: Array.from({ length: collections }, (_, c) => {
    const fields: JsonObject[] = Array.from({ length: fieldsPer }, (_, f) => ({ name: `field_${String(f).padStart(3, "0")}`, type: f % 2 === 0 ? "Text" : "Whole", required: false }));
    const relations: JsonObject[] = [];
    if (c > 0) {
      const target = `coll_${String(c - 1).padStart(3, "0")}`;
      fields.push({ name: `ref_${target}`, type: "Ref", refCollection: target, onDelete: "Restrict" });
      relations.push({ name: `to_${target}`, targetCollection: target, localField: `ref_${target}`, targetField: "id" });
    }
    return {
      name: `coll_${String(c).padStart(3, "0")}`,
      mode: "Schema",
      fields,
      indexes: [{ name: "by_first", fields: ["field_000"] }],
      relations,
    };
  }),
});

export async function responseSizesPhase(ctx: Context, step: Step): Promise<void> {
  const routes: Route[] = [];
  let token = "";
  let base = "";
  let dbPath = "";

  await step("prepare answers of 10 to 250 KB: templates, template list, collections, documents, query, export and file", async () => {
    const setup = await ctx.ensureDatabase();
    token = setup.key.secret;
    base = `/projects/${setup.project.id}`;
    dbPath = setup.base;
    for (const [name, collections, fieldsPer] of [["size_small", 4, 20], ["size_mid", 12, 30], ["size_large", 40, 40], ["size_max", 60, 30]] as const) {
      const published = await ctx.http.post(`${base}/schema-templates`, template(name, collections, fieldsPer), { token });
      ok(published.status === 200 || published.status === 201, `publish ${name}: HTTP ${published.status} ${published.text.slice(0, 300)}`);
      routes.push({ label: `template ${name}`, path: `${base}/schema-templates/${name}/1`, minBytes: 0 });
    }
    routes.push({ label: "template list", path: `${base}/schema-templates?limit=50`, minBytes: 0 });
    routes.push({ label: "template publish again", path: `${base}/schema-templates`, minBytes: 150_000, json: template("size_max", 60, 30) });
    const rolloutTargets: string[] = [];
    for (let d = 0; d < 5; d += 1) {
      const name = `rollout_${d}`;
      expectJson(await ctx.http.post(`${base}/databases`, { name }, { token }), 201, `POST database ${name}`);
      rolloutTargets.push(name);
    }
    routes.push({ label: "rollout preview over five databases", path: `${base}/schema-rollouts`, minBytes: 15_000, json: { template: "size_max", version: 1, databases: rolloutTargets, preview: true } });
    routes.push({ label: "database list", path: `${base}/databases`, minBytes: 0 });
    const wide = Array.from({ length: 250 }, (_, f) => ({ name: `wide_column_${String(f).padStart(3, "0")}_with_a_descriptive_name`, type: "Text", required: false, maxLength: 500 }));
    expectJson(await ctx.http.post(`${dbPath}/collections`, { name: "wide", mode: "Schema", fields: wide }, { token }), 201, "POST wide collection");
    routes.push({ label: "one wide collection", path: `${dbPath}/collections/wide`, minBytes: 15_000 });
    const owner = await ctx.ensureSession();
    expectJson(await ctx.http.send("PUT", `${base}/tenancy`, { token: owner.token, json: { personalDatabases: false, types: [{ key: "organization", label: "Organization", databases: [] }] } }), 200, "PUT tenancy");
    for (let t = 0; t < 80; t += 1) {
      const externalId = `customer-${String(t).padStart(3, "0")}`;
      expectJson(await ctx.http.post(`${base}/tenants`, { type: "organization", externalId, displayName: `${externalId} ${"with a long display name ".repeat(4)}` }, { token: owner.token }), 200, `ensure tenant ${externalId}`);
    }
    routes.push({ label: "tenant list", path: `${base}/tenants?limit=200`, minBytes: 15_000, token: owner.token });
    for (let c = 0; c < 40; c += 1) {
      const fields = Array.from({ length: 24 }, (_, f) => ({ name: `column_${String(f).padStart(2, "0")}_with_a_long_name`, type: "Text", required: false }));
      expectJson(await ctx.http.post(`${dbPath}/collections`, { name: `sized_${String(c).padStart(2, "0")}`, mode: "Schema", fields }, { token }), 201, `POST sized_${c}`);
    }
    routes.push({ label: "collection list", path: `${dbPath}/collections`, minBytes: 30_000 });
    expectJson(await ctx.http.post(`${dbPath}/collections`, { name: "blobs", mode: "Schemaless" }, { token }), 201, "POST blobs");
    expectStatus(await ctx.http.post(`${dbPath}/collections/blobs/documents`, { id: "note", size: 300, text: "a".repeat(300) }, { token }), 201, "POST short document");
    routes.push({ label: "document note", path: `${dbPath}/collections/blobs/documents/note`, minBytes: 400 });
    routes.push({ label: "document projection", path: `${dbPath}/collections/blobs/documents/note?select=size`, minBytes: 100 });
    const medium = { id: "medium", text: "local document ".repeat(28) };
    expectStatus(await ctx.http.post(`${dbPath}/collections/blobs/documents`, medium, { token }), 201, "insert medium document");
    const route = { label: "document medium", path: `${dbPath}/collections/blobs/documents/medium`, minBytes: 512 };
    const compressed = await fetchRaw(ctx.http.baseUrl, route, token, { "accept-encoding": "gzip" }, route.label);
    equal(compressed.encoding, "gzip", "first medium read uses gzip");
    ok(compressed.bytes < compressed.text.length && compressed.text.length < 768, "medium document shrinks");
    equal(JSON.parse(compressed.text).data.text, medium.text, "first compressed read preserves content");
    for (const [kb, id] of [[1, "live"], [10, "count"], [60, "download"], [200, "events"]] as const) {
      const inserted = expectJson(await ctx.http.post(`${dbPath}/collections/blobs/documents`, { id, size: kb, text: "x".repeat(kb * 1024) }, { token }), 201, `POST ${kb} KB document`);
      routes.push({ label: `document ${kb} KB`, path: `${dbPath}/collections/blobs/documents/${str(inserted["id"], "document id")}`, minBytes: kb * 1024 });
    }
    routes.push({ label: "query", path: `${dbPath}/collections/blobs/documents?limit=10`, minBytes: 270_000 });
    routes.push({ label: "query POST", path: `${dbPath}/collections/blobs/query`, minBytes: 270_000, json: { limit: 10 } });
    routes.push({ label: "export", path: `${dbPath}/collections/blobs/export`, minBytes: 270_000 });
    expectJson(await ctx.http.post(`${base}/buckets`, { name: "sized" }, { token }), 201, "POST bucket");
    expectStatus(await ctx.http.send("PUT", `${base}/buckets/sized/objects/big.json`, { token, body: JSON.stringify({ text: "y".repeat(240 * 1024) }), contentType: "application/json" }), 200, "PUT 240 KB file");
    routes.push({ label: "file download", path: `${base}/buckets/sized/objects/big.json`, minBytes: 240 * 1024 });
  });

  await step("every answer arrives in time and intact with and without the Cloudflare headers, for gzip, br, zstd and identity", async () => {
    const pid = serverPid(ctx.dataDir);
    for (const route of routes) {
      const firstGzip = route.label === "document note"
        ? await fetchRaw(ctx.http.baseUrl, route, token, { "accept-encoding": "gzip" }, "uncached small document")
        : undefined;
      const reference = await fetchRaw(ctx.http.baseUrl, route, token, { "accept-encoding": "identity" }, `${route.label} identity`);
      equal(reference.status, 200, `${route.label} status`);
      if (firstGzip) {
        equal(firstGzip.encoding, "", "avoid gzip work for a one-off small document");
        equal(firstGzip.text, reference.text, "uncached small document body");
      }
      const documentRead = route.label.startsWith("document ") || route.label.startsWith("query");
      if (route.label === "document 1 KB") {
        for (const [accept, expected] of [["gzip;q=0, br;q=0", ""], ["br;q=0.5, gzip;q=1", "gzip"], ["*;q=1, br;q=0", "gzip"]] as const) {
          const response = await fetchRaw(ctx.http.baseUrl, route, token, { "accept-encoding": accept }, accept);
          equal(response.encoding, expected, `respect ${accept}`);
          equal(response.text, reference.text, "negotiation preserves the document");
        }
      }
      ok(reference.text.length >= route.minBytes, `${route.label} is ${reference.text.length} bytes, expected at least ${route.minBytes}`);
      for (const edge of edgeHeaders) {
        for (const encoding of encodings) {
          const headers: Record<string, string> = { ...edge };
          if (encoding.length > 0) {
            headers["accept-encoding"] = encoding;
          }
          const label = `${route.label} (${Object.keys(edge).length > 0 ? "edge" : "direct"}, accept-encoding '${encoding}')`;
          const answer = await fetchRaw(ctx.http.baseUrl, route, token, headers, label);
          equal(answer.status, 200, `${label} status`);
          equal(answer.text.length, reference.text.length, `${label} decoded length`);
          if (documentRead) {
            const tiny = route.label === "document projection";
            const gzip = encoding === "gzip";
            const expected = tiny ? "" : encoding.includes("br") ? "br" : gzip ? "gzip" : "";
            equal(answer.encoding, expected, `${label} encoding`);
            equal(answer.vary.toLowerCase().split(/,\s*/).includes("accept-encoding"), !tiny, `${label} varies by encoding`);
            ok(answer.text === reference.text, `${label} decoded body`);
            if (expected) ok(answer.bytes < reference.bytes, `${label} compressible payload shrinks`);
          }
          if (route.label.startsWith("template ") || route.label.endsWith(" list")) {
            obj(JSON.parse(answer.text), `${label} body`);
          }
        }
      }
    }
    await expectIdle(pid, "after the answers");
  });

  await step("abandoned edge requests leave the server idle, and a live stream still delivers behind the edge", async () => {
    const large = routes.find((route) => route.label === "template size_max");
    ok(large !== undefined, "large template route");
    const url = new URL(ctx.http.baseUrl);
    for (let i = 0; i < 3; i += 1) {
      await new Promise<void>((resolve) => {
        const req = http.request({ host: url.hostname, port: url.port, method: "GET", path: large.path, headers: { authorization: `Bearer ${token}`, "accept-encoding": "gzip, br", "cf-ray": "8f00000000000001-GRU" } });
        req.on("response", () => req.destroy());
        req.on("error", () => resolve());
        req.on("close", () => resolve());
        setTimeout(() => req.destroy(), 20);
        req.end();
      });
    }
    const stream = await SseStream.open(ctx.http.baseUrl, `${dbPath}/collections/blobs/live?format=datastar&mode=aggregate`, { token, headers: { "accept-encoding": "gzip, br", "cf-ray": "8f00000000000002-GRU" } });
    try {
      await stream.next("first live event behind the edge", () => true, limitMs);
    } finally {
      stream.close();
    }
    await expectIdle(serverPid(ctx.dataDir), "after abandoned requests");
  });
}
