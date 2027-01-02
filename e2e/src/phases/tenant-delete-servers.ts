import { randomBytes } from "node:crypto";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { equal, num, obj, ok, str } from "../assert.ts";
import { ClusterNode } from "../cluster.ts";
import type { Context } from "../context.ts";
import { expectJson, HttpClient } from "../http.ts";
import type { Step } from "../runner.ts";
import { reservePorts, resolveDotnetRoot, resolveServerBinary, serverLimits, startLimitMs } from "../server.ts";
import { upgradeToPro } from "./files-billing.ts";
import { codeOf, TenantProject } from "./tenant-delete.ts";

const places = [["gru-1", "gru"], ["gru-2", "gru"], ["fra-1", "fra"]] as const;
type Name = (typeof places)[number][0];

const delay = (ms: number): Promise<void> => new Promise((resolve) => setTimeout(resolve, ms));

export async function eventually(label: string, probe: () => Promise<string | undefined>, timeoutMs = 30_000): Promise<void> {
  const deadline = Date.now() + timeoutMs;
  let last = await probe();
  while (last !== undefined) {
    ok(Date.now() < deadline, `${label}: ${last}`);
    await delay(100);
    last = await probe();
  }
}

export class TenantServers {
  readonly root = fs.mkdtempSync(path.join(os.tmpdir(), "terrascale-tenant-delete-"));
  readonly http = {} as Record<Name, HttpClient>;
  readonly #nodes = new Map<Name, ClusterNode>();
  #ports: readonly number[] = [];
  #shared: Record<string, string> = {};

  async prepare(): Promise<void> {
    this.#ports = (await reservePorts(places.length * 2)).ports;
    const peersFile = path.join(this.root, "peers.json");
    fs.writeFileSync(peersFile, JSON.stringify(places.map(([nodeId, region], i) => ({ nodeId, region, host: "127.0.0.1", internalHttpPort: this.#port(i * 2 + 1) }))));
    fs.mkdirSync(path.join(this.root, "s3"));
    this.#shared = {
      TS_MASTER_KEY: randomBytes(24).toString("hex"),
      TS_PEER_SECRET: randomBytes(24).toString("hex"),
      TS_INTERNAL_BIND: "127.0.0.1",
      TS_PEERS_FILE: peersFile,
      TS_S3_LOCAL_DIR: path.join(this.root, "s3"),
      TS_OIDC_ISSUER: "http://tenant-delete.test",
      TS_AUTH_RATE_LIMIT_PER_MINUTE: "6000",
      TS_REPLICATION_INTERVAL_MS: "250",
      TS_STRIPE_WEBHOOK_SECRET: serverLimits.stripeWebhookSecret,
      TS_STRIPE_PRICE_PRO: serverLimits.stripeProPriceId,
    };
    places.forEach(([name], i) => {
      this.http[name] = new HttpClient(`http://127.0.0.1:${this.#port(i * 2)}`);
    });
  }

  async start(names: readonly Name[], deciding: Name = "gru-1", binary = resolveServerBinary()): Promise<void> {
    await Promise.all(names.map(async (name) => {
      await this.stop([name]);
      const i = places.findIndex(([each]) => each === name);
      const dataDir = path.join(this.root, name);
      fs.mkdirSync(dataDir, { recursive: true });
      const env = { ...this.#shared, TS_TENANCY_AUTHORITY_NODE: deciding, TS_INTERNAL_PORT: String(this.#port(i * 2 + 1)) };
      const node = new ClusterNode(binary, resolveDotnetRoot(), { name, region: name.slice(0, 3), port: this.#port(i * 2), internalPort: this.#port(i * 2 + 1), dataDir, env });
      this.#nodes.set(name, node);
      node.start();
      await node.waitReady(startLimitMs);
    }));
  }

  async stop(names: readonly Name[] = places.map(([name]) => name)): Promise<void> {
    await Promise.all(names.map((name) => this.#nodes.get(name)?.stop()));
  }

  async close(): Promise<void> {
    await this.stop();
    fs.rmSync(this.root, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 });
  }

  all(): HttpClient[] {
    return places.map(([name]) => this.http[name]);
  }

  logs(): string {
    return [...this.#nodes.values()].map((node) => `--- ${node.spec.name} ---\n${node.logs.dump()}`).join("\n");
  }

  async project(): Promise<TenantProject> {
    const http = this.http["gru-1"];
    const registered = expectJson(await http.post("/auth/register", { email: `owner-${randomBytes(4).toString("hex")}@example.com`, password: "correct-horse-battery-staple", name: "owner" }), 201, "register");
    const token = str(registered["token"], "session");
    expectJson(await http.post("/projects", { name: "personal" }, { token }), 201, "personal project");
    await upgradeToPro(http, str(obj(registered["user"], "user")["id"], "user id"));
    const project = new TenantProject(str(expectJson(await http.post("/projects", { name: "tenants" }, { token }), 201, "project")["id"], "project id"), token);
    await project.enable(http);
    await this.everywhere("the project is known", async (each) => ((await each.get(`${project.base}/tenancy`, { token })).status === 200 ? undefined : "not yet"));
    return project;
  }

  async everywhere(label: string, probe: (http: HttpClient) => Promise<string | undefined>): Promise<void> {
    await Promise.all(this.all().map((http) => eventually(`${label} on ${http.baseUrl}`, () => probe(http))));
  }

  #port(index: number): number {
    return num(this.#ports[index], `port ${index}`);
  }
}

export const answers = (status: number, ask: (http: HttpClient) => Promise<{ readonly status: number }>) =>
  async (http: HttpClient): Promise<string | undefined> => {
    const seen = (await ask(http)).status;
    return seen === status ? undefined : `answers ${seen}, not ${status}`;
  };

export async function tenantDeleteServersPhase(_ctx: Context, runStep: Step): Promise<void> {
  const servers = new TenantServers();
  const step: Step = (name, body) => runStep(name, async () => {
    try {
      await body();
    } catch (error) {
      console.log(servers.logs());
      throw error;
    }
  });
  try {
    await servers.prepare();
    await run(servers, step);
  } finally {
    await servers.close();
  }
}

async function run(servers: TenantServers, step: Step): Promise<void> {
  const { "gru-1": deciding, "gru-2": neighbour, "fra-1": europe } = servers.http;
  let project = new TenantProject("", "");
  const base = (): string => project.base;

  const noneLost = async (): Promise<void> => servers.everywhere("every tenant database belongs to a tenant", async (http) => {
    for (const database of await project.tenantDatabases(http)) {
      const tenant = await project.read(http, database.tenantId);
      if (tenant.status !== 200) return `${database.name} belongs to ${database.tenantId}, which answers ${tenant.status}`;
    }
    return undefined;
  });

  await step("a tenant deleted on one of three servers is gone on all, its key and token end, and its name is free under a new ID", async () => {
    await servers.start(["gru-1", "gru-2", "fra-1"]);
    project = await servers.project();
    const acme = await project.create(europe, "acme");
    const database = await project.database(neighbour, acme);
    const key = await project.key(neighbour, "acme-key", { mode: "selected", ids: [acme] });
    await servers.everywhere("the key works", answers(200, (http) => http.get(`${base()}/databases/${database}`, { token: key.secret })));
    equal(codeOf(await project.remove(europe, acme), 409, "delete with a database"), "tenant_has_databases", "refused through a server that does not decide");
    expectJson(await project.removeDatabase(neighbour, database), 200, "delete the database on gru-2");
    expectJson(await project.remove(neighbour, acme), 200, "the tenant right after its database, on the same server");
    await servers.everywhere("the tenant is gone", answers(404, (http) => project.read(http, acme)));
    await servers.everywhere("the key is refused", answers(401, (http) => http.get("/auth/key", { token: key.secret })));
    for (const http of servers.all()) {
      equal(codeOf(await project.remove(http, acme), 404, "repeat"), "tenant_not_found", "a repeat answers 404 on every server");
    }
    const again = await project.create(europe, "acme");
    ok(again !== acme, "the name has a new ID");
    await servers.everywhere("the new tenant is known", answers(200, (http) => project.read(http, again)));
    const buckets = `${base()}/tenants/${again}/buckets`;
    const credentials = { token: project.token };
    expectJson(await europe.post(buckets, { name: "receipts" }, credentials), 201, "create a tenant bucket through fra-1");
    equal(codeOf(await project.remove(neighbour, again), 409, "delete from gru-2"), "tenant_has_buckets", "the authority sees the new bucket immediately");
    expectJson(await deciding.delete(`${buckets}/receipts`, credentials), 200, "delete the bucket on the deciding node");
    expectJson(await project.remove(europe, again), 200, "clean up");
  });

  await step("a delete against a new database, a rename, the same name and a new key on other servers leaves no lost database and opens no new tenant", async () => {
    const tally = { database: { deleted: 0, refused: 0 }, ensure: { gone: 0, kept: 0 } };
    for (let round = 0; round < 12; round++) {
      const name = `race-${round}`;
      const tenantId = await project.create(deciding, name);
      await servers.everywhere("known", answers(200, (http) => project.read(http, tenantId)));
      const [removed, added] = await Promise.all([
        delay(round % 3 === 0 ? 4 : 0).then(() => project.remove(europe, tenantId)),
        delay(round % 3 === 1 ? 4 : 0).then(() => project.addDatabase(neighbour, tenantId)),
      ]);
      ok((removed.status === 200 && added.status === 404) || (removed.status === 409 && added.status === 200), `one of them wins: delete ${removed.status}, database ${added.status} ${added.text}`);
      tally.database[removed.status === 200 ? "deleted" : "refused"]++;
      if (added.status === 200) {
        expectJson(await project.removeDatabase(neighbour, str(obj(added.body, "database")["name"], "name")), 200, "delete the winning database");
        expectJson(await project.remove(neighbour, tenantId), 200, "delete the tenant after it");
      }
    }
    await noneLost();
    for (let round = 0; round < 12; round++) {
      const name = `again-${round}`;
      const tenantId = await project.create(deciding, name);
      await servers.everywhere("known", answers(200, (http) => project.read(http, tenantId)));
      const [removed, ensured, key] = await Promise.all([
        delay(round % 3 === 0 ? 4 : 0).then(() => project.remove(europe, tenantId)),
        delay(round % 3 === 1 ? 4 : 0).then(() => project.ensure(neighbour, name, `Renamed ${round}`)),
        project.key(neighbour, `late-${round}`, { mode: "selected", ids: [tenantId] }),
      ]);
      equal([removed.status, ensured.status], [200, 200], "both answer");
      const answered = str(obj(ensured.body, "ensured")["id"], "id");
      tally.ensure[answered === tenantId ? "gone" : "kept"]++;
      await servers.everywhere("one outcome", async (http) => {
        const found = (await project.named(http, name)).map((tenant) => tenant["id"]);
        const expected = answered === tenantId ? [] : [answered];
        return JSON.stringify(found) === JSON.stringify(expected) ? undefined : `${JSON.stringify(found)}, not ${JSON.stringify(expected)}`;
      });
      const next = await project.create(europe, name);
      ok(next !== tenantId, "never the old ID");
      const database = await project.database(europe, next);
      await servers.everywhere("the new database is known", answers(200, (http) => http.get(`${base()}/databases/${database}`, { token: project.token })));
      for (const http of servers.all()) {
        const opened = (await http.get(`${base()}/databases/${database}`, { token: key.secret })).status;
        ok([401, 404].includes(opened), `a key made during the delete does not open the new tenant (${opened})`);
        const made = (await project.ensure(http, name, "Taken over", key.secret)).status;
        ok([401, 403, 409].includes(made), `nor does it rename the new tenant (${made})`);
      }
      expectJson(await project.removeDatabase(europe, database), 200, "delete the database");
      expectJson(await project.remove(europe, next), 200, "delete the tenant");
    }
    await noneLost();
    console.log(`    delete against a new database: ${tally.database.deleted} deleted, ${tally.database.refused} refused; against the same name: ${tally.ensure.gone} answered the old tenant, ${tally.ensure.kept} made a new one`);
  });

  await step("a key change made while a delete runs stays: rights are not given back, a moved key is not revoked, a rotated key keeps its other tenant and a revoked key stays revoked", async () => {
    const [gone, kept] = [await project.create(deciding, "keys-gone"), await project.create(deciding, "keys-kept")];
    const kinds = ["narrow", "move", "rotate", "revoke"] as const;
    const keys = await Promise.all(Array.from({ length: 80 }, async (_, i) => {
      const kind = kinds[i % kinds.length] as (typeof kinds)[number];
      return { kind, ...(await project.key(deciding, `${kind}-${i}`, { mode: "selected", ids: kind === "move" ? [gone] : [gone, kept] })) };
    }));
    const latest = keys.toSorted((a, b) => (a.id < b.id ? -1 : 1)).slice(40);
    const only = { mode: "selected", ids: [kept] };
    const path = (id: string) => `${base()}/keys/${id}`;
    const change = {
      narrow: (id: string) => deciding.send("PATCH", path(id), { token: project.token, json: { scopes: ["db:read"], tenants: only } }),
      move: (id: string) => deciding.send("PATCH", path(id), { token: project.token, json: { tenants: only } }),
      rotate: (id: string) => deciding.post(`${path(id)}/rotate`, {}, { token: project.token }),
      revoke: (id: string) => deciding.delete(path(id), { token: project.token }),
    };
    const removing = project.remove(deciding, gone);
    await delay(20);
    const changed = await Promise.all(latest.map(async (key) => ({ key, answer: await change[key.kind](key.id) })));
    expectJson(await removing, 200, "the delete");
    for (const { key, answer } of changed) {
      if (key.kind === "move" && answer.status === 404) continue;
      ok([200, 201].includes(answer.status), `${key.kind}: ${answer.status} ${answer.text}`);
      const secret = key.kind === "rotate" ? str(obj(answer.body, "rotated")["secret"], "secret") : key.secret;
      const seen = await deciding.get("/auth/key", { token: secret });
      if (key.kind === "revoke") {
        equal(seen.status, 401, "a revoked key stays revoked");
        continue;
      }
      const body = obj(expectJson(seen, 200, `${key.kind} after the delete`), "key");
      equal(obj(body["tenants"], "tenants")["ids"], [kept], `${key.kind}: the key reaches the other tenant only`);
      equal(body["scopes"], key.kind === "narrow" ? ["db:read"] : ["db:read", "db:write", "tenancy:manage"], `${key.kind}: its scopes`);
    }
    expectJson(await project.remove(deciding, kept), 200, "clean up");
  });

  await step("a server that was away during the delete drops its old copy, and without the deciding server nothing changes", async () => {
    const tenantId = await project.create(deciding, "away");
    const key = await project.key(deciding, "away-key", { mode: "selected", ids: [tenantId] });
    await servers.everywhere("the key works", answers(200, (http) => http.get("/auth/key", { token: key.secret })));
    await servers.stop(["fra-1"]);
    expectJson(await project.remove(neighbour, tenantId), 200, "delete while fra-1 is away");
    const again = await project.create(neighbour, "away");
    await servers.stop(["gru-1", "gru-2"]);
    await servers.start(["fra-1"]);
    equal((await project.read(europe, tenantId)).status, 200, "fra-1 comes back alone with old data");
    equal((await project.remove(europe, tenantId)).status, 503, "it cannot delete alone");
    equal((await project.addDatabase(europe, tenantId)).status, 503, "nor add a database to the deleted tenant");
    equal((await project.ensure(europe, "away", "Old view")).status, 503, "nor rename it");
    await servers.start(["gru-1", "gru-2"]);
    await servers.everywhere("the old tenant is gone", answers(404, (http) => project.read(http, tenantId)));
    await servers.everywhere("the new tenant stays", answers(200, (http) => project.read(http, again)));
    await servers.everywhere("the old key is refused", answers(401, (http) => http.get("/auth/key", { token: key.secret })));
    expectJson(await project.remove(europe, again), 200, "clean up");
  });

  for (const order of ["before", "after"] as const) {
    await step(`two servers that both decided while cut off: a database made ${order} the delete can be found and deleted`, () => bothDecided(servers, project, order));
  }
}

export async function bothDecided(servers: TenantServers, project: TenantProject, order: "before" | "after"): Promise<void> {
  const { "gru-1": deciding, "gru-2": neighbour, "fra-1": europe } = servers.http;
  const name = `split-${order}`;
  const tenantId = await project.create(deciding, name);
  const key = await project.key(deciding, `${name}-key`, { mode: "selected", ids: [tenantId] });
  const wide = await project.key(deciding, `${name}-all`, { mode: "all" });
  await servers.everywhere("known", answers(200, (http) => http.get("/auth/key", { token: wide.secret })));
  await servers.everywhere("known", answers(200, (http) => project.read(http, tenantId)));
  await servers.stop();
  let database = "";
  let again = "";
  const inEurope = async (): Promise<void> => {
    await servers.start(["fra-1"], "fra-1");
    expectJson(await project.ensure(europe, name, "Renamed in Europe"), 200, "rename on the cut-off server");
    database = await project.database(europe, tenantId);
    await servers.stop();
  };
  const inBrazil = async (): Promise<void> => {
    await servers.start(["gru-1"]);
    expectJson(await project.remove(deciding, tenantId), 200, "delete on the deciding server");
    again = await project.create(deciding, name);
    ok(again !== tenantId, "a new ID");
    await servers.stop();
  };
  await (order === "before" ? inEurope().then(inBrazil) : inBrazil().then(inEurope));
  await servers.start(["gru-1", "gru-2", "fra-1"]);
  const open = (http: HttpClient, token: string) => http.get(`${project.base}/databases/${database}`, { token });
  await servers.everywhere("the database is listed", async (http) => ((await project.tenantDatabases(http)).some((each) => each.name === database) ? undefined : "missing"));
  const winner = order === "before" ? again : tenantId;
  await servers.everywhere("the later write stays", async (http) => {
    const found = (await project.named(http, name)).map((tenant) => tenant["id"]);
    return found.length === 1 && found[0] === winner ? undefined : `${JSON.stringify(found)}, not ${winner}`;
  });
  await servers.everywhere("the old key is refused", answers(401, (http) => open(http, key.secret)));
  await servers.everywhere("a key for all tenants opens it", answers(200, (http) => open(http, wide.secret)));
  await servers.everywhere("an admin opens it", answers(200, (http) => open(http, project.token)));
  const refused = await project.remove(europe, tenantId);
  equal(codeOf(refused, 409, "delete the old tenant"), "tenant_has_databases", "the old tenant ID still names its database");
  equal(obj(refused.body, "409")["databases"], [database], "by name");
  expectJson(await project.removeDatabase(neighbour, database), 200, "an admin deletes it");
  equal((await project.remove(neighbour, tenantId)).status, order === "before" ? 404 : 200, "then nothing of the old tenant is left");
  const next = await project.create(neighbour, name);
  equal(next, again, "the newer tenant stayed, or came back with its own ID once the old one was deleted");
  expectJson(await project.remove(neighbour, next), 200, "clean up");
}
