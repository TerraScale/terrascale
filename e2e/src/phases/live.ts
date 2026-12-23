import { createClient, parseBookmark, vectorCovers, type LiveQueryHandle, type LiveSession, type SdkResult } from "../../../sdk/ts/dist/index.js";
import { equal, field, ok, type JsonObject } from "../assert.ts";
import type { Context } from "../context.ts";
import { expectJson, expectStatus } from "../http.ts";
import { changedIds, delta, follow, hasOp, Mirror, nextFrame, parseFrame, type WireDelta, type WireFrame } from "../live-wire.ts";
import type { Step } from "../runner.ts";
import { SseStream, type SseEvent } from "../sse.ts";
import { serverFeatures } from "../server.ts";
import { createKey, createTenant, type Tenant } from "../tenant.ts";
import { concurrentReadsStep } from "./concurrent-reads.ts";
import { listenerFaultsStep } from "./listener-faults.ts";
import { relationFiltersStep } from "./relation-filters.ts";

const db = "realtimedb";

const queries = {
  customers: { collection: "customers", total: true },
  orders: { collection: "orders", include: ["customer"], total: true },
} as const;

const delay = (ms: number): Promise<void> => new Promise((resolve) => setTimeout(resolve, ms));

async function until(label: string, probe: () => boolean, timeoutMs = 3_000): Promise<void> {
  const deadline = Date.now() + timeoutMs;
  while (!probe()) {
    ok(Date.now() < deadline, `${label}: not reached within ${timeoutMs}ms`);
    await delay(10);
  }
}

async function within<T>(label: string, promise: Promise<T>, timeoutMs = 3_000): Promise<T> {
  let timer: ReturnType<typeof setTimeout> | undefined;
  const timeout = new Promise<never>((_, reject) => {
    timer = setTimeout(() => reject(new Error(`${label}: not settled within ${timeoutMs}ms`)), timeoutMs);
  });
  try {
    return await Promise.race([promise, timeout]);
  } finally {
    clearTimeout(timer);
  }
}

const rowOf = (handle: LiveQueryHandle, id: string) => handle.get().byId.get(id);

export async function livePhase(ctx: Context, step: Step): Promise<void> {
  const { http } = ctx;
  let tenant: Tenant | undefined;
  let token = "";
  const customers = new Mirror();
  const orders = new Mirror();
  const docs = (collection: string) => `/databases/${db}/collections/${collection}/documents`;
  const patch = async (collection: string, id: string, json: unknown): Promise<void> => {
    expectStatus(await http.send("PATCH", `${docs(collection)}/${id}`, { token, json }), 200, `PATCH ${collection}/${id}`);
  };
  const mirrors = { customers, orders };
  const touches = (d: WireDelta | undefined, id: string): boolean =>
    d !== undefined && (d.rm.includes(id) || d.put.some((row) => row.id === id) || d.chg.some((change) => change.id === id));
  const touching = (id: string) => (f: WireFrame): boolean => touches(f.q["customers"], id) || touches(f.q["orders"], id);

  await step("multiplexed POST /live: lossless null/$unset diffs, include relation, atomic tx frame, FK cascade", async () => {
    tenant = await createTenant(http, "realtime", db);
    token = tenant.key;
    const collections = `/databases/${db}/collections`;
    expectJson(await http.post(collections, { name: "customers", mode: "Schemaless" }, { token }), 201, "POST customers");
    expectJson(await http.post(`${collections}/customers/indexes`, { name: "email_unique", fields: ["email"], unique: true }, { token }), 201, "POST email index");
    expectJson(
      await http.post(collections, {
        name: "orders",
        mode: "Schema",
        fields: [
          { name: "customer_id", type: "Ref", refCollection: "customers", required: true, onDelete: "Cascade" },
          { name: "amount", type: "Whole", required: true },
        ],
      }, { token }),
      201,
      "POST orders",
    );
    expectJson(
      await http.post(`${collections}/customers/bulk/insert`, {
        documents: [
          { id: "c1", email: "ada@example.com", name: "Ada", tier: "gold", note: "vip" },
          { id: "c2", email: "bob@example.com", name: "Bob", tier: "free" },
        ],
      }, { token }),
      201,
      "seed customers",
    );
    expectJson(await http.post(`${collections}/orders/bulk/insert`, { documents: [{ id: "o1", customer_id: "c1", amount: 10 }, { id: "o2", customer_id: "c2", amount: 20 }] }, { token }), 201, "seed orders");
    const stream = await SseStream.open(http.baseUrl, `/databases/${db}/live`, { token, json: { queries } });
    try {
      const first = await follow(stream, "initial frame", mirrors, () => true);
      ok(typeof first.vv[first.n] === "number" && first.e === 0, `initial watermark must carry vv[${first.n}] and e=0`);
      for (const [alias, view] of [["customers", customers], ["orders", orders]] as const) {
        const d = delta(first, alias, "initial");
        ok(d.reset && d.total === 2, `${alias} initial frame must be reset with total 2`);
        equal(view.ids(), alias === "customers" ? ["c1", "c2"] : ["o1", "o2"], `${alias} initial rows`);
      }
      equal(field(delta(first, "orders", "initial").put.find((row) => row.id === "o1")?.data, "customer.email", "o1 include"), "ada@example.com", "o1 included customer");

      await patch("customers", "c1", { tier: null, $unset: ["note"] });
      const lossless = await follow(stream, "null/$unset diff", mirrors, (f) => touches(f.q["customers"], "c1"));
      ok(lossless.s > first.s && (lossless.vv[lossless.n] ?? 0) > (first.vv[first.n] ?? 0), "watermark must advance");
      const c1 = delta(lossless, "customers", "null/$unset").chg.find((change) => change.id === "c1");
      ok(c1 !== undefined && delta(lossless, "customers", "null/$unset").put.length === 0, "c1 must arrive as a field-level chg, not a full row");
      ok(hasOp(c1.ops, ["=", ["data", "tier"], null]), `explicit null must be ["=",["data","tier"],null]: ${JSON.stringify(c1.ops)}`);
      ok(hasOp(c1.ops, ["-", ["data", "note"]]), `$unset must be ["-",["data","note"]]: ${JSON.stringify(c1.ops)}`);

      await patch("customers", "c2", { name: "Bobby" });
      const relation = await follow(stream, "included relation diff", mirrors, (f) => touches(f.q["orders"], "o2"));
      const o2 = delta(relation, "orders", "relation").chg.find((change) => change.id === "o2");
      ok(o2 !== undefined && hasOp(o2.ops, ["=", ["data", "customer", "name"], "Bobby"]), `orders must receive included customer diff: ${JSON.stringify(o2?.ops)}`);

      expectJson(
        await http.post(`/databases/${db}/transactions`, {
          operations: [
            { op: "Create", collection: "customers", id: "c3", data: { email: "cy@example.com", name: "Cy" } },
            { op: "Create", collection: "orders", id: "o3", data: { customer_id: "c3", amount: 30 } },
          ],
        }, { token }),
        200,
        "2-collection transaction",
      );
      const tx = await follow(stream, "atomic tx frame", mirrors, (f) => touching("c3")(f) || touching("o3")(f));
      equal(changedIds(delta(tx, "customers", "tx")), ["c3"], "tx customers put");
      equal(changedIds(delta(tx, "orders", "tx")), ["o3"], "tx orders put in the same frame");
      equal(field(delta(tx, "orders", "tx").put[0]?.data, "customer.id", "o3 include"), "c3", "o3 included customer");
      ok(delta(tx, "customers", "tx").total === 3 && delta(tx, "orders", "tx").total === 3, "tx totals");

      expectStatus(await http.delete(`${docs("customers")}/c2`, { token }), 200, "DELETE c2");
      const cascade = await follow(stream, "FK cascade frame", mirrors, (f) => touching("c2")(f) || touching("o2")(f));
      ok(delta(cascade, "customers", "cascade").rm.includes("c2") && delta(cascade, "customers", "cascade").total === 2, "c2 removed, total 2");
      ok(delta(cascade, "orders", "cascade").rm.includes("o2") && delta(cascade, "orders", "cascade").total === 2, "cascade removed o2 in the same frame, total 2");
      equal([customers.ids(), orders.ids()], [["c1", "c3"], ["o1", "o3"]], "mirrored live state");
    } finally {
      stream.close();
    }
  });

  await step("resume digest (empty + minimal delta) and ?format=datastar _-prefixed signals", async () => {
    const body = { queries, resume: { customers: customers.resume(), orders: orders.resume() } };
    const unchanged = await SseStream.open(http.baseUrl, `/databases/${db}/live`, { token, json: body });
    try {
      equal(Object.keys((await nextFrame(unchanged, "resume unchanged")).q), [], "unchanged resume must send an empty delta");
    } finally {
      unchanged.close();
    }
    await patch("customers", "c3", { name: "Cyd" });
    const stale = await SseStream.open(http.baseUrl, `/databases/${db}/live`, { token, json: body });
    try {
      const resumed = await nextFrame(stale, "resume stale");
      for (const [alias, id] of [["customers", "c3"], ["orders", "o3"]] as const) {
        const d = delta(resumed, alias, "resume stale");
        ok(!d.reset && d.rm.length === 0, `${alias} stale resume must be a minimal delta, not a reset`);
        equal(changedIds(d), [id], `${alias} stale resume resends only the changed row`);
      }
    } finally {
      stale.close();
    }
    const signals = await SseStream.open(http.baseUrl, `/databases/${db}/collections/customers/live?format=datastar&mode=aggregate`, { token });
    try {
      const first = await signals.next("aggregate signal", (e) => e.event === "datastar-patch-signals");
      equal(first.data, 'signals {"_customers":{"count":2}}', "datastar aggregate signal");
      expectJson(await http.post(docs("customers"), { id: "c4", email: "dee@example.com", name: "Dee" }, { token }), 201, "insert c4");
      const next = await signals.next("aggregate signal update", (e) => e.event === "datastar-patch-signals");
      equal(next.data, 'signals {"_customers":{"count":3}}', "datastar aggregate signal after insert");
    } finally {
      signals.close();
    }
  });

  await step("snapshots: every changed result arrives as a full ordered reset, unchanged results stay silent, empty results keep total and digest", async () => {
    const tasks = `/databases/${db}/collections/tasks`;
    expectJson(await http.post(`/databases/${db}/collections`, { name: "tasks", mode: "Schemaless" }, { token }), 201, "POST tasks");
    expectJson(await http.post(`${tasks}/bulk/insert`, { documents: [{ id: "t1", status: "open", rank: 2 }, { id: "t2", status: "open", rank: 1 }, { id: "t3", status: "done", rank: 3 }] }, { token }), 201, "seed tasks");
    const watch = { collection: "tasks", where: { status: "open" }, sort: [{ field: "rank", direction: "Asc" }], includeTotal: true };
    const body = { snapshots: true, queries: { watch, other: { collection: "customers", id: "c1" } } };
    const rejected = async (path: string, json: unknown, label: string): Promise<void> => {
      equal(expectJson(await http.post(path, json, { token }), 400, label)["code"], "validation_error", label);
    };
    await rejected(`/databases/${db}/live`, { ...body, resume: { watch: { d: "x" } } }, "snapshots with resume");
    await rejected(`/databases/${db}/live?format=datastar`, body, "snapshots with datastar");
    const full = (d: WireDelta, ids: string[], label: string): void => {
      ok(d.reset && d.chg.length === 0 && d.rm.length === 0 && d.d.length > 0, `${label}: must be a reset with digest and no diff ops`);
      equal(d.put.map((row) => row.id), ids, `${label}: full ordered rows`);
      equal(d.total, ids.length, `${label}: total`);
    };
    const stream = await SseStream.open(http.baseUrl, `/databases/${db}/live`, { token, json: body });
    const watched = createClient({ url: http.baseUrl, apiKey: token }).db(db).collection("tasks")
      .query().whereEq("status", "open").sort("rank").includeTotal().watch({ debounceMs: 0 });
    const matches = (...ids: string[]): boolean => {
      const snapshot = watched.get();
      return snapshot.status === "live" && snapshot.total === ids.length && snapshot.items.length === ids.length
        && snapshot.items.every((row, i) => row.id === ids[i]);
    };
    try {
      const initial = await nextFrame(stream, "snapshot initial");
      await until("builder initial result", () => matches("t2", "t1"));
      full(delta(initial, "watch", "initial"), ["t2", "t1"], "initial");
      ok(delta(initial, "other", "initial").reset, "every query starts with a full result");
      await patch("tasks", "t1", { rank: 0 });
      const reordered = await nextFrame(stream, "snapshot reorder");
      full(delta(reordered, "watch", "reorder"), ["t1", "t2"], "reorder");
      await until("builder reorder", () => matches("t1", "t2"));
      ok(reordered.q["other"] === undefined, "unchanged results are not resent");
      await patch("tasks", "t3", { status: "open" });
      full(delta(await nextFrame(stream, "snapshot filter enter"), "watch", "filter enter"), ["t1", "t2", "t3"], "filter enter");
      expectJson(await http.post(`${tasks}/bulk/update`, { where: { status: "open" }, set: { status: "done" } }, { token }), 200, "close all tasks");
      const emptied = await nextFrame(stream, "snapshot empty");
      full(delta(emptied, "watch", "empty"), [], "empty");
      await until("builder empty result", () => matches());
      ok(delta(emptied, "watch", "empty").d !== delta(initial, "watch", "initial").d, "empty result carries its own digest");
    } finally {
      watched.close();
      stream.close();
    }
    ok(watched.closed, "builder releases its live query");
  });

  await step("read-scoped API key streams live and revocation emits event: revoked", async () => {
    ok(tenant !== undefined, "tenant from previous step");
    const readOnly = await createKey(http, tenant, "live-read", ["read"]);
    equal(expectJson(await http.post(docs("customers"), { email: "nope@example.com" }, { token: readOnly.secret }), 403, "read key write")["code"], "insufficient_scope", "read key cannot write");
    const stream = await SseStream.open(http.baseUrl, `/databases/${db}/live`, { token: readOnly.secret, json: { queries: { customers: queries.customers } } });
    try {
      ok(delta(await nextFrame(stream, "read key initial"), "customers", "read key").reset, "read key initial reset");
      expectJson(await http.delete(`/projects/${tenant.projectId}/keys/${readOnly.id}`, { token: tenant.userToken }), 200, "revoke read key");
      const revokedAt = Date.now();
      equal(await stream.json("revoked event", "revoked", () => true, 2_000), { reason: "api_key_revoked" }, "revoked payload");
      ok(await stream.closedByServer(2_000), "server must close the stream after revocation");
      ok(Date.now() - revokedAt < 2_000, "revocation must reach the stream promptly");
    } finally {
      stream.close();
    }
    expectStatus(await http.get(`/databases/${db}/collections/customers/count`, { token: readOnly.secret }), 401, "revoked key rejected");
  });

  await step("TS SDK db.live(): only confirmed rows reach subscribers, conflicts leave rows unchanged and writes settle on the watermark", async () => {
    const session: LiveSession = createClient({ url: http.baseUrl, apiKey: token }).db(db).live({ debounceMs: 0 });
    try {
      const people = session.query("customers", { total: true });
      await until("SDK live snapshot", () => people.get().status === "live" && people.get().total === 3);
      const before = people.get();
      const update = session.mutate.update("customers", "c1", { name: "Ada Lovelace" });
      ok(people.get() === before && !before.pending, "submitting a write cannot change the live snapshot");
      const settled = await within("confirmed update", update.settled);
      ok(settled.ok && update.status === "settled", `update must settle: ${JSON.stringify(settled)}`);
      const mark = parseBookmark(update.bookmark);
      const watermark = session.watermark;
      ok(mark !== null && watermark !== null && vectorCovers(watermark, mark.originNode, mark.seq), "settled only once live vv covers the write bookmark");
      ok(rowOf(people, "c1")?.data["name"] === "Ada Lovelace" && rowOf(people, "c1")?.pending !== true, "the database frame supplies the updated row");
      const original = rowOf(people, "c3")?.data["email"];
      let sawUnconfirmed = false;
      const unsubscribe = people.subscribe(() => {
        sawUnconfirmed ||= people.get().pending || rowOf(people, "c3")?.data["email"] !== original;
      });
      const conflict = session.mutate.update("customers", "c3", { email: "ada@example.com" });
      const failed: SdkResult<unknown> = await within("conflicting update", conflict.settled);
      unsubscribe();
      ok(!failed.ok && failed.error.status === 409 && failed.error.code === "unique_violation", `conflict must fail with 409 unique_violation: ${JSON.stringify(failed)}`);
      equal(conflict.status, "failed", "conflict mutation status");
      ok(!sawUnconfirmed && rowOf(people, "c3")?.data["email"] === original, "a rejected write must never appear in live results");
    } finally {
      session.close();
    }
    const quiet: LiveSession = createClient({ url: http.baseUrl, apiKey: token }).db(db).live({ debounceMs: 0 });
    try {
      const only = quiet.doc("customers", "c1");
      await until("SDK live doc", () => only.get().status === "live");
      const unseen = quiet.mutate.update("customers", "c3", { name: "Cyrus" });
      const outcome = await within("update outside every watched result (throttled watermark, two intervals)", unseen.settled, 2 * serverFeatures.liveWatermarkIntervalMs);
      ok(outcome.ok && unseen.status === "settled", `a write no watched result reflects must settle on a watermark frame: ${unseen.status}`);
    } finally {
      quiet.close();
    }
    const idle = await SseStream.open(http.baseUrl, `/databases/${db}/live`, { token, json: { queries: { customers: queries.customers } } });
    try {
      const opened = await idle.json("idle stream initial", "live");
      const sid = opened["sid"];
      ok(typeof sid === "string" && sid.length > 0, `the first live frame must name the stream: ${JSON.stringify(opened).slice(0, 200)}`);
      const covered = async (label: string, headers: Record<string, string>, timeoutMs: number): Promise<void> => {
        const write = await http.send("PATCH", `${docs("orders")}/o1`, { token, json: { amount: Date.now() }, headers });
        expectStatus(write, 200, "PATCH orders/o1");
        const mark = parseBookmark(write.headers.get("x-terrascale-bookmark"));
        ok(mark !== null, "write to an unwatched collection returns a bookmark");
        const deadline = Date.now() + timeoutMs;
        for (;;) {
          const frame = await nextFrame(idle, label, Math.max(1, deadline - Date.now()));
          ok(Object.keys(frame.q).length === 0, `a write to an unwatched collection must not touch the watched query: ${JSON.stringify(frame)}`);
          if (BigInt(frame.vv[mark.originNode] ?? 0) >= mark.seq) {
            return;
          }
        }
      };
      await covered("throttled watermark broadcast after a write without the header", {}, 2 * serverFeatures.liveWatermarkIntervalMs);
      await covered("prompt watermark for the writer's own stream, well inside one broadcast interval", { "x-terrascale-live-stream": sid }, serverFeatures.liveWatermarkIntervalMs / 2);
    } finally {
      idle.close();
    }
  });

  await step("maxEventBytes: an over-limit query gets a retryable event_too_large error, the other query stays live on the same stream", async () => {
    const limit = 65_536;
    expectJson(await http.post(`/databases/${db}/collections`, { name: "blobs", mode: "Schemaless" }, { token }), 201, "POST blobs");
    const pad = "x".repeat(40_000);
    expectJson(await http.post(`/databases/${db}/collections/blobs/bulk/insert`, { documents: [{ id: "b1", pad }, { id: "b2", pad }, { id: "e1", pad }] }, { token }), 201, "bulk insert blobs");
    const wire = (events: readonly SseEvent[]) => {
      for (const event of events) {
        ok(event.bytes <= limit, `no event on the wire may exceed the announced ${limit} bytes: ${event.event} event of ${event.bytes} bytes`);
      }
    };
    const firstEvent = async (body: unknown): Promise<SseEvent> => {
      const probe = await SseStream.open(http.baseUrl, `/databases/${db}/live`, { token, json: body });
      try {
        return await probe.next("first event");
      } finally {
        probe.close();
      }
    };
    const stream = await SseStream.open(http.baseUrl, `/databases/${db}/live`, {
      token,
      json: { maxEventBytes: limit, queries: { small: { collection: "customers", id: "c1" }, big: { collection: "blobs" } } },
    });
    try {
      const sized = (event: SseEvent) => {
        wire([event]);
        return true;
      };
      const error = await stream.json("over-limit query error", "error");
      ok(error["q"] === "big" && error["code"] === "event_too_large" && error["retryable"] === true, `over-limit query must fail alone with a retryable event_too_large: ${JSON.stringify(error)}`);
      const first = await stream.next("initial frame without the over-limit query", (event) => event.event === "live" && sized(event));
      const initial = parseFrame(JSON.parse(first.data) as JsonObject, "initial frame");
      ok(initial.q["small"] !== undefined && initial.q["big"] === undefined, `initial frame carries only the small query: ${Object.keys(initial.q).join(",")}`);
      await patch("customers", "c1", { name: "Ada Byron" });
      const update = await stream.next("small query keeps updating", (event) => event.event === "live" && sized(event) && (JSON.parse(event.data) as { q?: Record<string, unknown> }).q?.["small"] !== undefined);
      ok(update.data.includes("Ada Byron"), "small query delta delivered on the same stream");
      wire(stream.seen);
    } finally {
      stream.close();
    }
    const edge = { queries: { edge: { collection: "blobs", id: "e1" } } };
    await patch("blobs", "e1", { pad: "y".repeat(limit) });
    const size = (await firstEvent(edge)).bytes;
    ok(size > limit, `the unlimited first event for the edge document must exceed ${limit} bytes on the wire: ${size}`);
    const over = await firstEvent({ ...edge, maxEventBytes: size - 1 });
    ok(over.bytes <= size - 1 && over.event === "error" && over.data.includes("event_too_large"), `a first event one byte over maxEventBytes must become event_too_large within the limit: ${over.event} of ${over.bytes} bytes`);
    const exact = await firstEvent({ ...edge, maxEventBytes: size });
    ok(exact.event === "live" && exact.bytes === size, `a first event of exactly maxEventBytes must be delivered: ${exact.event} of ${exact.bytes} bytes, expected ${size}`);
  });
  await concurrentReadsStep(http, step);
  await listenerFaultsStep(step);
  await relationFiltersStep(http, step);
}
