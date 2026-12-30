import { Api, decoded, encodeRequest, header, type Reply } from "./client.ts";
import { measure, type Load, type Result } from "./measure.ts";
import type { ServerNode } from "./node.ts";
import { articleId, authorId, eventId, sizes, vector, type Seed } from "./seed.ts";

const fills = (reply: Reply): Buffer => {
  if (!header(reply, "cache-tag") || !header(reply, "cloudflare-cdn-cache-control")) {
    throw new Error("Expected a cacheable origin response");
  }
  return decoded(reply);
};

async function issueToken(url: string, seed: Seed, base: string): Promise<string> {
  const api = new Api(url, seed.token);
  try {
    const reply = await api.expect(200, { method: "GET", path: `${base}/authors/documents/${authorId(0)}` });
    const token = header(reply, "x-terrascale-read-token");
    if (!token) throw new Error("Expected a signed read token");
    return token;
  } finally {
    api.close();
  }
}

const collectionBase = (seed: Seed): string => `/projects/${seed.projectId}/databases/shop/collections`;
const shuffled = (i: number, count: number): number => (i * 7_919 + 13) % count;
const event = (i: number) => `events/documents/${eventId(shuffled(i, sizes.events))}`;
const article = (i: number) => `articles/documents/${articleId(shuffled(i, sizes.articles))}`;
const mixedFields = ["category", "score", "views%2Cpublished", "title%2Crating"];
const paths = {
  event,
  one_field: (i: number) => `${event(i)}?select=kind`,
  two_fields: (i: number) => `${event(i)}?select=kind%2Cmeta`,
  article,
  article_field: (i: number) => `${article(i)}?select=title`,
  mixed_fields: (i: number) => `${article(i)}?select=${mixedFields[i % mixedFields.length]}`,
};

function pointRequest(base: string, path: string, token: string, encoding: string): Buffer {
  return encodeRequest({
    method: "GET", path: `${base}/${path}`, token,
    headers: { "cf-ray": "8f00000000000000-GRU", "accept-encoding": encoding },
  });
}

export async function readCosts(url: string, seed: Seed, cdn: boolean, scale: number): Promise<Load[]> {
  const base = collectionBase(seed);
  const token = cdn ? await issueToken(url, seed, base) : seed.token;
  const warmup = Math.ceil(1_000 * Math.min(1, scale));
  const operations = 5 * Math.ceil(600 * scale);
  const available = Math.min(sizes.articles, sizes.events);
  if (operations + warmup > available) throw new Error("Reduce --scale to keep every measured lookup distinct");
  const point = (name: string, path: (index: number) => string, repeated = false, encoding = "gzip, br"): Load => ({
    name: `${cdn ? "cdn_fill" : "read_cost"}_${name}`, status: 200, concurrency: 8, digest: cdn ? fills : decoded, deferDigest: true,
    warmup: repeated ? 6 * warmup : warmup,
    operations: repeated ? 5 * operations : operations,
    request: (i) => pointRequest(base, path(repeated ? i % 100 : i), token, encoding),
  });
  return [...Object.entries(paths).map(([name, path]) => point(name, path)), point("repeated", article, true), point("repeated_event_gzip", event, true, "gzip")];
}

type WarmServer = { readonly label: string; readonly node: ServerNode; readonly seed: Seed };

function warmComparison<T extends WarmServer>(servers: readonly T[], rounds: number, concurrency: number) {
  const samples = new Map<T, Result[][]>();
  const targets = servers.map(server => {
    const { label, node, seed } = server;
    const results: Result[][] = Array.from({ length: rounds }, () => []);
    samples.set(server, results);
    const run = (load: Pick<Load, "name" | "operations" | "request" | "warmup">) =>
      measure(node.url, [node], { ...load, status: 200, concurrency, digest: decoded, deferDigest: true });
    return { base: collectionBase(seed), token: seed.token, label, run, results };
  });
  const compare = async (round: number, index: number, name: string, operations: number,
    request: (target: typeof targets[number], i: number) => Buffer) => {
    let digest: string | undefined;
    const order = (round + 1 + index) % 2 === 0 ? targets : [...targets].reverse();
    for (const target of order) {
      const result = await target.run({ name, warmup: 0, operations, request: i => request(target, i) });
      if (digest !== undefined && digest !== result.digest) throw new Error(`${name} returned different decoded responses`);
      digest = result.digest;
      if (round >= 0) {
        target.results[round]!.push(result);
        console.log(`round ${round + 1} ${target.label} ${name} ${result.cpuUs.toFixed(1)}us cpu ${result.responseBytes?.toFixed(1)} response B ${digest}`);
      }
    }
  };
  return { samples, targets, compare };
}

export async function warmVectorCosts<T extends WarmServer>(servers: readonly T[], rounds: number, scale: number): Promise<Map<T, Result[][]>> {
  const count = 5 * Math.ceil(16 * scale);
  if (!Number.isSafeInteger(rounds) || rounds < 1 || !Number.isSafeInteger(count) || count < 5 || count * rounds > 100_000) {
    throw new Error("Use positive --rounds and --scale with up to 100,000 vector searches per workload");
  }
  const { samples, compare } = warmComparison(servers, rounds, 2);
  const scenarios = ["", "_filtered", "_repeated", "_repeated_filtered"];
  for (let round = -1; round < rounds; round++) {
    const operations = round < 0 ? 120 : count;
    for (let i = 0; i < scenarios.length; i++) {
      const index = (round + 1 + i) % scenarios.length;
      const suffix = scenarios[index]!;
      const repeated = suffix.includes("_repeated");
      const filtered = suffix.endsWith("_filtered");
      const start = repeated ? 1_000_000 : 1_000_008 + (round < 0 ? 0 : 120 + round * count);
      const bodies = Array.from({ length: repeated ? 8 : operations }, (_, j) => Buffer.from(JSON.stringify({
        field: "embedding", vector: vector(start + j), where: filtered ? { kind: j % 4 } : undefined, limit: 10,
      })));
      await compare(round, index, `warm_search_vector${suffix}`, operations, (target, j) => encodeRequest({
        method: "POST", path: `${target.base}/embeddings/vector-search`, token: target.token,
        body: bodies[j % bodies.length]!, headers: { "content-type": "application/json" },
      }));
    }
  }
  return samples;
}

export async function warmSignedReadCosts<T extends WarmServer>(servers: readonly T[], rounds: number, scale: number): Promise<Map<T, Result[][]>> {
  const count = 5 * Math.ceil(200 * scale);
  const span = count * rounds;
  const warmStart = sizes.articles - 2_000;
  if (!Number.isSafeInteger(rounds) || rounds < 1 || !Number.isSafeInteger(count) || count < 5 || span * 2 > warmStart) {
    throw new Error("Use positive --rounds and --scale with at most 9,000 signed lookups per route");
  }
  const { samples, targets, compare } = warmComparison(servers, rounds, 8);
  for (const [i, target] of targets.entries()) {
    target.token = await issueToken(servers[i]!.node.url, servers[i]!.seed, target.base);
    await target.run({
      name: "prime", warmup: 2_000, operations: 5_000,
      request: j => pointRequest(target.base, article(warmStart + j % 100), target.token, "gzip, br"),
    });
  }
  for (let round = -1; round < rounds; round++) {
    for (const short of [false, true]) {
      const start = round < 0 ? warmStart : round * count + (short ? span : 0);
      const name = short ? "warm_read_cost_signed_short" : "warm_read_cost_signed_project";
      await compare(round, short ? 1 : 0, name, round < 0 ? 2_000 : count,
        (target, j) => pointRequest(short ? "/databases/shop/collections" : target.base, article(start + j), target.token, "gzip, br"));
    }
  }
  return samples;
}

export async function warmReadCosts<T extends WarmServer>(servers: readonly T[], rounds: number, scale: number): Promise<Map<T, Result[][]>> {
  const count = 5 * Math.ceil(200 * scale);
  const span = count * rounds;
  const warmStart = Math.min(sizes.articles, sizes.events) - 2_000;
  if (!Number.isSafeInteger(rounds) || rounds < 1 || !Number.isSafeInteger(count) || count < 5 || span * 3 > warmStart) {
    throw new Error("Use positive --rounds and --scale with at most 6,000 measured reads per workload across all warm rounds");
  }
  const scenarios = [
    ["article", "gzip, br", 0], ["event", "gzip, br", 0], ["one_field", "gzip, br", 0],
    ["article", "gzip", span], ["article_field", "gzip, br", 0], ["article", "identity", 2 * span],
    ["two_fields", "gzip, br", 0], ["event", "gzip", span], ["mixed_fields", "gzip, br", 0],
  ] as const;
  const { samples, targets, compare } = warmComparison(servers, rounds, 8);
  for (const target of targets) {
    await target.run({
      name: "prime", warmup: 3_000, operations: 10_000,
      request: i => pointRequest(target.base, article(warmStart + i % 100), target.token, "gzip, br"),
    });
  }
  const seen = new Set<string>();
  for (let round = -1; round < rounds; round++) {
    for (let i = 0; i < scenarios.length; i++) {
      const index = (round + 1 + i) % scenarios.length;
      const [kind, encoding, skip] = scenarios[index]!;
      const name = `warm_read_cost_${kind}${encoding === "gzip, br" ? "" : "_" + encoding}`;
      const start = round < 0 ? warmStart : round * count + skip;
      const operations = round < 0 ? 2_000 : count;
      const routes = Array.from({ length: operations }, (_, j) => paths[kind](start + j));
      for (const route of routes) {
        if (round >= 0 && seen.has(route)) throw new Error(`Repeated warm benchmark URL in ${name}`);
        seen.add(route);
      }
      await compare(round, index, name, operations, (target, j) => pointRequest(target.base, routes[j]!, target.token, encoding));
    }
  }
  console.log(`Passed ${span * scenarios.length} distinct measured URLs per build`);
  return samples;
}
