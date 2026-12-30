import { randomUUID } from "node:crypto";
import net from "node:net";
import { arr, equal, field, num, obj, ok, str, type JsonObject } from "../assert.ts";
import type { Context } from "../context.ts";
import { expectJson, type HttpResponse } from "../http.ts";
import type { Step } from "../runner.ts";
import { createKey, createTenant } from "../tenant.ts";
import { activate, allowFunctions, call as callOnce, callWhenAdmitted, manifest, settled as settledUsage, signInByMail, startFunctionsNode, startFunctionsPair, until, uploadModule } from "../functions.ts";

const first = `export async function order(ctx, args) {
  const saved = await ctx.db.insert("main", "orders", { item: args.item, by: "v1" });
  ctx.log.info("order saved", { item: args.item });
  return { id: saved.id, by: "v1" };
}
export function fail() {
  const missing = undefined;
  return missing.name;
}
export function refuse(ctx) {
  throw new ctx.UserError("out_of_stock", "nothing left", 409);
}
export function spin() {
  for (;;) {}
}
export async function slow(ctx, args) {
  await ctx.db.insert("main", "slow", { marker: args.marker });
  await new Promise((resolve) => setTimeout(resolve, 20000));
}
`;

const second = `export async function order(ctx, args) {
  const found = await ctx.db.query("main", "orders", {});
  return { count: found.length, by: "v2", item: args.item };
}
`;

const mark = `export async function mark(ctx, args) {
  await ctx.db.insert("main", "marks", { marker: args.marker });
  await new Promise((resolve) => setTimeout(resolve, args.ms));
  return { marker: args.marker };
}
`;

async function sameKeyOnTwoServers(): Promise<void> {
  const pair = await startFunctionsPair("functions-same-key", { TS_FUNCTIONS_TEST_ENGINE: "0" });
  try {
    const [a, b] = pair.nodes;
    const fn = "marks";
    const owner = await signInByMail(a.http, a.mailDir, a.ownerEmail);
    const tenant = await createTenant(a.http, "fnpair", "main");
    await allowFunctions(a.http, owner.token, tenant);
    const p = `/projects/${tenant.projectId}`;
    const token = tenant.userToken;
    expectJson(await a.http.post(`${p}/databases/main/collections`, { name: "marks", mode: "Schemaless" }, { token }), 201, "create marks");
    expectJson(await a.http.post(`${p}/functions`, { name: fn, language: "javascript" }, { token }), 201, "create the function");
    const version = str(expectJson(await uploadModule(a.http, token, tenant.projectId, fn, manifest(["mark"]), mark), 201, "upload")["id"], "version id");
    await until("the version to be ready", 60_000, async () => (expectJson(await a.http.get(`${p}/functions/${fn}/versions/${version}`, { token }), 200, "version")["state"] === "ready" ? true : undefined));
    expectJson(await a.http.send("PATCH", `${p}/functions/${fn}`, { token, json: { grants: [{ kind: "database", name: "main", access: "write" }] } }), 200, "grant write");
    await activate(a.http, token, tenant.projectId, fn, version);
    const run = (node: typeof a, marker: string, ms: number, key: string): Promise<HttpResponse> => callOnce(node.http, token, tenant.projectId, fn, "mark", { marker, ms }, { "Idempotency-Key": key });
    for (const node of pair.nodes) await until("both servers to run the function", 60_000, async () => ((await callWhenAdmitted(node.http, token, tenant.projectId, fn, "mark", { marker: "warm", ms: 0 })).status === 200 ? true : undefined));
    const writes = async (node: typeof a, marker: string): Promise<number> =>
      arr(expectJson(await node.http.get(`${p}/databases/main/collections/marks/documents?limit=500`, { token }), 200, "list marks")["items"], "items").filter((item) => JSON.stringify(item).includes(marker)).length;

    for (let round = 0; round < 6; round++) {
      const marker = randomUUID();
      const answers = await Promise.all([run(a, marker, 300, `same-${marker}`), run(b, marker, 300, `same-${marker}`)]);
      equal(answers.map((answer) => answer.status), [200, 200], `both servers answer: ${answers.map((answer) => answer.text).join(" ")}`);
      equal(answers.filter((answer) => answer.headers.get("idempotent-replayed") === "true").length, 1, "one of the two answers is the repeat");
      equal(answers[0].headers.get("x-terrascale-invocation"), answers[1].headers.get("x-terrascale-invocation"), "both answers name the same invocation");
      const flush = randomUUID();
      equal((await run(a, flush, 0, `flush-a-${flush}`)).status, 200, "a later write on the first server");
      equal((await run(b, flush, 0, `flush-b-${flush}`)).status, 200, "a later write on the second server");
      await until("both later writes on both servers", 30_000, async () => ((await writes(a, flush)) === 2 && (await writes(b, flush)) === 2 ? true : undefined));
      equal([await writes(a, marker), await writes(b, marker)], [1, 1], "the function ran once");
    }

    const marker = randomUUID();
    const lost = run(b, marker, 6_000, `lost-${marker}`).catch(() => undefined);
    await until("the write to land", 15_000, async () => ((await writes(b, marker)) === 1 ? true : undefined));
    await b.node.kill();
    equal(await lost, undefined, "the caller loses the connection");
    const repeat = await run(a, marker, 6_000, `lost-${marker}`);
    equal([repeat.status, obj(repeat.body, "repeat")["code"]], [502, "function_outcome_unknown"], `the other server does not run it again: ${repeat.text}`);
    const alone = randomUUID();
    equal((await run(a, alone, 0, `alone-${alone}`)).status, 200, "the server that is left still runs calls with a key");
    equal((await run(a, alone, 0, `alone-${alone}`)).headers.get("idempotent-replayed"), "true", "and answers their repeats");
  } finally {
    await pair.stop();
  }
}

export async function functionsJavaScriptPhase(_ctx: Context, step: Step): Promise<void> {
  const fnNode = await startFunctionsNode("functions-javascript", { TS_FUNCTIONS_TEST_ENGINE: "0" });
  try {
    const http = fnNode.http;
    const fn = "orders";
    const owner = await signInByMail(http, fnNode.mailDir, fnNode.ownerEmail);
    const tenant = await createTenant(http, "fnjs", "main");
    await allowFunctions(http, owner.token, tenant);
    const p = `/projects/${tenant.projectId}`;
    const caller = (await createKey(http, tenant, "fnjs-caller", ["functions:invoke"])).secret;
    expectJson(await http.post(`${p}/databases/main/collections`, { name: "orders", mode: "Schemaless" }, { token: tenant.key }), 201, "create orders");
    expectJson(await http.post(`${p}/functions`, { name: fn, language: "javascript" }, { token: tenant.userToken }), 201, "create the function");
    const stored = async (): Promise<number> => arr(expectJson(await http.get(`${p}/databases/main/collections/orders/documents`, { token: tenant.key }), 200, "list orders")["items"], "items").length;
    const settled = async (code: string, handlers: readonly string[]): Promise<JsonObject> => {
      const uploaded = expectJson(await uploadModule(http, tenant.userToken, tenant.projectId, fn, manifest(handlers), code), 201, "upload");
      return until("the version to settle", 60_000, async () => {
        const version = expectJson(await http.get(`${p}/functions/${fn}/versions/${str(uploaded["id"], "id")}`, { token: tenant.userToken }), 200, "version");
        return version["state"] === "preparing" ? undefined : version;
      });
    };
    const ready = async (code: string, handlers: readonly string[]): Promise<string> => {
      const version = await settled(code, handlers);
      equal(version["state"], "ready", `the version is ready: ${JSON.stringify(version["diagnostics"])}`);
      return str(version["id"], "version id");
    };
    const call = (handler: string, args: unknown): Promise<HttpResponse> => callWhenAdmitted(http, caller, tenant.projectId, fn, handler, args);
    const history = async (answer: HttpResponse): Promise<JsonObject> => until("the invocation in history", 15_000, async () => {
      const found = await http.get(`${p}/functions/${fn}/invocations/${str(answer.headers.get("x-terrascale-invocation"), "invocation id")}`, { token: tenant.userToken });
      return found.status === 200 ? obj(found.body, "invocation") : undefined;
    });
    let v1 = "";

    await step("functions javascript: broken code, and a handler that is not called, are rejected with the reason", async () => {
      const broken = await settled("export function order( {", ["order"]);
      equal([broken["state"], obj(arr(broken["diagnostics"], "diagnostics")[0], "diagnostic")["code"]], ["rejected", "syntax_error"], "a syntax error");
      const job = Buffer.from(JSON.stringify({ language: "javascript", sdkVersion: "test", handlers: [{ name: "order", trigger: "job" }] }));
      const refused = await uploadModule(http, tenant.userToken, tenant.projectId, fn, job, second);
      ok(refused.text.includes("trigger_unsupported"), `an unsupported trigger is refused: ${refused.text}`);
    });

    await step("functions javascript: a version is tested before it is active, and a dry run keeps nothing", async () => {
      v1 = await ready(first, ["order", "fail", "refuse", "spin", "slow"]);
      expectJson(await http.send("PATCH", `${p}/functions/${fn}`, { token: tenant.userToken, json: { grants: [{ kind: "database", name: "main", access: "write" }] } }), 200, "grant write");
      const tested = expectJson(await http.post(`${p}/functions/${fn}/handlers/order/test`, { event: { item: "tea" }, dryRun: true, version: v1 }, { token: tenant.userToken }), 200, "test order");
      equal([field(tested, "invocation.status", "test"), tested["rolledBack"]], ["ok", true], `the test ran and was undone: ${JSON.stringify(tested)}`);
      expectJson(await http.get(`${p}/functions/${fn}/invocations/${field(tested, "invocation.id", "test")}`, { token: tenant.userToken }), 200, "the finished test is in the history at once");
      equal(await stored(), 0, "nothing was stored");
      const consoleHeaders = { cookie: `ts_session=${tenant.userToken}`, origin: http.baseUrl, "datastar-request": "true" };
      const ran = await http.form(`/app/_/functions/test?projectId=${tenant.projectId}`, { fn, handler: "order", version: v1, event: '{"item":"tea"}', dryRun: "true" }, { headers: consoleHeaders });
      ok(ran.status === 200 && ran.text.includes("view=invocations") && ran.text.includes("inv="), `the console opens the finished test: ${ran.status} ${ran.text}`);
      const reader = await http.get("/functions-sdk/manifest.js");
      ok(reader.status === 200 && reader.text.includes("readManifest"), "the console editor gets the file that reads the handlers");
    });

    await step("functions javascript: a call with an API key writes to the database and its log and output are in the history", async () => {
      await activate(http, tenant.userToken, tenant.projectId, fn, v1);
      const answer = await call("order", { item: "tea" });
      equal(answer.status, 200, `order: ${answer.text}`);
      equal(obj(answer.body, "order")["by"], "v1", "version 1 answered");
      equal(await stored(), 1, "the order is stored");
      const detail = await history(answer);
      equal(detail["status"], "ok", "history status");
      ok(arr(detail["logs"], "logs").some((line) => String(obj(line, "line")["message"]).includes("order saved")), `the log line is kept: ${JSON.stringify(detail["logs"])}`);
    });

    await step("functions javascript: a user error keeps its status, a crash names its line and an endless loop is stopped", async () => {
      const refused = await call("refuse", {});
      equal([refused.status, obj(refused.body, "refuse")["code"]], [409, "out_of_stock"], `refuse: ${refused.text}`);
      const failed = await call("fail", {});
      equal(failed.status, 500, `fail: ${failed.text}`);
      const frames = arr(obj((await history(failed))["error"], "error")["frames"], "frames").map((frame) => obj(frame, "frame"));
      equal(num(frames[0]?.["line"], "line"), 8, `the crash names line 8: ${JSON.stringify(frames)}`);
      const spun = await call("spin", {});
      equal([spun.status, obj(spun.body, "spin")["code"]], [500, "function_limit_exceeded"], `spin: ${spun.text}`);
    });

    await step("functions javascript: a call cut off after a write answers 502 outcome unknown to its Idempotency-Key, and is not run or billed again", async () => {
      expectJson(await http.post(`${p}/databases/main/collections`, { name: "slow", mode: "Schemaless" }, { token: tenant.key }), 201, "create slow");
      const writes = async (): Promise<number> => arr(expectJson(await http.get(`${p}/databases/main/collections/slow/documents`, { token: tenant.key }), 200, "list slow")["items"], "items").length;
      const headers = { "Idempotency-Key": `e2e-${randomUUID()}` };
      const args = { marker: randomUUID() };
      const cut = new AbortController();
      const before = await settledUsage(http, tenant);
      const running = callOnce(http, caller, tenant.projectId, fn, "slow", args, headers, cut.signal).catch(() => undefined);
      await until("the write to land", 15_000, async () => ((await writes()) === 1 ? true : undefined));
      cut.abort();
      await running;
      const replay = await callOnce(http, caller, tenant.projectId, fn, "slow", args, headers);
      equal([replay.status, obj(replay.body, "replay")["code"], replay.headers.get("idempotent-replayed")], [502, "function_outcome_unknown", "true"], `the cut off call keeps its outcome: ${replay.text}`);
      const billed = await settledUsage(http, tenant);
      ok(billed > before, "the cut off call is billed");
      equal((await callOnce(http, caller, tenant.projectId, fn, "slow", args, headers)).status, 502, "a second repeat answers the same");
      equal(await settledUsage(http, tenant), billed, "the repeats are not billed");
      equal(await writes(), 1, "the repeats wrote nothing");
    });

    await step("functions javascript: a call whose server is killed after its write is not run again by a repeat with the same Idempotency-Key", async () => {
      const writes = async (marker: string): Promise<number> =>
        arr(expectJson(await http.get(`${p}/databases/main/collections/slow/documents`, { token: tenant.key }), 200, "list slow")["items"], "items").filter((item) => JSON.stringify(item).includes(marker)).length;
      const headers = { "Idempotency-Key": `e2e-${randomUUID()}` };
      const args = { marker: randomUUID() };
      const lost = callOnce(http, caller, tenant.projectId, fn, "slow", args, headers).catch(() => undefined);
      await until("the write to land", 15_000, async () => ((await writes(args.marker)) === 1 ? true : undefined));
      await fnNode.node.kill();
      equal(await lost, undefined, "the caller loses the connection");
      fnNode.node.start();
      await fnNode.node.waitReady(60_000);
      await until("functions to run again", 60_000, async () => ((await call("refuse", {})).status === 409 ? true : undefined));
      for (const label of ["the first repeat", "the second repeat"]) {
        const repeat = await callOnce(http, caller, tenant.projectId, fn, "slow", args, headers);
        equal([repeat.status, obj(repeat.body, "repeat")["code"]], [502, "function_outcome_unknown"], `${label}: ${repeat.text}`);
      }
      const other = await callOnce(http, caller, tenant.projectId, fn, "slow", { marker: randomUUID() }, headers);
      equal([other.status, obj(other.body, "other")["code"]], [422, "idempotency_key_reused"], `another body with the lost key: ${other.text}`);
      equal(await writes(args.marker), 1, "the repeats wrote nothing");
    });

    await step("functions javascript: a second version replaces the first and going back restores it", async () => {
      const v2 = await ready(second, ["order"]);
      await activate(http, tenant.userToken, tenant.projectId, fn, v2);
      const now = await call("order", { item: "coffee" });
      equal(now.body, { count: 1, by: "v2", item: "coffee" }, `version 2 answers: ${now.text}`);
      await activate(http, tenant.userToken, tenant.projectId, fn, v1);
      const back = await call("order", { item: "milk" });
      equal(obj(back.body, "order")["by"], "v1", `version 1 answers again: ${back.text}`);
      equal(await stored(), 2, "the second order is stored");
    });

    await step("functions javascript: the same Idempotency-Key on two servers at once runs once, also when one of them is then killed", sameKeyOnTwoServers);

    await step("functions javascript: a queue message under work when the server stops is finished first and does not run again", async () => {
      const worker = "stopper";
      const code = `const marker = Symbol.for("terrascale.functions");
export const consume = Object.freeze({ [marker]: "test", trigger: "queue", options: Object.freeze({ queue: "main/todo" }), handler: async (ctx) => {
  await ctx.db.insert("main", "runs", { phase: "start" });
  await new Promise((resolve) => setTimeout(resolve, 1500));
  await ctx.db.insert("main", "runs", { phase: "end" });
} });
`;
      expectJson(await http.post(`${p}/databases/main/collections`, { name: "runs", mode: "Schemaless" }, { token: tenant.key }), 201, "create runs");
      expectJson(await http.post(`${p}/functions`, { name: worker, language: "javascript" }, { token: tenant.userToken }), 201, "create the worker");
      const parts = Buffer.from(JSON.stringify({ language: "javascript", sdkVersion: "test", handlers: [{ name: "consume", trigger: "queue", queue: "main/todo" }] }));
      const version = str(expectJson(await uploadModule(http, tenant.userToken, tenant.projectId, worker, parts, code), 201, "upload")["id"], "version id");
      await until("the worker to be ready", 60_000, async () => (expectJson(await http.get(`${p}/functions/${worker}/versions/${version}`, { token: tenant.userToken }), 200, "version")["state"] === "ready" ? true : undefined));
      const grants = [{ kind: "database", name: "main", access: "write" }, { kind: "queue", name: "main/todo", access: "write" }];
      expectJson(await http.send("PATCH", `${p}/functions/${worker}`, { token: tenant.userToken, json: { grants } }), 200, "grants");
      await activate(http, tenant.userToken, tenant.projectId, worker, version);
      const runs = async (phase: string): Promise<number> =>
        arr(expectJson(await http.get(`${p}/databases/main/collections/runs/documents?limit=100`, { token: tenant.key }), 200, "list runs")["items"], "items").filter((item) => JSON.stringify(item).includes(`"${phase}"`)).length;
      expectJson(await http.post(`${p}/databases/main/queues/todo/send`, { body: { n: 1 } }, { token: tenant.key }), 200, "send");
      await until("the message to be under work", 60_000, async () => ((await runs("start")) === 1 ? true : undefined));
      process.kill(fnNode.node.pid ?? 0, "SIGTERM");
      equal((await fnNode.node.waitExit(30_000))?.code, 0, "the server stops by itself");
      fnNode.node.start();
      await fnNode.node.waitReady(60_000);
      equal(await runs("end"), 1, "the work was finished before the stop ended");
      await new Promise((resolve) => setTimeout(resolve, 15_000));
      equal([await runs("start"), await runs("end")], [1, 1], "the message ran once");
    });

    await step("functions javascript: a stopping server starts no scheduled run while it waits for an open connection", async () => {
      const clock = "clock";
      const code = `const marker = Symbol.for("terrascale.functions");
export const tick = Object.freeze({ [marker]: "test", trigger: "schedule", options: Object.freeze({ cron: "* * * * *", timeZone: "UTC" }), handler: async (ctx) => {
  await ctx.db.insert("main", "ticks", {});
} });
`;
      for (const name of ["ticks", "large"]) expectJson(await http.post(`${p}/databases/main/collections`, { name, mode: "Schemaless" }, { token: tenant.key }), 201, `create ${name}`);
      const text = "x".repeat(200_000);
      for (let i = 0; i < 40; i += 8) {
        await Promise.all(Array.from({ length: 8 }, async (_, j) => expectJson(await http.post(`${p}/databases/main/collections/large/documents`, { n: i + j, text }, { token: tenant.key }), 201, "large document")));
      }
      expectJson(await http.post(`${p}/functions`, { name: clock, language: "javascript" }, { token: tenant.userToken }), 201, "create the clock");
      const parts = Buffer.from(JSON.stringify({ language: "javascript", sdkVersion: "test", handlers: [{ name: "tick", trigger: "schedule", cron: "* * * * *", timeZone: "UTC" }] }));
      const version = str(expectJson(await uploadModule(http, tenant.userToken, tenant.projectId, clock, parts, code), 201, "upload")["id"], "version id");
      await until("the clock to be ready", 60_000, async () => (expectJson(await http.get(`${p}/functions/${clock}/versions/${version}`, { token: tenant.userToken }), 200, "version")["state"] === "ready" ? true : undefined));
      expectJson(await http.send("PATCH", `${p}/functions/${clock}`, { token: tenant.userToken, json: { grants: [{ kind: "database", name: "main", access: "write" }] } }), 200, "grants");
      await activate(http, tenant.userToken, tenant.projectId, clock, version);
      const ticks = async (): Promise<number> => arr(expectJson(await http.get(`${p}/databases/main/collections/ticks/documents`, { token: tenant.key }), 200, "list ticks")["items"], "items").length;
      await until("the first scheduled run", 80_000, async () => ((await ticks()) > 0 ? true : undefined));
      await new Promise((resolve) => setTimeout(resolve, 57_000 - (Date.now() % 60_000)));
      const before = await ticks();
      const address = new URL(http.baseUrl);
      await new Promise<void>((resolve, reject) => {
        const socket = net.connect(Number(address.port), address.hostname, () => socket.write(`GET ${p}/databases/main/collections/large/export HTTP/1.1\r\nhost: ${address.host}\r\nauthorization: Bearer ${tenant.key}\r\n\r\n`));
        socket.once("data", (head: Buffer) => {
          socket.pause();
          if (head.toString("latin1").startsWith("HTTP/1.1 200")) resolve();
          else reject(new Error(head.toString("latin1").slice(0, 200)));
        });
        socket.on("error", () => undefined);
      });
      process.kill(fnNode.node.pid ?? 0, "SIGTERM");
      const minute = Math.floor(Date.now() / 60_000);
      equal((await fnNode.node.waitExit(30_000))?.code, 0, "the server stops by itself");
      ok(Math.floor(Date.now() / 60_000) > minute, "a scheduled minute began while the server was stopping");
      fnNode.node.start();
      await fnNode.node.waitReady(60_000);
      equal(await ticks(), before, "the stopping server left that run to the others");
    });
  } finally {
    await fnNode.stop();
  }
}
