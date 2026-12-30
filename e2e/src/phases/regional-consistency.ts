import fs from "node:fs";
import { arr, equal, obj, ok, str } from "../assert.ts";
import type { Context } from "../context.ts";
import { expectJson, type HttpClient, type HttpResponse } from "../http.ts";
import type { Step } from "../runner.ts";
import { containerAllowlistFile, containerLedgerFile, startLimitMs } from "../server.ts";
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
    await step("regional: a database needs two servers in each of its regions, and every region gets an owner of its own", async () => {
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
      const alone = await send(sjc[1]!, "POST", "/collections/slots/documents", { slot: "alone" });
      equal(code(alone), "strong_owner_unavailable", "one server left in the region cannot confirm a write");
      containerAllowlistFile(nodes[victim]!.spec.dataDir);
      containerLedgerFile(nodes[victim]!.spec.dataDir);
      nodes[victim]!.start();
      await nodes[victim]!.waitReady(startLimitMs);
      await settle("sjc writes again", sjc[0]!, "PATCH", "/collections/items/documents/item-3", { winner: "back" });
      await everywhere("both regions agree at the end", "item-3", (values) => values.every((value) => value === "back"));
      for (const id of confirmed.slice(-5)) await settle(`gru has ${id}`, gru[1]!, "GET", `/collections/slots/documents/${id}`);
    });
  } catch (error) {
    if (process.env["TS_STRONG_LOGS"] !== undefined) fs.writeFileSync(process.env["TS_STRONG_LOGS"], nodes.map((n) => n.logs.dump()).join("\n"));
    throw error;
  } finally {
    await cluster.stop();
  }
}
