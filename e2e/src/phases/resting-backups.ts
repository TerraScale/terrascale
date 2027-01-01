import { randomBytes } from "node:crypto";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { arr, equal, num, obj, ok, str, type JsonObject } from "../assert.ts";
import { ClusterNode } from "../cluster.ts";
import type { Context } from "../context.ts";
import { expectJson, HttpClient } from "../http.ts";
import type { Step } from "../runner.ts";
import { reservePorts, resolveDotnetRoot, resolveServerBinary, serverLimits, startLimitMs } from "../server.ts";
import { upgradeToPro } from "./files-billing.ts";

const delay = (ms: number): Promise<void> => new Promise((resolve) => setTimeout(resolve, ms));

export async function restingBackupsPhase(_ctx: Context, step: Step): Promise<void> {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), "terrascale-resting-backups-"));
  const nodes: ClusterNode[] = [];
  try {
    await runRestingBackups(root, nodes, step);
  } finally {
    await Promise.all(nodes.map((node) => node.stop()));
    fs.rmSync(root, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 });
  }
}

async function runRestingBackups(root: string, nodes: ClusterNode[], step: Step): Promise<void> {
  const { ports } = await reservePorts(4);
  const places = ["gru-1", "sjc-1"].map((name, i) => ({ name, port: ports[i * 2] ?? 0, internalPort: ports[i * 2 + 1] ?? 0 }));
  const peersFile = path.join(root, "peers.json");
  fs.writeFileSync(peersFile, JSON.stringify(places.map(({ name, internalPort }) => ({ nodeId: name, region: name.slice(0, 3), host: "127.0.0.1", internalHttpPort: internalPort }))));
  const objects = path.join(root, "objects");
  const shared = {
    TS_MASTER_KEY: randomBytes(24).toString("hex"),
    TS_PEER_SECRET: randomBytes(24).toString("hex"),
    TS_PEERS_FILE: peersFile,
    TS_INTERNAL_BIND: "127.0.0.1",
    TS_REPLICATION_INTERVAL_MS: "250",
    TS_OIDC_ISSUER: "http://resting-backups.test",
    TS_AUTH_RATE_LIMIT_PER_MINUTE: "6000",
    TS_TENANCY_AUTHORITY_NODE: "gru-1",
    TS_STRIPE_WEBHOOK_SECRET: serverLimits.stripeWebhookSecret,
    TS_STRIPE_PRICE_PRO: serverLimits.stripeProPriceId,
    TS_S3_LOCAL_DIR: objects,
    TS_TIERED_ENABLED: "true",
    TS_BACKUPS_PACE_MS: "0",
  };
  const schedule = { TS_BACKUPS_SCHEDULE_ENABLED: "false" };
  const [owner, other] = places.map((place, i) => {
    const dataDir = path.join(root, place.name);
    fs.mkdirSync(dataDir, { recursive: true });
    const env = Object.assign(i === 0 ? schedule : { TS_BACKUPS_SCHEDULE_ENABLED: "false" }, shared, { TS_INTERNAL_PORT: String(place.internalPort) });
    const node = new ClusterNode(resolveServerBinary(), resolveDotnetRoot(), { ...place, region: place.name.slice(0, 3), dataDir, env });
    nodes.push(node);
    return node;
  });
  ok(owner !== undefined && other !== undefined, "two servers");
  const atOwner = new HttpClient(owner.url);
  const atOther = new HttpClient(other.url);
  let token = "";
  let base = "";
  const contents = new Map<string, readonly JsonObject[]>();

  const until = async (label: string, probe: () => boolean | Promise<boolean>, timeoutMs = 60_000): Promise<void> => {
    const deadline = Date.now() + timeoutMs;
    while (!(await probe())) {
      ok(Date.now() < deadline, `${label}\n${owner.logs.dump().split("\n").filter((line) => /backup|cold/i.test(line)).join("\n")}`);
      await delay(5);
    }
  };
  const documents = (name: string): string => `${base}/databases/${name}/collections/notes/documents`;
  const read = async (client: HttpClient, name: string): Promise<readonly JsonObject[]> => {
    const all: JsonObject[] = [];
    let cursor: string | undefined;
    do {
      const page = expectJson(await client.post(`${base}/databases/${name}/collections/notes/query`, { limit: 200, sort: [{ field: "id", direction: "Asc" }], ...(cursor === undefined ? {} : { cursor }) }, { token }), 200, `read ${name}`);
      all.push(...arr(page["items"], "items").map((item, i) => obj(obj(item, `item ${i}`)["data"], "data")));
      cursor = typeof page["nextCursor"] === "string" ? page["nextCursor"] : undefined;
    } while (cursor !== undefined);
    return all;
  };
  const fill = async (name: string, parts: number): Promise<void> => {
    expectJson(await atOwner.post(`${base}/databases`, { name }, { token }), 201, `create ${name}`);
    expectJson(await atOwner.post(`${base}/databases/${name}/collections`, { name: "notes", mode: "Schemaless" }, { token }), 201, `create ${name}.notes`);
    for (let part = 0; part < parts; part++) {
      const filled = Array.from({ length: 50 }, (_, i) => ({ id: `a${String(part * 50 + i).padStart(4, "0")}`, n: i, text: randomBytes(12_000).toString("base64") }));
      expectJson(await atOwner.post(`${base}/databases/${name}/collections/notes/bulk/insert`, { documents: filled }, { token }), 201, `fill ${name}`);
    }
    contents.set(name, await read(atOwner, name));
  };
  const storage = async (client: HttpClient, name: string): Promise<JsonObject> =>
    expectJson(await client.get(`${base}/databases/${name}/storage`, { token }), 200, `storage of ${name}`);
  const saved = async (name: string): Promise<readonly JsonObject[]> => {
    const listed = expectJson(await atOwner.get(`${base}/databases/${name}/backups`, { token }), 200, `backups of ${name}`);
    return arr(listed["items"], "backups").map((item, i) => obj(item, `backup ${i}`)).filter((item) => item["status"] === "completed");
  };
  const only = async (name: string): Promise<JsonObject> => {
    const found = await saved(name);
    equal(found.length, 1, `${name} has one backup`);
    return obj(found[0], "backup");
  };
  const restoreAndCompare = async (name: string): Promise<readonly JsonObject[]> => {
    const backup = await only(name);
    expectJson(await atOwner.delete(`${documents(name)}/a0000`, { token }), 200, `change ${name} after the backup`);
    const restored = expectJson(await atOwner.post(`${base}/databases/${name}/backups/${str(backup["id"], "backup id")}/restore`, {}, { token, timeoutMs: 60_000 }), 200, `restore ${name}`);
    ok(num(restored["restoreEpoch"], "restoreEpoch") >= 1, "restored");
    const now = await read(atOwner, name);
    const before = contents.get(name) ?? [];
    equal(now.slice(0, before.length), before, `${name} has the same content`);
    return now.slice(before.length);
  };
  const workFiles = (): string[] => {
    const directory = path.join(owner.spec.dataDir, "backups", ".work");
    return fs.existsSync(directory) ? fs.readdirSync(directory) : [];
  };

  await step("databases of several MB rest in object storage on both servers, one is changed elsewhere and one is damaged there", async () => {
    nodes.forEach((node) => node.start());
    await Promise.all(nodes.map((node) => node.waitReady(startLimitMs)));
    const registered = expectJson(await atOwner.post("/auth/register", { email: `resting-${randomBytes(4).toString("hex")}@example.com`, password: "correct-horse-battery-staple", name: "Resting" }), 201, "register");
    const session = str(registered["token"], "session");
    await upgradeToPro(atOwner, str(obj(registered["user"], "user")["id"], "user id"));
    base = `/projects/${str(expectJson(await atOwner.post("/projects", { name: "resting" }, { token: session }), 201, "create project")["id"], "project id")}`;
    token = str(expectJson(await atOwner.post(`${base}/keys`, { name: "resting", scopes: ["read", "write", "admin"] }, { token: session }), 201, "create key")["secret"], "api key");
    const names = ["busy", "changed", "damaged", "resting"];
    for (const name of names) {
      await fill(name, name === "busy" ? 12 : 6);
      await until(`${name} reaches the other server`, async () => (await atOther.get(`${documents(name)}/${name === "busy" ? "a0599" : "a0299"}`, { token })).status === 200);
    }
    let damaged = "";
    for (const name of names.slice(1)) {
      for (const client of [atOther, atOwner]) {
        let evicted = await client.post(`${base}/databases/${name}/evict`, {}, { token });
        await until(`${name} rests`, async () => evicted.status === 200 || (evicted = await client.post(`${base}/databases/${name}/evict`, {}, { token })).status === 200);
        if (name === "damaged") damaged = str(obj(evicted.body, "evicted")["s3Key"], "object");
      }
    }
    const [file] = fs.globSync(`**/${damaged}`, { cwd: objects });
    ok(file !== undefined, "the resting copy is an object");
    const handle = fs.openSync(path.join(objects, file), "r+");
    fs.writeSync(handle, randomBytes(64), 0, 64, 1_000_000);
    fs.closeSync(handle);
    await owner.stop();
    expectJson(await atOther.post(documents("changed"), { id: "z-late", n: 1, text: "written while the owner was away" }, { token }), 201, "write on the other server");
  });

  let written = 0;
  await step("the backup run wakes no unchanged database, takes in what another server has, and names a damaged resting copy", async () => {
    schedule.TS_BACKUPS_SCHEDULE_ENABLED = "true";
    owner.start();
    await owner.waitReady(startLimitMs);
    let writing = true;
    const writer = (async () => {
      while (writing) {
        expectJson(await atOwner.post(documents("busy"), { id: `w${String(written).padStart(6, "0")}`, n: written }, { token }), 201, "write during the backup");
        written++;
        await delay(5);
      }
    })();
    await Promise.race([writer, until("the run ends", () => owner.logs.dump().includes("Scheduled backups finished"), 90_000)]);
    writing = false;
    await writer;
    for (const [client, node] of [[atOwner, owner], [atOther, other]] as const) {
      equal((await storage(client, "resting"))["tier"], "cold", `an unchanged database keeps resting on ${node.spec.name}\n${node.logs.dump().split("\n").filter((line) => line.includes("_resting")).join("\n")}`);
    }
    equal(workFiles(), [], "no work files stay");
    const resting = await only("resting");
    const copy = await storage(atOwner, "resting");
    equal([resting["rawSha256"], resting["lastSeq"]], [copy["rawSha256"], copy["lastSeq"]], "the backup is the resting copy, so an unchanged database is passed over the next day");
    equal(await saved("damaged"), [], "a damaged copy never counts as a backup");
    ok(owner.logs.dump().split("\n").some((line) => line.includes("/damaged failed: ") && line.includes("Its resting copy cannot be used")), "the log names the damaged copy");
  });

  await step("backups made from a resting, a changed and a busy database restore with the same content", async () => {
    for (const name of ["busy", "changed", "resting"]) {
      const later = await restoreAndCompare(name);
      if (name === "busy") {
        equal(later.map((data) => data["n"]), later.map((_, i) => i), "writes during the backup are in it without a gap");
        ok(later.length <= written, "the backup holds no more than was written");
      } else {
        equal(later.length, name === "changed" ? 1 : 0, `${name} holds the late write of the other server only if there was one`);
      }
    }
  });

  await step("a server killed in the middle of a backup records nothing half done, and the next run saves the database", async () => {
    expectJson(await atOwner.delete(`${base}/databases/damaged`, { token }), 200, "delete damaged");
    await fill("late", 12);
    await owner.stop();
    owner.start();
    await owner.waitReady(startLimitMs);
    await until("the backup is being copied", () => workFiles().some((file) => file.endsWith(".tmp")));
    await owner.kill();
    ok(!owner.logs.dump().includes("_late completed"), "the kill comes before the end of the backup");
    schedule.TS_BACKUPS_SCHEDULE_ENABLED = "false";
    owner.start();
    await owner.waitReady(startLimitMs);
    equal(workFiles(), [], "the files of the killed backup are gone");
    equal(await saved("late"), [], "nothing is recorded for the killed backup");
    await owner.stop();
    schedule.TS_BACKUPS_SCHEDULE_ENABLED = "true";
    owner.start();
    await owner.waitReady(startLimitMs);
    await until("the next run saves it", () => owner.logs.dump().includes("_late completed"), 90_000);
    await restoreAndCompare("late");
  });
}
