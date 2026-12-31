import { randomBytes } from "node:crypto";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { arr, equal, ok, str } from "../assert.ts";
import { ClusterNode } from "../cluster.ts";
import type { Context } from "../context.ts";
import { expectJson, expectStatus, HttpClient } from "../http.ts";
import type { Step } from "../runner.ts";
import { reservePorts, resolveDotnetRoot, resolveServerBinary, startLimitMs } from "../server.ts";
import { type Link, openLink } from "./retired-backups.ts";

const secret = `private-${randomBytes(6).toString("hex")}@example.com`;
const delay = (ms: number): Promise<void> => new Promise((resolve) => setTimeout(resolve, ms));

async function until(label: string, limitMs: number, done: () => boolean | Promise<boolean>): Promise<void> {
  const deadline = Date.now() + limitMs;
  while (!(await done())) {
    if (Date.now() > deadline) throw new Error(`${label}: not within ${limitMs} ms`);
    await delay(150);
  }
}

export async function givenUpChangesPhase(_ctx: Context, step: Step): Promise<void> {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), "terrascale-given-up-"));
  const nodes: ClusterNode[] = [];
  const links: Link[] = [];
  try {
    await run(root, nodes, links, step);
  } finally {
    await Promise.all(nodes.map((node) => node.stop()));
    for (const link of links) link.close();
    fs.rmSync(root, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 });
  }
}

async function run(root: string, nodes: ClusterNode[], links: Link[], step: Step): Promise<void> {
  const [p1, i1, p2, i2] = (await reservePorts(4)).ports;
  ok(p1 !== undefined && i1 !== undefined && p2 !== undefined && i2 !== undefined, "four reserved ports");
  let apart = false;
  const between = (url: string): boolean => apart && url.startsWith("/internal/replication/");
  const [to1, to2] = [await openLink(i1, between), await openLink(i2, between)];
  links.push(to1, to2);
  const shared = {
    TS_MASTER_KEY: randomBytes(24).toString("hex"),
    TS_PEER_SECRET: randomBytes(24).toString("hex"),
    TS_INTERNAL_BIND: "127.0.0.1",
    TS_REPLICATION_INTERVAL_MS: "250",
    TS_OIDC_ISSUER: "http://given-up.test",
    TS_TENANCY_AUTHORITY_NODE: "gru-1",
  };
  const make = (name: string, port: number, internalPort: number, other: { nodeId: string; port: number }): ClusterNode => {
    const dataDir = path.join(root, name);
    fs.mkdirSync(dataDir, { recursive: true });
    const peersFile = path.join(root, `${name}-peers.json`);
    fs.writeFileSync(peersFile, JSON.stringify([{ nodeId: name, region: "gru", host: "127.0.0.1", internalHttpPort: internalPort }, { nodeId: other.nodeId, region: "gru", host: "127.0.0.1", internalHttpPort: other.port }]));
    const node = new ClusterNode(resolveServerBinary(), resolveDotnetRoot(), { name, region: "gru", port, internalPort, dataDir, env: { ...shared, TS_PEERS_FILE: peersFile, TS_INTERNAL_PORT: String(internalPort) } });
    nodes.push(node);
    return node;
  };
  const first = make("gru-1", p1, i1, { nodeId: "gru-2", port: to2.port });
  const second = make("gru-2", p2, i2, { nodeId: "gru-1", port: to1.port });
  const [h1, h2] = [new HttpClient(first.url), new HttpClient(second.url)];
  const lines = (node: ClusterNode, text: string, from = 0): string[] =>
    node.logs.dump().slice(from).split("\n").filter((line) => line.includes(text)).map((line) => /"Message":"((?:\\.|[^"\\])*)"/.exec(line)?.[1] ?? line);
  let token = "";
  let project = "";
  const people = (): string => `/projects/${project}/databases/shop/collections/people`;
  const check = (found: readonly string[]): void => {
    equal(found.length, 1, `lines about the change: ${found.join("\n")}`);
    const line = found[0] ?? "";
    ok(new RegExp(`^Replication gave up a change in p_${project}_shop: kind=idx_create, collection=people, code=invalid, reason=unique, writtenBy=gru-1, madeAt=20[^ ,]+, givenUpAt=20[^ ,]+, tries=\\d+$`).test(line), `the line names the change: ${line}`);
  };

  await step("a server that gives up a change of another one says once which change it is, and nothing of a document", async () => {
    first.start();
    second.start();
    await Promise.all([first.waitReady(startLimitMs), second.waitReady(startLimitMs)]);
    token = str(expectJson(await h1.post("/auth/register", { email: `given-${randomBytes(4).toString("hex")}@example.com`, password: "correct-horse-battery-staple", name: "Given" }), 201, "register")["token"], "token");
    project = str(expectJson(await h1.post("/projects", { name: "given" }, { token }), 201, "project")["id"], "project id");
    expectStatus(await h1.post(`/projects/${project}/databases`, { name: "shop" }, { token }), 201, "database");
    expectStatus(await h1.post(`/projects/${project}/databases/shop/collections`, { name: "people", mode: "Schema", fields: [{ name: "email", type: "Text" }] }, { token }), 201, "collection");
    await until("the collection on gru-2", 20_000, async () => (await h2.get(`${people()}/documents`, { token })).status === 200);
    apart = true;
    for (const id of ["p1", "p2"]) expectStatus(await h2.post(`${people()}/documents`, { id, email: secret }, { token }), 201, `${id} on gru-2`);
    expectStatus(await h1.post(`${people()}/indexes`, { name: "one_email", fields: ["email"], unique: true }, { token }), 201, "a unique index on gru-1, which has neither document");
    apart = false;
    await until("gru-2 names the change", 60_000, () => lines(second, "gave up").length > 0);
    await delay(1_000);
    check(lines(second, "gave up"));
    equal(lines(first, "gave up").length, 0, "gru-1 gave nothing up");
  });

  await step("after a restart the server names the open change once more", async () => {
    await second.stop();
    const from = second.logs.dump().length;
    second.start();
    await second.waitReady(startLimitMs);
    await until("gru-2 names the change again", 60_000, () => lines(second, "gave up", from).length > 0);
    await delay(1_000);
    check(lines(second, "gave up", from));
    ok(!second.logs.dump().includes(secret) && !/Parked replication op/.test(second.logs.dump()), "no content of a document in the log");
    const held = await Promise.all([h1, h2].map(async (http) => arr(expectJson(await http.get(`${people()}/documents`, { token }), 200, "documents")["items"], "items").length));
    console.log(`      documents with the same value: ${held[0]} on gru-1, ${held[1]} on gru-2`);
  });
}
