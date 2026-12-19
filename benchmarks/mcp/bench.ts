import { connect } from "./http.ts";
import baseline from "./baseline.json";
import { resolveServerBinary, ServerProcess } from "../../e2e/src/server.ts";

const rounds = Number(process.env.TS_BENCH_ROUNDS ?? 100);
if (!Number.isInteger(rounds) || rounds < 1) throw new Error("TS_BENCH_ROUNDS must be a positive integer");
const warmup = Number(process.env.TS_BENCH_WARMUP ?? (process.env.TS_BENCH_URL ? 10 : 4000));
if (!Number.isInteger(warmup) || warmup < 0) throw new Error("TS_BENCH_WARMUP must be a nonnegative integer");
const database = "benchdb";
const collection = "notes";
const remote = process.env.TS_BENCH_URL?.replace(/\/+$/, "");
const server = remote ? undefined : await ServerProcess.create(resolveServerBinary());
const url = remote || server!.baseUrl;
const request = (method: string, params: object = {}) => JSON.stringify({ jsonrpc: "2.0", id: 1, method, params });
const call = (name: string, args: object = {}) => request("tools/call", { name, arguments: args });
type Transport = (body: string) => Promise<string>;
type Result = { operation: string; p50: number; p95: number; mean: number; ops: number; bytes: number };

async function seed() {
  async function post(path: string, body: object, token?: string) {
    const response = await fetch(url + path, {
      method: "POST",
      headers: { "content-type": "application/json", ...(token ? { authorization: `Bearer ${token}` } : {}) },
      body: JSON.stringify(body),
      signal: AbortSignal.timeout(15000),
    });
    if (!response.ok) throw new Error(`Setup ${path} returned ${response.status}`);
    return await response.json() as Record<string, string>;
  }
  const { token } = await post("/auth/register", {
    email: `mcp-${crypto.randomUUID()}@example.com`, name: "MCP Bench", password: crypto.randomUUID(),
  });
  const { id } = await post("/projects", { name: "mcpbench" }, token);
  const { secret } = await post(`/projects/${id}/keys`, { name: "bench" }, token);
  await post("/databases", { name: database }, secret);
  await post(`/databases/${database}/collections`, { name: collection, mode: "Schemaless" }, secret);
  const documents = Array.from({ length: 50 }, (_, n) => ({ id: `note${n}`, title: `Note ${n}`, n }));
  const inserted = await post(`/databases/${database}/collections/${collection}/bulk/insert`, { documents }, secret);
  if (Number(inserted.count) !== 50) throw new Error("Expected 50 seeded documents");
  if (!secret || !id) throw new Error("Missing project credentials");
  return { secret, id };
}

function parse(text: string) {
  const reply = JSON.parse(text);
  if (reply.jsonrpc !== "2.0" || reply.id !== 1 || reply.error || reply.result?.isError || !reply.result) {
    throw new Error(`RPC failed: ${JSON.stringify(reply.error ?? reply.result?.content)?.slice(0, 400)}`);
  }
  return reply.result;
}

function validate(text: string, operation: string, projectId: string) {
  const result = parse(text);
  const output = result.structuredContent;
  const data = output?.data;
  const valid = operation === "server/discover" ? result.protocolVersions?.[0] === "2026-07-28"
    : operation === "tools/list" ? result.tools?.length === 9
    : operation === "search_tools" ? output.tools.some((tool: { name: string }) => tool.name === "queryDocuments")
    : operation === "describe_tool" ? output.tools?.[0]?.name === "queryDocuments"
    : operation === "guide" ? output.topic === "quickstart"
    : operation === "me" ? output.authenticated && output.projectId === projectId
    : operation === "inspect" ? output.project.id === projectId && output.database.name === database && output.collections[0].name === collection
    : operation === "get" ? output.status === 200 && data.id === "note1" && data.data.title === "Note 1" && data.data.n === 1
    : operation === "query" && output.status === 200 && Array.isArray(data.items) && data.items.length === 10;
  if (!valid) throw new Error(`Unexpected ${operation} result`);
}

async function measure(send: Transport, operation: string, body: string, projectId: string): Promise<Result> {
  const samples: number[] = [];
  let bytes = 0;
  for (let i = 0; i < rounds; i++) {
    const start = performance.now();
    const text = await send(body);
    validate(text, operation, projectId);
    samples.push(performance.now() - start);
    bytes += Buffer.byteLength(text);
  }
  samples.sort((a, b) => a - b);
  const mean = samples.reduce((a, b) => a + b, 0) / rounds;
  const percentile = (p: number) => samples[Math.ceil(rounds * p) - 1]!;
  return { operation, p50: percentile(0.5), p95: percentile(0.95), mean, ops: 1000 / mean, bytes: Math.round(bytes / rounds) };
}

function report(before: Result[], after: Result[]) {
  console.log(`Recorded ${baseline.count}-tool stdio baseline (${baseline.rounds} rounds, ${baseline.warmup} warmups). Live HTTP v2: ${rounds} sequential calls after ${warmup} warmups each, JSON response bytes, mean speedup`);
  console.log("transport operation           p50 ms    p95 ms   mean ms     ops/s   bytes  speedup");
  for (const [label, results] of [["stdio", before], ["HTTP v2", after]] as const) {
    for (const row of results) {
      const base = label === "HTTP v2" && before.find(r => r.operation === row.operation);
      const speed = base ? (base.mean / row.mean).toFixed(2) + "x" : "—";
      const timing = [row.p50, row.p95, row.mean].map(n => n.toFixed(4).padStart(10)).join("");
      console.log(label.padEnd(10) + row.operation.padEnd(17) + timing + row.ops.toFixed(1).padStart(10)
        + String(row.bytes).padStart(8) + speed.padStart(9));
    }
  }
}

let connection: Awaited<ReturnType<typeof connect>> | undefined;
try {
  server?.start({ TS_READ_CACHE_MAX_BYTES: "0" });
  await server?.waitUntilReady(20000);
  const { secret, id } = await seed();
  const headers = { "content-type": "application/json", authorization: `Bearer ${secret}`, "X-TerraScale-Database": database };
  connection = server ? await connect(server.port, secret, database) : undefined;
  const send: Transport = connection?.send ?? (async body => {
    const response = await fetch(url + "/mcp", {
      method: "POST", body, headers, keepalive: true, signal: AbortSignal.timeout(15000),
    });
    if (!response.ok) throw new Error(`HTTP ${response.status} from /mcp`);
    return response.text();
  });
  console.log(server ? "Loopback TCP, persistent HTTP/1.1, 50 documents, response cache disabled" : "Remote HTTP, server cache settings unknown");
  const after: Result[] = [];
  const cases = [
    ["server/discover", request("server/discover")],
    ["tools/list", request("tools/list")],
    ["search_tools", call("search_tools", { query: "query documents" })],
    ["describe_tool", call("describe_tool", { name: "queryDocuments" })],
    ["guide", call("guide", { topic: "quickstart" })],
    ["me", call("me")],
    ["inspect", call("inspect")],
    ["get", call("execute", { name: "getDocument", arguments: { collection, id: "note1" } })],
    ["query", call("execute", { name: "queryDocuments", arguments: { collection, limit: 10, includeTotal: false } })],
  ] as const;
  console.log(`Warming up with ${warmup} sequential calls per operation`);
  for (let i = 0; i < warmup; i++) {
    for (const [name, body] of cases) validate(await send(body), name, id);
  }
  for (const [name, body] of cases) {
    after.push(await measure(send, name, body, id));
  }
  report(baseline.results, after);
} finally {
  connection?.close();
  await server?.stop();
}
