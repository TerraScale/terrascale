import fs from "node:fs";
import { arr, equal, field, ok, str } from "../assert.ts";
import { CdnStandIn } from "../cdn-stand-in.ts";
import type { Context } from "../context.ts";
import { expectJson, expectStatus } from "../http.ts";
import { resolvePreviousServerBinary } from "../previous-server.ts";
import { PurgeCluster } from "../purge-cluster.ts";
import type { Step } from "../runner.ts";
import { resolveServerBinary } from "../server.ts";

const names = ["gru-1", "gru-2", "fra-1"] as const;
const betweenRegionsMs = 125;
const [writer, reader, behind] = names;

const delay = (ms: number): Promise<void> => new Promise((resolve) => setTimeout(resolve, ms));

export async function cachePurgesPhase(ctx: Context, runStep: Step): Promise<void> {
  await Promise.all([purgesAcrossServers(ctx, runStep), handoutsAcrossRestarts(runStep)]);
}

async function handoutsAcrossRestarts(step: Step): Promise<void> {
  const previous = resolvePreviousServerBinary();
  const current = resolveServerBinary();
  const forgottenAfterMs = 61_000;
  const cluster = await PurgeCluster.start(["gru-1", "fra-1"], () => current, () => 0, { fresh: 1, stale: 0 });
  const [author, restarted] = ["gru-1", "fra-1"];
  const purgesAfterWrite = async (id: string): Promise<number> => {
    cluster.cdn.purges.length = 0;
    const n = await cluster.write(author, "kept", id);
    await cluster.settled("kept", [id], n);
    await delay(700);
    return cluster.cdn.purges.filter((purge) => purge.node === restarted && purge.tags.some((tag) => tag.endsWith(`:${id}`))).length;
  };
  try {
    await cluster.create("kept", ["unread", "read", "crash", "older"]);
    await delay(forgottenAfterMs + 1_000);

    await step("a server that restarts normally purges what it handed out before, and nothing else", async () => {
      ok(await purgesAfterWrite("unread") === 0, "an answer that was never handed out needs no purge");
      await cluster.read("near", restarted, "kept", "read");
      await cluster.node(restarted).stop();
      await cluster.boot(restarted, current);
      ok(await purgesAfterWrite("unread") === 0, "the restart makes no purge for an answer that was never handed out");
      ok(await purgesAfterWrite("read") > 0, "an answer handed out before the restart is purged after it");
    });

    await step("answers of tenant databases are never cached, and their writes clear nothing", async () => {
      const [http, tk, project] = [cluster.http(author), { token: cluster.token }, `/projects/${cluster.projectId}`];
      expectStatus(await http.post(`${project}/schema-templates`, { name: "own", version: 1, collections: [{ name: "notes", mode: "Schemaless", fields: [] }] }, tk), 200, "template");
      const types = [{ key: "org", label: "Organization", databases: [{ name: "own", template: "own", version: 1 }] }];
      expectStatus(await http.send("PUT", `${project}/tenancy`, { ...tk, json: { personalDatabases: false, types } }), 200, "tenancy");
      const tenant = str(expectJson(await http.post(`${project}/tenants`, { type: "org", externalId: "one", displayName: "One" }, tk), 200, "tenant")["id"], "tenant id");
      const listed = expectJson(await http.get(`${project}/database-directory?tenantId=${tenant}`, tk), 200, "directory");
      const own = str(field(arr(listed["items"], "databases")[0], "database.name", "directory"), "tenant database");
      expectStatus(await http.post(`${project}/databases/${own}/collections/notes/documents`, { id: "a", n: 0 }, tk), 201, "tenant document");
      const plain = cluster.documentPath("kept", "older");
      const cached = await fetch(`${cluster.node(author).url}${plain}`, { headers: CdnStandIn.signed(cluster.projectId, plain) });
      ok(cached.headers.has("cache-tag") && cached.headers.has("cloudflare-cdn-cache-control"), "an answer of a normal database may be cached");
      for (const route of [`${project}/databases/${own}/collections/notes/documents/a`, `${project}/databases/${own}/collections/notes/documents`]) {
        for (const headers of [CdnStandIn.signed(cluster.projectId, route), { authorization: `Bearer ${cluster.token}` }]) {
          const answer = await fetch(`${cluster.node(author).url}${route}`, { headers });
          ok(!answer.headers.has("cache-tag") && !answer.headers.has("cloudflare-cdn-cache-control") && answer.headers.get("cache-control")?.includes("no-store"), `${route} is not cached: ${answer.status} ${answer.headers.get("cache-control")}`);
        }
      }
      await delay(3_500);
      cluster.cdn.purges.length = 0;
      for (let n = 1; n <= 3; n += 1) {
        expectStatus(await http.send("PATCH", `${project}/databases/${own}/collections/notes/documents/a`, { ...tk, json: { n } }), 200, "tenant write");
      }
      await delay(2_000);
      equal(cluster.cdn.purges.flatMap((purge) => purge.tags), [], "tags cleared for a tenant database");
    });

    await step("every server clears for a deleted database, also when it handed out nothing of it", async () => {
      const [http, tk, databases] = [cluster.http(author), { token: cluster.token }, `/projects/${cluster.projectId}/databases`];
      const clearedBy = async (name: string, read: boolean): Promise<string[]> => {
        expectStatus(await http.post(databases, { name, regions: ["gru", "fra"] }, tk), 201, `database ${name}`);
        expectStatus(await http.post(`${databases}/${name}/collections`, { name: "c", mode: "Schemaless" }, tk), 201, "collection");
        expectStatus(await http.post(`${databases}/${name}/collections/c/documents`, { id: "a", n: 1 }, tk), 201, "document");
        const route = `${databases}/${name}/collections/c/documents/a`;
        const deadline = Date.now() + 10_000;
        while ((await cluster.http(restarted).get(route, tk)).status !== 200) {
          ok(Date.now() < deadline, `${restarted} has ${name}`);
          await delay(50);
        }
        if (read) await cluster.cdn.read("near", cluster.node(restarted).url, cluster.projectId, route);
        await delay(3_500);
        cluster.cdn.purges.length = 0;
        expectStatus(await http.delete(`${databases}/${name}`, tk), 200, `delete ${name}`);
        const files = (): boolean => fs.readdirSync(cluster.node(restarted).spec.dataDir, { recursive: true, encoding: "utf8" }).some((file) => file.includes(`_${name}.`));
        while (files()) {
          ok(Date.now() < deadline + 30_000, `${restarted} removes ${name}`);
          await delay(100);
        }
        await delay(2_500);
        return [...new Set(cluster.cdn.purges.filter((purge) => purge.tags.some((tag) => tag.endsWith(`:${name}`))).map((purge) => purge.node))].sort();
      };
      equal(await clearedBy("unseen", false), [restarted, author].sort(), "servers that clear for a database nobody read through the cache");
      equal(await clearedBy("seen", true), [restarted, author].sort(), "servers that clear for a database one of them handed out");
    });

    if (previous !== undefined) {
      await step("a server that ran another version in between purges what that version handed out", async () => {
        await cluster.node(restarted).stop();
        await cluster.boot(restarted, previous);
        await cluster.read("near", restarted, "kept", "older");
        await cluster.node(restarted).stop();
        await cluster.boot(restarted, current);
        ok(await purgesAfterWrite("older") > 0, "an answer that the other version handed out is purged");
      });
    }

    await step("a server that was killed purges for every write after its start", async () => {
      await cluster.node(restarted).kill();
      await cluster.boot(restarted, current);
      ok(await purgesAfterWrite("crash") > 0, "nothing is known after a kill, so everything is purged");
    });
  } finally {
    await cluster.close();
  }
}

async function purgesAcrossServers(_ctx: Context, runStep: Step): Promise<void> {
  const startedAt = Date.now();
  const previous = resolvePreviousServerBinary();
  const current = resolveServerBinary();
  const cluster = await PurgeCluster.start(names, () => current, (from, to) => (from.slice(0, 3) === to.slice(0, 3) ? 0 : betweenRegionsMs));
  const step: Step = (name, body) => runStep(name, async () => {
    cluster.cdn.refuse(() => false);
    cluster.cdn.storingMs = 0;
    cluster.cdn.clear();
    cluster.forgetReads();
    try {
      await body();
    } catch (error) {
      console.log(cluster.logs());
      throw error;
    }
  });
  const readEverywhere = async (collection: string, id: string): Promise<number[]> =>
    Promise.all(names.map((name) => cluster.read(`near ${name}`, name, collection, id)));
  const newEverywhere = async (collection: string, id: string, n: number, withinMs: number, situation: string): Promise<void> => {
    const deadline = Date.now() + withinMs;
    let seen = await readEverywhere(collection, id);
    while (seen.some((value) => value < n)) {
      ok(Date.now() < deadline, `${situation}: ${withinMs}ms after the write the cache answers ${JSON.stringify(seen)}, not ${n}`);
      await delay(25);
      seen = await readEverywhere(collection, id);
    }
  };
  const staysNew = async (collection: string, id: string, n: number, situation: string): Promise<void> => {
    const until = Date.now() + 2_500;
    while (Date.now() < until) {
      const seen = await readEverywhere(collection, id);
      ok(seen.every((value) => value >= n), `${situation}: an old answer came back, ${JSON.stringify(seen)} after ${n}`);
      await delay(50);
    }
  };

  try {
    await step("a write is read new at every location", async () => {
      await cluster.create("single", ["a"]);
      await readEverywhere("single", "a");
      const n = await cluster.write(writer, "single", "a");
      await newEverywhere("single", "a", n, 1_500, "a single write");
      await staysNew("single", "a", n, "a single write");
    });

    await step("the first write is cleared at once, then a server sends one request a second, and a page is new within about a second", async () => {
      await cluster.create("paced", ["a"]);
      await delay(1_000);
      await readEverywhere("paced", "a");
      await delay(3_500);
      cluster.cdn.purges.length = 0;
      const first = await cluster.write(writer, "paced", "a");
      const wroteAt = Date.now();
      await newEverywhere("paced", "a", first, 1_500, "the first write after a pause");
      await delay(2_500);
      const cleared = cluster.cdn.purges.find((purge) => purge.node === writer);
      ok(cleared !== undefined && cleared.at - wroteAt < 700, `the first request came ${cleared === undefined ? "never" : `${cleared.at - wroteAt}ms after the write`}`);
      cluster.cdn.purges.length = 0;
      const seconds = 4;
      let last = 0;
      for (const until = Date.now() + seconds * 1_000; Date.now() < until;) {
        last = await cluster.write(writer, "paced", "a");
        await delay(50);
      }
      for (const name of names) {
        const requests = cluster.cdn.purges.filter((purge) => purge.node === name).length;
        ok(requests >= 2 && requests <= seconds + 1, `${name} sent ${requests} requests in ${seconds} seconds of writes`);
      }
      await cluster.settled("paced", ["a"], last);
      await newEverywhere("paced", "a", last, 1_700, "the last write of a burst");
      await staysNew("paced", "a", last, "the last write of a burst");
    });

    await step("everything that waited for a refusal goes out in one request, each tag once", async () => {
      const collections = Array.from({ length: 12 }, (_, i) => `many${i}`);
      const ids = ["a", "b", "c"];
      for (const collection of collections) {
        await cluster.create(collection, ids);
      }
      await delay(1_500);
      cluster.cdn.purges.length = 0;
      cluster.cdn.refuse(() => true);
      for (const collection of collections) {
        await Promise.all(ids.map((id) => cluster.write(writer, collection, id)));
      }
      await delay(1_000);
      cluster.cdn.refuse(() => false);
      const deadline = Date.now() + 6_000;
      const taken = () => cluster.cdn.purges.filter((purge) => purge.node === writer && purge.status === 200);
      const wanted = collections.length * (ids.length + 1);
      while (new Set(taken().flatMap((purge) => purge.tags)).size < wanted) {
        ok(Date.now() < deadline, `the writer purged ${new Set(taken().flatMap((purge) => purge.tags)).size} of ${wanted} tags in time`);
        await delay(25);
      }
      const tags = taken().flatMap((purge) => purge.tags);
      ok(taken().length === 1 && tags.length === wanted, `${wanted} waiting tags went out as ${tags.length} tags in ${taken().length} requests`);
    });

    await step("a burst on every server leaves no old answer", async () => {
      await cluster.create("burst", ["a", "b"]);
      await readEverywhere("burst", "a");
      cluster.cdn.purges.length = 0;
      let last = 0;
      for (let i = 0; i < 30; i += 1) {
        last = await cluster.write(names[i % names.length] ?? writer, "burst", "a");
        void readEverywhere("burst", "a").catch(() => undefined);
        await delay(40);
      }
      await cluster.settled("burst", ["a"], last);
      await newEverywhere("burst", "a", last, 2_500, "a burst");
      await staysNew("burst", "a", last, "a burst");
    });

    await step("a server that is behind puts an old answer back only until it has caught up", async () => {
      await cluster.create("late", ["a"]);
      await readEverywhere("late", "a");
      cluster.connect(behind, false);
      const n = await cluster.write(writer, "late", "a");
      await delay(1_500);
      await cluster.read("near fra-1", behind, "late", "a");
      cluster.connect(behind, true);
      await cluster.settled("late", ["a"], n);
      await newEverywhere("late", "a", n, 1_500, "after the server caught up");
      await staysNew("late", "a", n, "after the server caught up");
    });

    await step("an old answer that reaches the cache after the purge is purged a second time", async () => {
      const ids = ["a", "b"];
      await cluster.create("transit", ids);
      await delay(2_500);
      for (const [id, server] of [["a", writer], ["b", behind]] as const) {
        cluster.cdn.storingMs = 1_200;
        const stored = cluster.read(`near ${server}`, server, "transit", id);
        await delay(300);
        cluster.cdn.storingMs = 0;
        const n = await cluster.write(writer, "transit", id);
        await stored;
        await newEverywhere("transit", id, n, 3_500, `an answer of ${server} was on its way`);
        await staysNew("transit", id, n, `an answer of ${server} was on its way`);
      }
    });

    await step("a server that stops in the pause after a refusal purges before it ends", async () => {
      await cluster.create("stops", ["a"]);
      await cluster.read(`near ${writer}`, writer, "stops", "a");
      cluster.cdn.refuse(() => true);
      const n = await cluster.write(writer, "stops", "a");
      await delay(600);
      cluster.cdn.refuse(() => false);
      await cluster.node(writer).stop();
      ok(await cluster.read(`near ${writer}`, reader, "stops", "a") >= n, "the cache is new after the stop");
      await cluster.boot(writer, current);
    });

    await step("refused purges are repeated until they are taken", async () => {
      await cluster.create("refused", ["a"]);
      await readEverywhere("refused", "a");
      cluster.cdn.refuse(() => true);
      const n = await cluster.write(writer, "refused", "a");
      await delay(3_000);
      cluster.cdn.refuse(() => false);
      await newEverywhere("refused", "a", n, 4_500, "after the refusals ended");
      await staysNew("refused", "a", n, "after the refusals ended");
    });

    await step("refusals are told in one line a minute, with how many tags wait and for how long", async () => {
      const deadline = Date.now() + 70_000;
      const lines = (): string[] => cluster.node(reader).logs.dump().split("\n").filter((line) => line.includes("Cloudflare refused") || line.includes("returned HTTP 429"));
      cluster.cdn.refuse(() => true);
      await cluster.write(writer, "refused", "a");
      await delay(6_000);
      cluster.cdn.refuse(() => false);
      while (lines().length === 0) {
        ok(Date.now() < deadline, `${reader} tells about the refusals`);
        await delay(250);
      }
      const told = lines();
      ok(told.length <= Math.ceil((Date.now() - startedAt) / 60_000) + 1, `${told.length} lines in ${Math.round((Date.now() - startedAt) / 1_000)} seconds`);
      ok(told.every((line) => /refused \d+ cache purge request.*\d+ tag\(s\) wait, the oldest for \d+ s/.test(line)), `a line tells what waits: ${told[0]}`);
    });

    await step("the other servers purge for one that is refused alone, dies or restarts while its purge waits", async () => {
      await cluster.create("dies", ["a", "b", "c"]);
      await Promise.all(["a", "b", "c"].map((id) => readEverywhere("dies", id)));
      cluster.cdn.refuse((name) => name === writer);
      const alone = await cluster.write(writer, "dies", "a");
      await newEverywhere("dies", "a", alone, 2_500, "while only the writer is refused");
      for (const [id, end] of [["b", "kill"], ["c", "stop"]] as const) {
        cluster.cdn.refuse((name) => name === writer);
        const last = await cluster.write(writer, "dies", id);
        await cluster.settled("dies", [id], last);
        await cluster.node(writer)[end]();
        const deadline = Date.now() + 2_500;
        for (const name of [reader, behind]) {
          while (await cluster.read(`near ${name}`, name, "dies", id) < last) {
            ok(Date.now() < deadline, `${name} still reads an old answer after the writer ended (${end})`);
            await delay(25);
          }
        }
        await cluster.boot(writer, current);
        cluster.cdn.refuse(() => false);
        await staysNew("dies", id, last, `after the writer came back (${end})`);
      }
    });

    await step("the other servers clear a deleted database when the only one that handed it out is refused and dies", async () => {
      const [http, tk, databases] = [cluster.http(writer), { token: cluster.token }, `/projects/${cluster.projectId}/databases`];
      expectStatus(await http.post(databases, { name: "gone" }, tk), 201, "database gone");
      expectStatus(await http.post(`${databases}/gone/collections`, { name: "c", mode: "Schemaless" }, tk), 201, "collection");
      expectStatus(await http.post(`${databases}/gone/collections/c/documents`, { id: "a", n: 1 }, tk), 201, "document");
      await delay(3_500);
      await cluster.cdn.read(`near ${writer}`, cluster.node(writer).url, cluster.projectId, `${databases}/gone/collections/c/documents/a`);
      cluster.cdn.refuse((name) => name === writer);
      cluster.cdn.purges.length = 0;
      expectStatus(await http.delete(`${databases}/gone`, tk), 200, "delete gone");
      await delay(500);
      await cluster.node(writer).kill();
      const deadline = Date.now() + 5_000;
      while (!cluster.cdn.purges.some((purge) => purge.node !== writer && purge.status === 200 && purge.tags.some((tag) => tag.endsWith(":gone")))) {
        ok(Date.now() < deadline, "another server clears the pages of the deleted database");
        await delay(50);
      }
      cluster.cdn.refuse(() => false);
      await cluster.boot(writer, current);
    });

    if (previous === undefined) {
      console.log("  skipped: TS_PREVIOUS_SERVER_BIN does not name the live server");
      return;
    }

    await step("a write on the live server leaves no old answer that a server of this build handed out", async () => {
      await cluster.node(behind).stop();
      await cluster.boot(behind, previous);
      await cluster.create("mixed", ["a", "b"]);
      for (const [from, late, id] of [[behind, reader, "a"], [behind, writer, "b"]] as const) {
        cluster.connect(late, false);
        const n = await cluster.write(from, "mixed", id);
        await delay(1_500);
        await cluster.read(`near ${late}`, late, "mixed", id);
        cluster.connect(late, true);
        await cluster.settled("mixed", [id], n);
        await newEverywhere("mixed", id, n, 1_500, `${from} wrote while ${late} was behind`);
        await staysNew("mixed", id, n, `${from} wrote while ${late} was behind`);
      }
    });
  } finally {
    await cluster.close();
  }
}
