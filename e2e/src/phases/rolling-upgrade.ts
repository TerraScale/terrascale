import { randomBytes } from "node:crypto";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { arr, equal, num, obj, ok, str } from "../assert.ts";
import { ClusterNode } from "../cluster.ts";
import type { Context } from "../context.ts";
import { expectJson, expectStatus, HttpClient } from "../http.ts";
import { linkedCollections, relationsIn } from "../linked-schema.ts";
import { linkToken, waitForMail } from "../mail.ts";
import { resolvePreviousServerBinary, resolveRuntimeOf } from "../previous-server.ts";
import type { Step } from "../runner.ts";
import { reservePorts, resolveServerBinary, startLimitMs } from "../server.ts";

type NodeName = "gru-1" | "gru-2";
type Check = { readonly name: string; readonly holds: () => Promise<boolean> };
type Site = { readonly name: NodeName; readonly port: number; readonly internalPort: number; readonly http: HttpClient; node: ClusterNode | undefined; build: string };

const delay = (ms: number): Promise<void> => new Promise((resolve) => setTimeout(resolve, ms));

export async function rollingUpgradePhase(_ctx: Context, step: Step): Promise<void> {
  const previous = resolvePreviousServerBinary();
  if (previous === undefined) {
    console.log("  skipped: TS_PREVIOUS_SERVER_BIN does not name the live server");
    return;
  }
  const root = fs.mkdtempSync(path.join(os.tmpdir(), "terrascale-upgrade-e2e-"));
  const nodes: ClusterNode[] = [];
  try {
    await run(root, nodes, step, previous, resolveServerBinary());
  } finally {
    await Promise.all(nodes.map((node) => node.stop()));
    fs.rmSync(root, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 });
  }
}

async function run(root: string, nodes: ClusterNode[], runStep: Step, previous: string, current: string): Promise<void> {
  const mailDir = path.join(root, "mail");
  fs.mkdirSync(mailDir, { recursive: true });
  const secretFile = (name: string): string => {
    const file = path.join(root, name);
    fs.writeFileSync(file, `upgrade-${name}-${randomBytes(24).toString("hex")}\n`, { mode: 0o600 });
    return file;
  };
  const [p1, i1, p2, i2] = (await reservePorts(4)).ports;
  ok(p1 !== undefined && i1 !== undefined && p2 !== undefined && i2 !== undefined, "four reserved ports");
  const first: Site = { name: "gru-1", port: p1, internalPort: i1, http: new HttpClient(`http://127.0.0.1:${p1}`), node: undefined, build: "" };
  const second: Site = { name: "gru-2", port: p2, internalPort: i2, http: new HttpClient(`http://127.0.0.1:${p2}`), node: undefined, build: "" };
  const sites = [first, second] as const;
  const otherThan = (site: Site): Site => (site === first ? second : first);
  const peersFile = path.join(root, "peers.json");
  fs.writeFileSync(peersFile, JSON.stringify(sites.map((site) => ({ nodeId: site.name, region: "gru", host: "127.0.0.1", internalHttpPort: site.internalPort }))));
  const sharedEnv = {
    TS_MASTER_KEY_FILE: secretFile("master_key"),
    TS_PEER_SECRET_FILE: secretFile("peer_secret"),
    TS_REPLICATION_INTERVAL_MS: "250",
    TS_INTERNAL_BIND: "127.0.0.1",
    TS_PEERS_FILE: peersFile,
    TS_OIDC_ISSUER: "http://upgrade-cluster.test",
    TS_SMTP_CAPTURE_DIR: mailDir,
    TS_PLATFORM_SPLIT: "true",
    TS_TENANCY_AUTHORITY_NODE: "gru-1",
    TS_CONTAINERS_AUTHORITY_NODE: "gru-1",
    TS_AUTH_RATE_LIMIT_PER_MINUTE: "6000",
  };
  const boot = async (site: Site, binary: string): Promise<void> => {
    await site.node?.stop();
    const dataDir = path.join(root, `${site.name}-data`);
    fs.mkdirSync(dataDir, { recursive: true });
    site.node = new ClusterNode(binary, resolveRuntimeOf(binary), { name: site.name, region: "gru", port: site.port, internalPort: site.internalPort, dataDir, env: { ...sharedEnv, TS_INTERNAL_PORT: String(site.internalPort) } });
    site.build = binary === previous ? "the live server" : "this build";
    nodes.push(site.node);
    site.node.start();
    await site.node.waitReady(startLimitMs);
  };

  const binaryOf = (site: Site): string => (site.build === "this build" ? current : previous);
  let undoRound = 0;
  const document = async (site: Site, collection: string, id: string): Promise<Record<string, unknown> | undefined> => {
    const res = await site.http.get(`${database}/collections/${collection}/documents/${id}`, { token });
    return res.status === 200 ? obj(expectJson(res, 200, id)["data"], id) : undefined;
  };
  const overruledDelete = async (deleter: Site, editor: Site): Promise<void> => {
    undoRound += 1;
    const team = `team-${undoRound}`;
    expectJson(await deleter.http.post(`${database}/collections/teams/documents`, { id: team, n: 1 }, { token }), 201, `team ${team}`);
    expectJson(await deleter.http.post(`${database}/collections/members/documents`, { id: `${team}-member`, team_id: team }, { token }), 201, "member");
    expectJson(await deleter.http.post(`${database}/collections/tags/documents`, { id: `${team}-tag`, team_id: team }, { token }), 201, "tag");
    const seen = Date.now() + 30_000;
    while ((await document(editor, "tags", `${team}-tag`))?.["team_id"] !== team && Date.now() < seen) await delay(150);
    await editor.node?.stop();
    expectJson(await deleter.http.delete(`${database}/collections/teams/documents/${team}`, { token }), 200, `delete ${team} on ${deleter.name}`);
    await deleter.node?.stop();
    await boot(editor, binaryOf(editor));
    expectJson(await editor.http.send("PATCH", `${database}/collections/teams/documents/${team}`, { token, json: { n: 2 } }), 200, `edit ${team} on ${editor.name}`);
    await boot(deleter, binaryOf(deleter));
    for (const site of sites) {
      const deadline = Date.now() + 30_000;
      let state = "";
      do {
        const [kept, member, tag] = await Promise.all([document(site, "teams", team), document(site, "members", `${team}-member`), document(site, "tags", `${team}-tag`)]);
        state = `team n=${String(kept?.["n"])}, member ${member === undefined ? "missing" : "kept"}, tag team_id=${String(tag?.["team_id"])}`;
        if (state === `team n=2, member kept, tag team_id=${team}`) break;
        await delay(150);
      } while (Date.now() < deadline);
      equal(state, `team n=2, member kept, tag team_id=${team}`, `a delete on ${deleter.build} overruled by an edit on ${editor.build}, seen on ${site.name}`);
    }
  };

  const step: Step = (name, body) => runStep(name, async () => {
    try {
      await body();
    } catch (error) {
      for (const site of sites) console.log(`  --- log of ${site.name}, ${site.build} ---\n${site.node?.logs.dump() ?? ""}`);
      throw error;
    }
  });

  const email = `upgrade-${randomBytes(4).toString("hex")}@example.com`;
  const password = "correct-horse-battery-staple";
  let token = "";
  let orders = "";
  let database = "";
  let bucket = "";
  const sessions = new Map<string, string>();
  const written = new Map<string, number>();
  const removed = new Set<string>();
  const files = new Map<string, Buffer>();
  const removedFiles = new Set<string>();

  const write = async (site: Site, id: string, total: number): Promise<void> => {
    expectJson(await site.http.post(`${orders}/documents`, { id, total }, { token }), 201, `write ${id} on ${site.name}`);
    written.set(id, total);
  };
  const update = async (site: Site, id: string): Promise<void> => {
    expectJson(await site.http.send("PATCH", `${orders}/documents/${id}`, { token, json: { total: 100 } }), 200, `update ${id} on ${site.name}`);
    written.set(id, 100);
  };
  const remove = async (site: Site, id: string): Promise<void> => {
    expectJson(await site.http.delete(`${orders}/documents/${id}`, { token }), 200, `delete ${id} on ${site.name}`);
    written.delete(id);
    removed.add(id);
  };
  const upload = async (site: Site, key: string): Promise<void> => {
    const bytes = randomBytes(8 * 1024);
    expectJson(await site.http.send("PUT", `${bucket}/objects/${key}`, { token, body: bytes }), 200, `upload ${key} on ${site.name}`);
    files.set(key, bytes);
  };
  const removeFile = async (site: Site, key: string): Promise<void> => {
    expectJson(await site.http.delete(`${bucket}/objects/${key}`, { token }), 200, `delete ${key} on ${site.name}`);
    files.delete(key);
    removedFiles.add(key);
  };
  const work = async (site: Site, round: string): Promise<void> => {
    const prefix = `${round}-${site.name}`;
    for (let i = 0; i < 5; i += 1) await write(site, `${prefix}-${i}`, i);
    await remove(site, `${prefix}-4`);
    await upload(site, `${prefix}-kept`);
    await upload(site, `${prefix}-dropped`);
    sessions.set(prefix, str(expectJson(await site.http.post("/auth/login", { email, password }), 200, `sign in on ${site.name}`)["token"], "token"));
  };
  const changeWorkOf = async (author: Site, round: string): Promise<void> => {
    const prefix = `${round}-${author.name}`;
    await update(otherThan(author), `${prefix}-0`);
    await remove(otherThan(author), `${prefix}-1`);
    await removeFile(otherThan(author), `${prefix}-dropped`);
  };

  const checksOn = (site: Site): Check[] => [
    { name: "the bucket", holds: async () => (await site.http.get(`${bucket}/objects`, { token })).status === 200 },
    ...[...written].map(([id, total]) => ({
      name: id,
      holds: async () => {
        const res = await site.http.get(`${orders}/documents/${id}`, { token });
        return res.status === 200 && num(obj(expectJson(res, 200, id)["data"], id)["total"], "total") === total;
      },
    })),
    ...[...removed].map((id) => ({ name: `${id} deleted`, holds: async () => (await site.http.get(`${orders}/documents/${id}`, { token })).status === 404 })),
    ...[...files].map(([key, bytes]) => ({
      name: `file ${key}`,
      holds: async () => {
        const file = await site.http.binary(`${bucket}/objects/${key}`, token);
        return file.status === 200 && Buffer.compare(file.bytes, bytes) === 0;
      },
    })),
    ...[...removedFiles].map((key) => ({ name: `file ${key} deleted`, holds: async () => (await site.http.binary(`${bucket}/objects/${key}`, token)).status === 404 })),
    ...[...sessions].map(([origin, session]) => ({
      name: `count of ${written.size} with the session of ${origin}`,
      holds: async () => {
        const res = await site.http.get(`${orders}/count`, { token: session });
        return res.status === 200 && num(expectJson(res, 200, "count")["count"], "count") === written.size;
      },
    })),
  ];
  const settled = async (situation: string): Promise<void> => {
    for (const site of sites) {
      const deadline = Date.now() + 30_000;
      let open = checksOn(site);
      do {
        const results = await Promise.all(open.map((check) => check.holds()));
        open = open.filter((_, i) => results[i] !== true);
        if (open.length > 0) await delay(150);
      } while (open.length > 0 && Date.now() < deadline);
      equal(open.map((check) => check.name), [], `${situation}: missing or wrong on ${site.name}`);
    }
  };
  const exchange = async (round: string): Promise<void> => {
    await Promise.all(sites.map((site) => work(site, round)));
    await settled(`${round}, new work`);
    await Promise.all(sites.map((site) => changeWorkOf(site, round)));
    await settled(`${round}, changes to the work of the other node`);
  };
  const replace = async (site: Site, binary: string, round: string): Promise<void> => {
    const other = otherThan(site);
    await site.node?.stop();
    await work(other, `${round}-alone`);
    let ready = false;
    const keepWriting = async (): Promise<void> => {
      for (let i = 0; !ready; i += 1) {
        await write(other, `${round}-meanwhile-${i}`, i);
        await delay(250);
      }
    };
    await Promise.all([boot(site, binary).finally(() => { ready = true; }), keepWriting()]);
    await settled(`${round}, after the restart`);
    await exchange(round);
  };

  let upgradeProject = "";
  const renamesProject = async (round: string): Promise<void> => {
    for (const site of sites) {
      expectStatus(await site.http.send("PATCH", `/projects/${upgradeProject}`, { token, json: { name: `upgrade_${round}_${site.name.replace("-", "_")}` } }), 200, `${round}: the project is renamed through ${site.name} (${site.build})`);
    }
  };

  const large = linkedCollections(100);
  const largeDatabases = new Map<string, string>();
  const largeTenant = async (tenant: string, writer: Site): Promise<void> => {
    const project = `/projects/${upgradeProject}`;
    const id = str(expectJson(await first.http.post(`${project}/tenants`, { type: "organization", externalId: tenant, displayName: tenant }, { token }), 200, `tenant ${tenant}`)["id"], "tenant id");
    const listed = expectJson(await first.http.get(`${project}/database-directory?tenantId=${id}`, { token }), 200, "directory");
    const name = str(obj(obj(arr(listed["items"], "items")[0], "entry")["database"], "database")["name"], "database name");
    const url = `${project}/databases/${name}`;
    const known = Date.now() + 30_000;
    while ((await writer.http.get(url, { token })).status !== 200 && Date.now() < known) await delay(150);
    expectJson(await writer.http.send("POST", `${url}/collections/part_000/documents`, { token, json: { id: tenant, title: `lantern ${tenant}` }, timeoutMs: 60_000 }), 201, `first write of ${tenant} through ${writer.build}`);
    largeDatabases.set(tenant, url);
    await largeSettled(`${tenant}, set up by ${writer.build}`);
  };
  const largeSettled = async (situation: string): Promise<void> => {
    for (const site of sites) {
      for (const [tenant, url] of largeDatabases) {
        const deadline = Date.now() + 30_000;
        let state = "";
        const wanted = `${large.length} collections, ${relationsIn(large)} relations, search finds ${tenant}, plain search answers 200`;
        while (state !== wanted && Date.now() < deadline) {
          if (state !== "") await delay(150);
          const [listed, found, plain] = await Promise.all([
            site.http.get(`${url}/collections`, { token }),
            site.http.post(`${url}/collections/part_000/search`, { query: "lantern" }, { token }),
            site.http.post(`${url}/collections/part_001/search`, { query: "lantern" }, { token }),
          ]);
          const items = listed.status === 200 ? arr(expectJson(listed, 200, "collections")["items"], "items") : [];
          const hits = found.status === 200 ? arr(expectJson(found, 200, "search")["items"], "items").map((item) => obj(item, "hit")["id"]) : [];
          state = `${items.length} collections, ${relationsIn(items)} relations, search finds ${hits.join(",")}, plain search answers ${plain.status}`;
        }
        equal(state, wanted, `${situation}: ${tenant} on ${site.name} (${site.build})`);
      }
    }
  };

  await step("the live server runs on both nodes with an account, a database, documents and files", async () => {
    await Promise.all(sites.map((site) => boot(site, previous)));
    token = str(expectJson(await first.http.post("/auth/register", { email, password, name: "Upgrade" }), 201, "register")["token"], "token");
    const mail = await waitForMail(mailDir, email, "Verify", new Set<string>(), 15_000);
    expectStatus(await first.http.post("/auth/verify-email", { token: linkToken(mail, "/verify-email") }, { token }), 200, "verify");
    const projectId = str(expectJson(await first.http.post("/projects", { name: "upgrade" }, { token }), 201, "project")["id"], "project id");
    upgradeProject = projectId;
    expectJson(await first.http.post(`/projects/${projectId}/databases`, { name: "main" }, { token }), 201, "database");
    database = `/projects/${projectId}/databases/main`;
    orders = `${database}/collections/orders`;
    expectJson(await first.http.post(`${database}/collections`, { name: "teams", mode: "Schemaless" }, { token }), 201, "teams");
    for (const [name, onDelete] of [["members", "Cascade"], ["tags", "SetNull"]] as const) {
      expectJson(await first.http.post(`${database}/collections`, { name, mode: "Schema", fields: [{ name: "team_id", type: "Ref", refCollection: "teams", onDelete }] }, { token }), 201, name);
    }
    expectJson(await first.http.post(`/projects/${projectId}/databases/main/collections`, { name: "orders", mode: "Schemaless" }, { token }), 201, "collection");
    bucket = `/projects/${projectId}/buckets/kept`;
    expectJson(await first.http.post(`/projects/${projectId}/buckets`, { name: "kept" }, { token }), 201, "bucket");
    sessions.set("the registration", token);
    await settled("live, a new account");
    await exchange("live");
  });

  await step("this build on one node and the live server on the other exchange every write, delete, file and session", async () => {
    await replace(first, current, "half");
    await overruledDelete(first, second);
    await settled("half, after a delete was overruled");
    await renamesProject("half");
  });

  await step("a template with 100 collections published by this build is set up by either build and complete on both", async () => {
    const project = `/projects/${upgradeProject}`;
    expectJson(await first.http.post(`${project}/schema-templates`, { name: "suite", version: 1, collections: large }, { token }), 200, "publish 100 collections");
    expectJson(await first.http.send("PUT", `${project}/tenancy`, { token, json: { personalDatabases: false, types: [{ key: "organization", label: "Organization", databases: [{ name: "main", template: "suite", version: 1 }] }] } }), 200, "tenancy");
    await largeTenant("made_by_new", first);
    await largeTenant("made_by_live", second);
  });

  await step("this build on both nodes keeps everything", async () => {
    await replace(second, current, "full");
    await overruledDelete(second, first);
    await settled("full, after a delete was overruled");
    await largeSettled("full");
  });

  await step("a node rolled back to the live server reads what this build wrote and works beside it", async () => {
    await replace(first, previous, "back");
    await renamesProject("back");
    await largeSettled("back");
    await largeTenant("made_after_back", first);
  });

  await step("rolled back completely and upgraded again, nothing is lost", async () => {
    await replace(second, previous, "live-again");
    await Promise.all(sites.map((site) => boot(site, current)));
    await settled("forward, after the restart");
    await exchange("forward");
    await largeSettled("forward");
  });
}
