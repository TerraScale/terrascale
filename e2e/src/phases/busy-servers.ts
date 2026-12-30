import { randomBytes } from "node:crypto";
import fs from "node:fs";
import net from "node:net";
import os from "node:os";
import path from "node:path";
import { DatabaseSync } from "node:sqlite";
import { equal, ok, str } from "../assert.ts";
import { ClusterNode } from "../cluster.ts";
import type { Context } from "../context.ts";
import { expectJson, expectStatus, HttpClient } from "../http.ts";
import type { Step } from "../runner.ts";
import { reservePorts, resolveDotnetRoot, resolveServerBinary, startLimitMs } from "../server.ts";

const names = ["gru-1", "gru-2", "gru-3"] as const;
const heldBackMs = 10_000;
const delay = (ms: number): Promise<void> => new Promise((resolve) => setTimeout(resolve, ms));

async function eventually(label: string, limitMs: number, done: () => boolean | Promise<boolean>): Promise<number> {
  const begun = performance.now();
  while (!(await done())) {
    if (performance.now() - begun > limitMs) throw new Error(`${label}: not within ${limitMs} ms`);
    await delay(100);
  }
  return performance.now() - begun;
}

type SlowLink = { readonly port: number; slow: boolean; held: number; readonly close: () => void };

async function slowLink(target: number): Promise<SlowLink> {
  const server = net.createServer({ noDelay: true }, (client) => {
    const upstream = net.connect({ port: target, host: "127.0.0.1", noDelay: true });
    let holdUntil = 0;
    client.on("data", (chunk: Buffer) => {
      if (link.slow && /(GET|POST) \/internal\/replication\/pull/.test(chunk.toString("latin1"))) {
        holdUntil = Date.now() + heldBackMs;
        link.held++;
      }
      upstream.write(chunk);
    });
    upstream.on("data", (chunk: Buffer) => {
      setTimeout(() => { if (client.writable) client.write(chunk); }, Math.max(0, holdUntil - Date.now()));
    });
    client.on("error", () => upstream.destroy());
    upstream.on("error", () => client.destroy());
    client.on("close", () => upstream.destroy());
    upstream.on("close", () => setTimeout(() => client.destroy(), Math.max(0, holdUntil - Date.now()) + 50));
  });
  await new Promise<void>((resolve) => server.listen(0, "127.0.0.1", resolve));
  const link: SlowLink = { port: (server.address() as net.AddressInfo).port, slow: false, held: 0, close: () => server.close() };
  return link;
}

export async function busyServersPhase(_ctx: Context, step: Step): Promise<void> {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), "terrascale-busy-servers-"));
  const nodes: ClusterNode[] = [];
  const links: SlowLink[] = [];
  try {
    await runBusyServers(root, nodes, links, step);
  } finally {
    await Promise.all(nodes.map((node) => node.stop()));
    for (const link of links) link.close();
    fs.rmSync(root, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 });
  }
}

async function runBusyServers(root: string, nodes: ClusterNode[], links: SlowLink[], step: Step): Promise<void> {
  const { ports } = await reservePorts(names.length * 2);
  const port = (index: number): number => {
    const found = ports[index];
    ok(found !== undefined, `reserved port ${index}`);
    return found;
  };
  const link = await slowLink(port(5));
  links.push(link);
  const dead = (await reservePorts(1)).ports[0] ?? 0;
  const peersOf = (reader: number, reachesFirst: boolean): string => {
    const file = path.join(root, `peers-${reader}.json`);
    const peers = names.map((nodeId, i) => ({
      nodeId, region: "gru", host: "127.0.0.1",
      internalHttpPort: reader === 0 && i === 2 ? link.port : reader === 2 && i === 0 && !reachesFirst ? dead : port(i * 2 + 1),
    }));
    fs.writeFileSync(`${file}.new`, JSON.stringify(peers));
    fs.renameSync(`${file}.new`, file);
    return file;
  };
  const peerSecret = randomBytes(24).toString("hex");
  const shared = {
    TS_MASTER_KEY: randomBytes(24).toString("hex"),
    TS_PEER_SECRET: peerSecret,
    TS_INTERNAL_BIND: "127.0.0.1",
    TS_OIDC_ISSUER: "http://busy-servers.test",
    TS_TENANCY_AUTHORITY_NODE: "gru-1",
    TS_CONTAINERS_AUTHORITY_NODE: "gru-1",
    TS_AUTH_RATE_LIMIT_PER_MINUTE: "6000",
    TS_S3_LOCAL_DIR: path.join(root, "s3"),
  };
  names.forEach((name, i) => {
    const dataDir = path.join(root, name);
    fs.mkdirSync(dataDir, { recursive: true });
    nodes.push(new ClusterNode(resolveServerBinary(), resolveDotnetRoot(), {
      name, region: "gru", port: port(i * 2), internalPort: port(i * 2 + 1), dataDir,
      env: { ...shared, TS_PEERS_FILE: peersOf(i, true), TS_INTERNAL_PORT: String(port(i * 2 + 1)) },
    }));
  });
  const node = (index: number): ClusterNode => {
    const found = nodes[index];
    ok(found !== undefined, `server ${index}`);
    return found;
  };
  const at = (index: number): HttpClient => new HttpClient(node(index).url);
  const holdsFile = (index: number, key: string): boolean => {
    const db = new DatabaseSync(path.join(node(index).spec.dataDir, "files.sqlite"), { readOnly: true });
    try {
      return db.prepare("SELECT 1 FROM objects WHERE object_key = ?").get(key) !== undefined;
    } finally {
      db.close();
    }
  };

  let token = "";
  let project = "";
  await step("three servers of one region share a database and a bucket", async () => {
    nodes.forEach((each) => each.start());
    await Promise.all(nodes.map((each) => each.waitReady(startLimitMs)));
    token = str(expectJson(await at(0).post("/auth/register", { email: `busy-${randomBytes(4).toString("hex")}@example.com`, password: "correct-horse-battery-staple", name: "Busy" }), 201, "register")["token"], "session");
    project = `/projects/${str(expectJson(await at(0).post("/projects", { name: "busy" }, { token }), 201, "project")["id"], "project id")}`;
    expectStatus(await at(0).post(`${project}/databases`, { name: "main" }, { token }), 201, "database");
    expectStatus(await at(0).post(`${project}/databases/main/collections`, { name: "notes", mode: "Schemaless" }, { token }), 201, "collection");
    expectStatus(await at(0).post(`${project}/buckets`, { name: "files" }, { token }), 201, "bucket");
    for (const index of [1, 2]) {
      await eventually(`everything on ${node(index).spec.name}`, 20_000, async () => (await at(index).get(`${project}/databases/main/collections/notes`, { token })).status === 200 && (await at(index).get(`${project}/buckets/files/objects`, { token })).status === 200);
    }
  });

  await step("a server that answers slowly does not keep the changes of the other servers waiting", async () => {
    peersOf(2, false);
    await delay(6_000);
    link.slow = true;
    expectStatus(await at(2).post(`${project}/databases/main/collections/notes/documents`, { id: "slow", n: 1 }, { token }), 201, "a write that only gru-3 has");
    await eventually("gru-1 reads from the slow gru-3", 30_000, () => link.held > 0);
    const waits: number[] = [];
    for (let i = 0; i < 3; i++) {
      const key = `while-slow-${i}.txt`;
      expectStatus(await at(1).send("PUT", `${project}/buckets/files/objects/${key}`, { token, body: "stored on gru-2" }), 200, "upload on gru-2");
      waits.push(await eventually(`${key} on gru-1`, 60_000, () => holdsFile(0, key)));
    }
    ok(Math.max(...waits) < heldBackMs / 2, `files of gru-2 came to gru-1 after ${waits.map((ms) => Math.round(ms)).join(", ")} ms while gru-3 held its answers back for ${heldBackMs} ms`);
    await eventually("the write of the slow server", 60_000, async () => (await at(0).get(`${project}/databases/main/collections/notes/documents/slow`, { token })).status === 200);
    link.slow = false;
    peersOf(2, true);
    equal((await at(1).get(`${project}/databases/main/collections/notes/documents/slow`, { token })).status, 200, "the write on gru-2");
  });

  await step("a server that stops during uploads leaves every confirmed file on the others", async () => {
    for (let round = 0; round < 2; round++) {
      const stored: string[] = [];
      let open = true;
      const uploads = Array.from({ length: 4 }, async (_, worker) => {
        for (let i = 0; open; i++) {
          const key = `stop-${round}-${worker}-${i}.txt`;
          const answer = await at(1).send("PUT", `${project}/buckets/files/objects/${key}`, { token, body: key }).catch(() => undefined);
          if (answer === undefined) return;
          if (answer.status === 200) stored.push(key);
        }
      });
      await delay(1_500);
      process.kill(node(1).pid ?? 0, "SIGTERM");
      equal((await node(1).waitExit(30_000))?.code, 0, "gru-2 stops by itself");
      open = false;
      await Promise.all(uploads);
      ok(stored.length > 20, `${stored.length} uploads before the stop`);
      for (const index of [0, 2]) {
        const missing = stored.filter((key) => !holdsFile(index, key));
        equal(missing.length, 0, `of ${stored.length} files that gru-2 confirmed, so many are not on ${node(index).spec.name} while gru-2 is off`);
      }
      node(1).start();
      await node(1).waitReady(startLimitMs);
      const [key = ""] = stored;
      equal((await at(1).get(`${project}/buckets/files/objects/${key}`, { token })).text, key, "a file on gru-2 after its next start");
    }
  });
}
