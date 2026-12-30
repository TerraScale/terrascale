import fs from "node:fs";
import { arr, equal, obj, ok, str } from "../assert.ts";
import type { Context } from "../context.ts";
import { expectJson, type HttpClient, type HttpResponse } from "../http.ts";
import type { Step } from "../runner.ts";
import { startLimitMs } from "../server.ts";
import { startStrongCluster, waitFor } from "../strong-cluster.ts";

const base = "/databases/shop";
const acrossMs = 90;
const code = (res: HttpResponse): string => String((res.body as { code?: string } | undefined)?.code ?? "");

export async function regionalConsistencyPhase(_ctx: Context, step: Step): Promise<void> {
  const cluster = await startStrongCluster(["gru", "gru", "sjc", "sjc"], (from, to) => (from === to ? 0 : acrossMs));
  const { nodes, clients, tenant } = cluster;
  const token = tenant.key;
  const gru = [clients[0]!, clients[1]!];
  const sjc = [clients[2]!, clients[3]!];
  const send = (client: HttpClient, method: string, path: string, json?: unknown, headers?: Record<string, string>): Promise<HttpResponse> =>
    client.send(method, `${base}${path}`, { token, ...(json === undefined ? {} : { json }), ...(headers === undefined ? {} : { headers }), timeoutMs: 20_000 });
  const settle = (label: string, client: HttpClient, method: string, path: string, json?: unknown): Promise<HttpResponse> => waitFor(label, 40_000, async () => {
    const res = await send(client, method, path, json);
    if (res.status >= 300) throw new Error(`${res.status} ${res.text}`);
    return res;
  });
  const winnerOf = (res: HttpResponse): unknown => obj(obj(res.body, "document")["data"], "data")["winner"];
  const everywhere = (label: string, id: string, accept: (values: readonly unknown[]) => boolean): Promise<readonly unknown[]> => waitFor(label, 20_000, async () => {
    const values = await Promise.all(clients.map(async (c) => winnerOf(expectJson2(await send(c, "GET", `/collections/items/documents/${id}`)))));
    if (!accept(values)) throw new Error(JSON.stringify(values));
    return values;
  });
  const expectJson2 = (res: HttpResponse): HttpResponse => {
    expectJson(res, 200, "read");
    return res;
  };
  const same = (values: readonly unknown[]): boolean => values.every((value) => value === values[0]);
  try {
    await step("regional: every region gets an owner of its own", async () => {
      const created = expectJson(await clients[0]!.post("/databases", { name: "shop", regions: ["gru", "sjc"], consistency: "regional" }, { token }), 201, "create shop");
      equal(created["consistency"], "regional", "the mode is reported");
      await settle("items", gru[0]!, "POST", "/collections", { name: "items", mode: "Schema", fields: [{ name: "winner", type: "Text" }] });
      await settle("slots", gru[0]!, "POST", "/collections", { name: "slots", mode: "Schema", fields: [{ name: "slot", type: "Text", required: true, unique: true }] });
      for (let i = 0; i < 6; i++) await settle(`item-${i}`, gru[0]!, "POST", "/collections/items/documents", { id: `item-${i}`, winner: "none" });
      await everywhere("the documents reach the other region", "item-5", (values) => values.every((value) => value === "none"));
      await settle("first write in sjc", sjc[0]!, "PATCH", "/collections/items/documents/item-5", { winner: "sjc" });
      ok((await cluster.ownerOf("shop", "gru")).startsWith("gru") && (await cluster.ownerOf("shop", "sjc")).startsWith("sjc"), "each region has an owner");
    });

    await step("regional: inside each region one conflicting write wins, at local speed, while the other region writes too", async () => {
      const slowest: number[] = [];
      for (let round = 0; round < 20; round++) {
        await Promise.all([["gru", gru, "item-0"], ["sjc", sjc, "item-1"]].map(async ([region, servers, id]) => {
          const [a, b] = servers as [HttpClient, HttpClient];
          const at = str(obj(expectJson2(await send(a, "GET", `/collections/items/documents/${String(id)}`)).body, "doc")["updatedAt"], "updatedAt");
          const start = performance.now();
          const answers = await Promise.all([a, b, a, b].map((c, i) => send(c, "PATCH", `/collections/items/documents/${String(id)}`, { winner: `${String(region)}-${round}-${i}` }, { "If-Match": `"${at}"` })));
          slowest.push(performance.now() - start);
          equal(answers.map((r) => r.status).sort().join(","), "200,412,412,412", `${String(region)} has one winner`);
          const slots = await Promise.all([a, b].map((c) => send(c, "POST", "/collections/slots/documents", { slot: `${String(region)}-${round}` })));
          equal(slots.map((r) => r.status).sort().join(","), "201,409", `${String(region)} keeps the value unique`);
          const seen = await Promise.all([a, b].map((c) => send(c, "GET", `/collections/items/documents/${String(id)}`)));
          ok(winnerOf(seen[0]!) === winnerOf(seen[1]!) && String(winnerOf(seen[0]!)).startsWith(`${String(region)}-${round}`), "both servers of the region read the winner at once");
        }));
      }
      slowest.sort((x, y) => x - y);
      const median = slowest[Math.floor(slowest.length / 2)]!;
      console.log(`      four conflicting writes answered in ${median.toFixed(1)} ms (median) with ${acrossMs * 2} ms between regions`);
      ok(median < acrossMs, `a regional write waited for the other region: ${median.toFixed(0)} ms`);
    });

    await step("regional: between regions the last write wins and every copy ends the same", async () => {
      let both = 0;
      for (let round = 0; round < 8; round++) {
        const read = await send(gru[0]!, "GET", "/collections/items/documents/item-2");
        const at = str(obj(expectJson2(read).body, "doc")["updatedAt"], "updatedAt");
        await everywhere("the version is on every server", "item-2", (values) => values.every((value) => value === winnerOf(read)));
        const answers = await Promise.all([gru[round % 2]!, sjc[round % 2]!].map((c, i) => send(c, "PATCH", "/collections/items/documents/item-2", { winner: `x-${round}-${i}` }, { "If-Match": `"${at}"` })));
        if (answers.every((r) => r.status === 200)) both++;
        await everywhere("the copies agree", "item-2", (values) => same(values) && String(values[0]).startsWith(`x-${round}-`));
      }
      ok(both > 0, "two regions can both accept a write to the same version");
    });

    await step("regional: a tenant database gets the mode, its schema template and every guarantee, next to normal databases of the same project", async () => {
      const call = (client: HttpClient, method: string, path: string, json?: unknown): Promise<HttpResponse> => client.send(method, path, { token, ...(json === undefined ? {} : { json }), timeoutMs: 20_000 });
      const eventually = (label: string, client: HttpClient, method: string, path: string, json?: unknown): Promise<Record<string, unknown>> => waitFor(label, 40_000, async () => {
        const res = await call(client, method, path, json);
        if (res.status >= 300) throw new Error(`${res.status} ${res.text}`);
        return obj(res.body, label);
      });
      const amounts = { name: "stock", mode: "Schema", fields: [{ name: "place", type: "Text", required: true }, { name: "amount", type: "Whole", required: true }] };
      const receipts = { name: "receipts", mode: "Schema", fields: [{ name: "number", type: "Whole", required: true, unique: true }] };
      await eventually("template 1", gru[0]!, "POST", "/schema-templates", { name: "books", version: 1, collections: [amounts] });
      await eventually("template 2", gru[0]!, "POST", "/schema-templates", { name: "books", version: 2, collections: [amounts, receipts] });
      const spec = { name: "main", template: "books", version: 1, regions: ["gru", "sjc"], consistency: "regional" };
      equal((await call(gru[0]!, "PUT", `/projects/${tenant.projectId}/tenancy`, { personalDatabases: false, types: [{ key: "company", label: "Company", databases: [{ ...spec, consistency: "strong" }] }] })).status, 400, "a tenant database cannot be strong everywhere");
      const types = await eventually("tenancy", sjc[1]!, "PUT", `/projects/${tenant.projectId}/tenancy`, { personalDatabases: false, types: [{ key: "company", label: "Company", databases: [spec] }] });
      equal(obj(arr(obj(arr(types["types"], "types")[0], "type")["databases"], "databases")[0], "spec")["consistency"], "regional", "the type keeps the mode");
      const company = str((await eventually("tenant", sjc[0]!, "POST", `/projects/${tenant.projectId}/tenants`, { type: "company", externalId: "c1", displayName: "C1" }))["id"], "tenant id");
      const main = await eventually("the database of the type", gru[1]!, "POST", `/projects/${tenant.projectId}/tenants/${company}/databases`, spec);
      equal(main["consistency"], "regional", "the type's database has the mode");
      equal((await call(gru[0]!, "POST", `/projects/${tenant.projectId}/tenants/${company}/databases`, { ...spec, consistency: "eventual" })).status, 409, "asking for a tenant database again does not change its mode");
      equal((await eventually("a default database", gru[0]!, "POST", `/projects/${tenant.projectId}/tenants/${company}/databases`, { name: "notes", regions: ["gru"] }))["consistency"], "eventual", "the default stays");
      equal((await eventually("a normal database", gru[1]!, "POST", "/databases", { name: "catalog", regions: ["gru"], consistency: "regional" }))["consistency"], "regional", "a normal database of a project with tenants");

      const db = `/databases/${str(main["name"], "name")}`;
      for (const c of clients) equal((await eventually("the mode is readable", c, "GET", db))["consistency"], "regional", "the mode on every server");
      await eventually("the first write applies the template", sjc[1]!, "PUT", `${db}/collections/stock/documents/first`, { place: "a", amount: 1 });
      for (const [i, client] of clients.entries()) await eventually(`the schema is on server ${i}`, client, "PUT", `${db}/collections/stock/documents/from-${i}`, { place: i % 2 === 0 ? "a" : "b", amount: 10 });
      const version = async (id: string): Promise<string> => str((await eventually(id, gru[0]!, "GET", `${db}/collections/stock/documents/${id}`))["updatedAt"], "updatedAt");
      for (let round = 0; round < 10; round++) {
        const at = await version("first");
        const answers = await Promise.all([0, 1, 0, 1].map((c, i) => call(gru[c]!, "POST", `${db}/transactions`, { operations: [
          { op: "Update", collection: "stock", id: "first", data: { amount: round * 10 + i }, ifUpdatedAt: at }, { op: "Create", collection: "stock", id: `sale-${round}-${i}`, data: { place: "sold", amount: 1 } },
        ] })));
        equal(answers.map((r) => r.status).sort().join(","), "200,412,412,412", "one transaction wins");
      }
      const seen = await version("first");
      const check = { op: "Check", collection: "stock", id: "first", ifUpdatedAt: seen };
      expectJson(await call(gru[1]!, "POST", `${db}/transactions`, { operations: [check, { op: "Create", collection: "stock", id: "checked", data: { place: "c", amount: 5 } }] }), 200, "a check that holds");
      equal(await version("first"), seen, "a check leaves updatedAt alone");
      await eventually("a change", gru[0]!, "PATCH", `${db}/collections/stock/documents/first`, { amount: 7 });
      equal((await call(gru[1]!, "POST", `${db}/transactions`, { operations: [check, { op: "Create", collection: "stock", id: "unchecked", data: { place: "c", amount: 5 } }] })).status, 412, "a check of an old version refuses the transaction");
      for (const client of gru) {
        const groups = arr(expectJson(await call(client, "POST", `${db}/collections/stock/aggregate`, { groupBy: ["place"], metrics: [{ as: "n", function: "Count" }] }), 200, "groups")["rows"], "rows").map((group) => JSON.stringify(group));
        ok(groups.some((group) => group.includes("sold") && group.includes("10")), `ten sales are counted at once: ${groups.join(" ")}`);
      }
      await eventually("a message with a document", gru[1]!, "POST", `${db}/transactions`, { operations: [{ op: "Create", collection: "stock", id: "queued", data: { place: "q", amount: 1 } }, { op: "Enqueue", collection: "jobs", data: { body: { n: 1 } } }] });
      const received = await waitFor("the message", 15_000, async () => {
        const list = arr(expectJson(await call(gru[0]!, "POST", `${db}/queues/jobs/receive`, { limit: 5, visibilitySeconds: 60 }), 200, "receive")["messages"], "messages");
        if (list.length === 0) throw new Error("none yet");
        return list.map((message) => obj(message, "message"));
      });
      equal(received.length, 1, "one message");
      await eventually("acknowledge inside a transaction", gru[1]!, "POST", `${db}/transactions`, { operations: [{ op: "Ack", collection: "jobs", id: received[0]!["id"], data: { lease: received[0]!["lease"] } }] });

      for (const client of [sjc[0]!, gru[0]!, gru[1]!]) {
        const rolled = await waitFor("rollout of version 2", 30_000, async () => {
          const item = obj(arr(expectJson(await call(client, "POST", "/schema-rollouts", { template: "books", version: 2, databases: [main["name"]], preview: false }), 200, "rollout")["items"], "items")[0], "item");
          if (!["applied", "current"].includes(String(item["state"]))) throw new Error(JSON.stringify(item));
          return item;
        });
        ok(rolled["error"] === undefined || rolled["error"] === null, "the rollout has no error");
      }
      for (const client of clients) await waitFor("the new collection is on every server", 20_000, async () => { if ((await call(client, "GET", `${db}/collections/receipts`)).status !== 200) throw new Error("not yet"); });
      const numbers = await Promise.all([0, 1, 0, 1].map((c) => call(gru[c]!, "POST", `${db}/collections/receipts/documents`, { number: 1 })));
      equal(numbers.map((r) => r.status).sort().join(","), "201,409,409,409", "a unique number is given once");
    });

    await step("regional: queue messages have one home region, also inside transactions", async () => {
      const away = await send(sjc[0]!, "POST", "/transactions", { operations: [
        { op: "Create", collection: "items", id: "with-message", data: { winner: "sjc" } }, { op: "Enqueue", collection: "mail", data: { body: { n: 0 } } },
      ] });
      equal(away.status, 409, "a transaction with a message is refused away from home");
      equal(code(away), "enqueue_in_home_region", "refusal code");
      equal((await send(sjc[0]!, "GET", "/collections/items/documents/with-message")).status, 404, "nothing of it was saved");
      equal(code(await send(sjc[0]!, "POST", "/transactions", { operations: [{ op: "Ack", collection: "mail", id: "any", data: { lease: "any" } }] })), "enqueue_in_home_region", "an acknowledgement is refused away from home too");
      await settle("transaction at home", gru[1]!, "POST", "/transactions", { operations: [
        { op: "Create", collection: "items", id: "with-message", data: { winner: "gru" } }, { op: "Enqueue", collection: "mail", data: { body: { n: 1 } } },
      ] });
      await settle("send from sjc", sjc[1]!, "POST", "/queues/mail/send", { body: { n: 2 } });
      const got = new Set<unknown>();
      await waitFor("both messages arrive once", 15_000, async () => {
        for (const c of [sjc[0]!, gru[0]!]) {
          for (const message of arr(expectJson(await send(c, "POST", "/queues/mail/receive", { limit: 10, visibilitySeconds: 120 }), 200, "receive")["messages"], "messages")) {
            const n = obj(obj(message, "message")["body"], "body")["n"];
            ok(!got.has(n), `message ${String(n)} was delivered twice`);
            got.add(n);
          }
        }
        if (got.size !== 2) throw new Error(`${got.size}`);
      });
    });

    await step("regional: a region hands over while the other region writes steadily and drops fields that the region still uses", async () => {
      await settle("notes", sjc[0]!, "POST", "/collections", { name: "notes", mode: "Schema", fields: [{ name: "text", type: "Text", required: true }] });
      let done = false;
      let foreign = 0;
      const steady = [0, 1, 2, 3].map(async (w) => {
        for (let i = 0; !done; i++) if ((await send(gru[w % 2]!, "PATCH", `/collections/items/documents/item-${w % 2 === 0 ? 0 : 4}`, { winner: `steady-${w}-${i}` })).status === 200) foreign++;
      });
      const kept: string[] = [];
      const answers = new Map<string, number>();
      let sent = 0;
      let slowest = 0;
      for (let round = 0; round < 6; round++) {
        const extra = `extra_${round}`;
        await settle(`add ${extra}`, sjc[1]!, "POST", "/collections/notes/fields", { field: { name: extra, type: "Text" } });
        await settle(`${extra} is known in sjc`, sjc[0]!, "POST", "/collections/notes/documents", { text: "ready", [extra]: "x" });
        let stop = false;
        const writers = [0, 1, 2].map(async (w) => {
          for (let i = 0; !stop; i++) {
            const id = `n-${round}-${w}-${i}`;
            sent++;
            const res = await send(sjc[w % 2]!, "POST", "/collections/notes/documents", { id, text: id, [extra]: "x" }).catch(() => undefined);
            const answer = res === undefined ? "lost" : res.status === 201 ? "201" : `${res.status} ${code(res)}`;
            answers.set(answer, (answers.get(answer) ?? 0) + 1);
            if (res?.status === 201) kept.push(id);
          }
        });
        const dropped = settle(`drop ${extra}`, gru[0]!, "DELETE", `/collections/notes/fields/${extra}`)
          .then(() => (round % 3 === 0 ? undefined : settle(`add ${extra} again`, gru[1]!, "POST", "/collections/notes/fields", { field: { name: extra, ...(round % 3 === 1 ? { type: "Whole" } : { type: "Ref", refCollection: "items" }) } })));
        const target = (await cluster.ownerOf("shop", "sjc")) === "sjc-1" ? "sjc-2" : "sjc-1";
        const start = performance.now();
        await cluster.move("shop", target);
        await settle("sjc confirms a write after the handover", sjc[round % 2]!, "PATCH", "/collections/items/documents/item-1", { winner: `after-${round}` });
        slowest = Math.max(slowest, performance.now() - start);
        await dropped;
        stop = true;
        await Promise.all(writers);
        if (round % 3 !== 0) {
          const value = round % 3 === 1 ? 7 : "item-0";
          await waitFor(`${extra} has its new type in sjc`, 20_000, async () => {
            const fields = arr(obj((await send(sjc[0]!, "GET", "/collections/notes")).body, "notes")["fields"], "fields").map((entry) => obj(entry, "field"));
            const type = fields.find((field) => field["name"] === extra)?.["type"];
            if (type !== (round % 3 === 1 ? "Whole" : "Ref")) throw new Error(`still ${String(type)}`);
          });
          await settle(`${extra} takes its new type in sjc`, sjc[0]!, "PUT", `/collections/notes/documents/new-${round}`, { text: "new", [extra]: value });
          await cluster.move("shop", target === "sjc-1" ? "sjc-2" : "sjc-1");
          await settle("sjc serves after another handover", sjc[1]!, "PATCH", "/collections/items/documents/item-1", { winner: `again-${round}` });
          const stored = obj(obj(expectJson2(await send(sjc[0]!, "GET", `/collections/notes/documents/new-${round}`)).body, "note")["data"], "data");
          equal(stored[extra], value, `the new value of ${extra} survives a handover`);
          await settle(`${extra} reached gru`, gru[0]!, "GET", `/collections/notes/documents/new-${round}`);
          equal(obj(obj((await send(gru[0]!, "GET", `/collections/notes/documents/new-${round}`)).body, "note")["data"], "data")[extra], value, `the new value of ${extra} in gru`);
        }
      }
      done = true;
      await Promise.all(steady);
      ok(kept.length > 0 && foreign > 0, "both regions wrote");
      let calm = 0;
      const calmUntil = performance.now() + 2_000;
      let busy = true;
      const noise = [0, 1].map(async (w) => { for (let i = 0; busy; i++) await send(gru[w]!, "PATCH", `/collections/items/documents/item-${w === 0 ? 0 : 4}`, { winner: `noise-${w}-${i}` }); });
      const refused: string[] = [];
      while (performance.now() < calmUntil) {
        const res = await send(sjc[0]!, "POST", "/collections/notes/documents", { text: "calm" });
        if (res.status === 201) calm++;
        else refused.push(`${res.status} ${code(res)}`);
      }
      busy = false;
      await Promise.all(noise);
      console.log(`      answers during handovers ${JSON.stringify([...answers])}; with steady writes elsewhere and no handover ${calm} confirmed, ${refused.length} refused ${[...new Set(refused)].join(",")}`);
      ok(refused.length <= calm / 20, "steady writes in another region must not make this region refuse writes");
      for (const id of kept) equal(str(obj(obj(expectJson2(await send(sjc[0]!, "GET", `/collections/notes/documents/${id}`)).body, "note")["data"], "data")["text"], "text"), id, `confirmed ${id}`);
      console.log(`      6 handovers: ${kept.length} of ${sent} writes confirmed in sjc and all kept, ${foreign} writes in gru meanwhile, slowest handover ${slowest.toFixed(0)} ms`);
    });

    await step("regional: a region's confirmed writes survive an owner that is killed and loses its disk, and the other region goes on", async () => {
      const victim = nodes.findIndex((n) => n.spec.name === "sjc-1");
      if (await cluster.ownerOf("shop", "sjc") !== "sjc-1") equal(await cluster.move("shop", "sjc-1"), 200, "move the sjc owner");
      await settle("ready", sjc[1]!, "PATCH", "/collections/items/documents/item-3", { winner: "ready" });
      const confirmed: string[] = [];
      let killed = false;
      const writer = (async () => {
        for (let i = 0; !killed; i++) {
          const res = await send(sjc[1]!, "POST", "/collections/slots/documents", { id: `kept-${i}`, slot: `kept-${i}` }).catch(() => undefined);
          if (res?.status === 201) confirmed.push(`kept-${i}`);
        }
      })();
      await waitFor("confirmed writes before the kill", 20_000, async () => { if (confirmed.length < 10) throw new Error(String(confirmed.length)); });
      await nodes[victim]!.kill();
      const killedAt = Date.now();
      killed = true;
      await writer;
      fs.rmSync(nodes[victim]!.spec.dataDir, { recursive: true, force: true });
      fs.mkdirSync(nodes[victim]!.spec.dataDir, { recursive: true });
      equal((await send(gru[0]!, "PATCH", "/collections/items/documents/item-4", { winner: "meanwhile" })).status, 200, "gru keeps writing");
      await waitFor("sjc reads again", 30_000, async () => {
        const res = await send(sjc[1]!, "GET", `/collections/slots/documents/${confirmed.at(-1)!}`);
        if (res.status !== 200) throw new Error(`${res.status} ${res.text}`);
      });
      console.log(`      sjc reads again ${Date.now() - killedAt} ms after its owner was lost, with ${confirmed.length} confirmed writes`);
      for (const id of confirmed) equal((await send(sjc[1]!, "GET", `/collections/slots/documents/${id}`)).status, 200, `confirmed ${id} is still there`);
      for (let i = 0; i < 10; i++) await settle("one server left in the region confirms writes", sjc[1]!, "PUT", `/collections/slots/documents/alone-${i}`, { slot: `alone-${i}` });
      nodes[victim]!.start();
      await nodes[victim]!.waitReady(startLimitMs);
      await settle("sjc writes again", sjc[0]!, "PATCH", "/collections/items/documents/item-3", { winner: "back" });
      await everywhere("both regions agree at the end", "item-3", (values) => values.every((value) => value === "back"));
      equal(await cluster.move("shop", "sjc-1"), 200, "the returned server takes over");
      for (let i = 0; i < 10; i++) equal((await send(sjc[0]!, "GET", `/collections/slots/documents/alone-${i}`)).status, 200, `alone-${i} on the returned server`);
      for (const id of confirmed.slice(-5)) await settle(`gru has ${id}`, gru[1]!, "GET", `/collections/slots/documents/${id}`);
    });
  } catch (error) {
    if (process.env["TS_STRONG_LOGS"] !== undefined) fs.writeFileSync(process.env["TS_STRONG_LOGS"], nodes.map((n) => n.logs.dump()).join("\n"));
    throw error;
  } finally {
    await cluster.stop();
  }
}
