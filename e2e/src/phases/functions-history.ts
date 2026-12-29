import path from "node:path";
import { DatabaseSync } from "node:sqlite";
import { arr, equal, num, obj, ok, str, type JsonObject } from "../assert.ts";
import { activate, call, callWhenAdmitted, until, type FunctionsNode } from "../functions.ts";
import { expectJson } from "../http.ts";
import type { Step } from "../runner.ts";
import { upgradeToPro } from "./files-billing.ts";
import { openStream } from "./functions-api.ts";
import type { Project } from "./functions-regions.ts";

export const sayCode = `export async function say(ctx, args) {
  console.log("said " + args.text);
  if (args.fail) throw new Error("failed on purpose");
  return args.text;
}
`;

const answerLimitMs = 4_000;

const pageLimitMs = 6_000;

type Call = { readonly id: string; readonly region: string };

type Page = { readonly items: readonly JsonObject[]; readonly next: string | undefined; readonly missing: readonly unknown[] };

const ids = (items: readonly JsonObject[]): string[] => items.map((item) => str(item["id"], "id"));

const region = (node: FunctionsNode): string => node.node.spec.region;

async function list(node: FunctionsNode, project: Project, fn: string, query = ""): Promise<Page> {
  const body = expectJson(await node.http.get(`${project.path}/functions/${fn}/invocations?${query}`, { token: project.tenant.userToken }), 200, `history in ${region(node)}`);
  return { items: arr(body["items"], "items").map((item) => obj(item, "item")), next: body["nextCursor"] as string | undefined, missing: arr(body["missingRegions"] ?? [], "missingRegions") };
}

async function walk(node: FunctionsNode, project: Project, fn: string, limit: number): Promise<string[]> {
  const seen: string[] = [];
  let page = await list(node, project, fn, `limit=${limit}`);
  for (;;) {
    seen.push(...ids(page.items));
    if (page.next === undefined) return seen;
    page = await list(node, project, fn, `limit=${limit}&cursor=${page.next}`);
  }
}

async function say(node: FunctionsNode, project: Project, text: string, fail = false): Promise<Call> {
  const answer = await callWhenAdmitted(node.http, project.tenant.userToken, project.tenant.projectId, "say", "say", { text, fail });
  equal(answer.status, fail ? 500 : 200, `${text}: ${answer.text}`);
  return { id: str(answer.headers.get("x-terrascale-invocation"), "invocation id"), region: region(node) };
}

function addPairInOneMillisecond(gru: FunctionsNode, fra: FunctionsNode, project: Project, like: Call): string[] {
  const at = Date.now() - 60_000;
  const start = new Date(at).toISOString().slice(0, -1);
  let detail: JsonObject | undefined;
  return [gru, fra].map((node, index) => {
    const db = new DatabaseSync(path.join(node.dataDir, "_functions_history.db"), { timeout: 5_000 });
    try {
      detail ??= JSON.parse(str(db.prepare("SELECT detail FROM invocations WHERE id = ?").get(like.id)?.["detail"], "detail")) as JsonObject;
      const free = ["0", "1", "2"].filter((letter) => letter !== like.id[21]);
      const id = `${like.id.slice(0, 21)}${free[index]}${like.id.slice(22)}`;
      db.prepare("INSERT INTO invocations (id, project_id, function, handler, version_number, environment, trigger, status, started_ms, retain_until_ms, detail) VALUES (?, ?, 'say', 'say', 1, 'production', 'call', 'ok', ?, ?, ?)")
        .run(id, project.tenant.projectId, at, at + 3_600_000, JSON.stringify({ ...detail, id, startedAt: `${start}${index === 0 ? "9" : "1"}+00:00` }));
      return id;
    } finally {
      db.close();
    }
  });
}

async function timed<T>(what: string, work: () => Promise<T>, limitMs = answerLimitMs): Promise<T> {
  const started = Date.now();
  const value = await work();
  ok(Date.now() - started < limitMs, `${what} took ${Date.now() - started} ms`);
  return value;
}

export async function functionsHistorySteps(step: Step, gru: FunctionsNode, fra: FunctionsNode, project: Project, other: Project): Promise<void> {
  const nodes = [gru, fra] as const;
  const token = project.tenant.userToken;
  const base = `${project.path}/functions/say`;
  const single = (node: FunctionsNode, id: string) => node.http.get(`${base}/invocations/${id}`, { token });
  const calls: Call[] = [];

  await step("functions history: every region shows every call once, newest first, with its details, pages and filters", async () => {
    for (const [index, node] of [gru, fra, gru, fra, fra].entries()) calls.push(await say(node, project, `call ${index}`, index === 3));
    const newest = ids(calls.map((call) => ({ id: call.id }))).reverse();
    for (const node of nodes) {
      await until(`all calls in the history of ${region(node)}`, 15_000, async () => ((await list(node, project, "say")).items.length >= calls.length ? true : undefined));
      const page = await list(node, project, "say");
      equal([ids(page.items), page.missing], [newest, []], `the history in ${region(node)}`);
      equal(ids((await list(node, project, "say", "status=failed")).items), [calls[3]!.id], `the failed call in ${region(node)}`);
      const third = str(page.items[2]!["startedAt"], "startedAt");
      equal(ids((await list(node, project, "say", `from=${encodeURIComponent(third)}`)).items), newest.slice(0, 3), `the calls since the third in ${region(node)}`);
      for (const [index, call] of calls.entries()) {
        const detail = expectJson(await single(node, call.id), 200, `the call of ${call.region} in ${region(node)}`);
        equal(arr(detail["logs"], "logs").map((line) => obj(line, "line")["message"]), [`said call ${index}`], `its log in ${region(node)}`);
      }
      equal((await single(node, `${newest[0]!.slice(0, 20)}ZZ${newest[0]!.slice(22)}`)).status, 404, `a call that never was in ${region(node)}`);
    }
    const [second, first] = addPairInOneMillisecond(gru, fra, project, calls[0]!).reverse();
    for (const node of nodes) {
      for (const limit of [1, 2, 3]) equal(await walk(node, project, "say", limit), [...newest, second, first], `pages of ${limit} in ${region(node)}, with two calls in one millisecond`);
    }
  });

  await step("functions history: a function whose database is in one region has the same history in the other", async () => {
    const [here, there] = [await list(gru, project, "notes"), await list(fra, project, "notes")];
    ok(here.items.length >= 3, `the calls of notes in gru: ${here.items.length}`);
    equal([ids(there.items), there.missing], [ids(here.items), []], "the calls of notes in fra");
  });

  await step("functions history: metrics and issues count the calls of every region", async () => {
    for (const node of nodes) {
      const metrics = expectJson(await node.http.get(`${base}/metrics?range=1h`, { token }), 200, "metrics");
      const totals = obj(metrics["totals"], "totals");
      equal([totals["invocations"], totals["errors"], metrics["missingRegions"]], [calls.length, 1, []], `metrics in ${region(node)}`);
      const issues = expectJson(await node.http.get(`${base}/issues`, { token }), 200, "issues");
      equal(arr(issues["items"], "items").map((issue) => obj(issue, "issue")["count"]), [1], `issues in ${region(node)}`);
    }
  });

  const summary = async (node: FunctionsNode): Promise<JsonObject> => {
    const listed = expectJson(await node.http.get(`${project.path}/functions`, { token }), 200, "functions");
    const row = arr(listed["items"], "items").map((item) => obj(item, "item")).find((item) => item["name"] === "say");
    return { invocations: row?.["invocations24h"], errors: row?.["errors24h"], missing: listed["missingRegions"] };
  };
  const handler = async (node: FunctionsNode, environment: string): Promise<unknown[]> => {
    const detail = expectJson(await node.http.get(base, { token }), 200, "the function");
    const state = arr(detail["environments"], "environments").map((item) => obj(item, "environment")).find((item) => item["environment"] === environment);
    const [say] = arr(state?.["handlers"], "handlers").map((item) => obj(item, "handler"));
    return [Date.parse(String(say?.["lastRunAt"])), say?.["lastStatus"]];
  };
  const startOf = async (node: FunctionsNode, id: string): Promise<number> => Date.parse(str(obj((await single(node, id)).body, "call")["startedAt"], "startedAt"));

  await step("functions history: the list and the function count 24 hours and know the last run from every region", async () => {
    for (const node of nodes) {
      equal(await summary(node), { invocations: calls.length, errors: 1, missing: [] }, `the list in ${region(node)}`);
      const detail = expectJson(await node.http.get(base, { token }), 200, "the function");
      equal([detail["invocations24h"], detail["errors24h"], detail["health"], detail["missingRegions"]], [calls.length, 1, "healthy", []], `the function in ${region(node)}`);
      equal(await handler(node, "production"), [await startOf(node, calls.at(-1)!.id), "ok"], `the last run in ${region(node)}`);
    }
  });

  await step("functions history: nobody sees calls of another project, and a server answers another server only with the peer secret", async () => {
    const mine = ids((await list(fra, project, "notes")).items);
    const theirs = ids((await list(fra, other, "notes")).items);
    ok(theirs.length > 0 && theirs.every((id) => !mine.includes(id)), "each project sees only its own calls");
    const body = { op: "list", projectId: project.tenant.projectId, function: "say", limit: 10 };
    for (const node of nodes) {
      for (const query of ["invocations", `invocations/${calls[0]!.id}`, "metrics", "issues", "logs/stream"]) {
        ok([403, 404].includes((await node.http.get(`${base}/${query}`, { token: other.tenant.userToken })).status), `${query} of another project in ${region(node)}`);
      }
      equal((await node.http.get(`${other.path}/functions/notes/invocations/${calls[0]!.id}`, { token: other.tenant.userToken })).status, 404, "a call of another project under the own project");
      equal((await node.internal.post("/internal/functions/history", body)).status, 401, "without the peer secret");
      equal((await node.internal.post("/internal/functions/history", body, { headers: { "x-terrascale-peer-secret": "wrong" } })).status, 401, "with a wrong peer secret");
    }
  });

  await step("functions history: a region that does not answer is named, the rest is shown soon, and everything is back when it answers", async () => {
    const stream = await openStream(fra.http, project.tenant.projectId, "say", token);
    const pid = gru.node.pid;
    ok(pid !== undefined, "gru runs");
    try {
      const live = await say(gru, project, "live from gru");
      calls.push(live);
      await until("the line of gru in the log of fra", 15_000, async () => (stream.seen("said live from gru") ? true : undefined));
      process.kill(pid!, "SIGSTOP");
      try {
        const page = await timed("the history", () => list(fra, project, "say"));
        equal(page.missing, ["gru"], "the history names gru");
        const inFra = calls.filter((call) => call.region === "fra").map((call) => call.id).reverse();
        equal(ids(page.items).slice(0, inFra.length), inFra, "the history shows the calls of fra");
        equal((await timed("a call of fra", () => single(fra, inFra[0]!))).status, 200, "a call of fra");
        const away = await timed("a call of gru", () => single(fra, live.id));
        equal([away.status, (away.body as JsonObject)["code"]], [503, "region_unavailable"], "a call of gru");
        ok(away.text.includes("gru"), `the answer names gru: ${away.text}`);
        const metrics = expectJson(await timed("metrics", () => fra.http.get(`${base}/metrics?range=1h`, { token })), 200, "metrics");
        equal([metrics["missingRegions"], num(obj(metrics["totals"], "totals")["invocations"], "invocations")], [["gru"], inFra.length], "the metrics name gru");
        equal(expectJson(await timed("issues", () => fra.http.get(`${base}/issues`, { token })), 200, "issues")["missingRegions"], ["gru"], "the issues name gru");
        const detail = expectJson(await timed("the function", () => fra.http.get(base, { token })), 200, "the function");
        equal([detail["missingRegions"], detail["invocations24h"]], [["gru"], inFra.length], "the function names gru");
        equal(await timed("the list", () => summary(fra)), { invocations: inFra.length, errors: 1, missing: ["gru"] }, "the list names gru");
        for (const page of ["", "&fn=say"]) {
          const html = (await timed("the console", () => fra.http.get(`/app/functions?projectId=${project.tenant.projectId}${page}`, { headers: { cookie: `ts_session=${token}` } }), pageLimitMs)).text;
          ok(html.includes('id="function-missing-regions"') && html.includes("Health unknown") && !html.includes('ts-status-pill-label">Healthy'), `the console page ${page} does not call half the numbers healthy`);
        }
        const consolePage = `/app/functions?projectId=${project.tenant.projectId}&fn=say&view=invocations&inv=${live.id}`;
        const shown = await timed("the console page of a call of gru", () => fra.http.get(consolePage, { headers: { cookie: `ts_session=${token}` } }), pageLimitMs);
        ok(shown.text.includes('id="function-missing-regions"') && shown.text.includes('id="invocation-error"') && shown.text.includes(`invocation-${inFra[0]!}`), "the console page names gru and still lists the calls of fra");
        await until("the log to name gru", 10_000, async () => (stream.seen('{"regions":["gru"]}') ? true : undefined));
      } finally {
        process.kill(pid!, "SIGCONT");
      }
      await until("gru to be back in the history", 30_000, async () => ((await list(fra, project, "say")).missing.length === 0 ? true : undefined));
      equal(ids((await list(fra, project, "say")).items), ids((await list(gru, project, "say")).items), "both regions show the same calls again");
      await say(gru, project, "after the break");
      await until("the next line of gru in the log of fra", 15_000, async () => (stream.seen("said after the break") && stream.seen('{"regions":[]}') ? true : undefined));
    } finally {
      stream.close();
    }
  });

  await step("functions history: metrics, last run and the numbers of the list keep environments apart", async () => {
    const version = str(obj(expectJson(await gru.http.get(`${base}/environments/production`, { token }), 200, "production")["active"], "active")["id"], "version");
    const count = async (node: FunctionsNode, query: string): Promise<unknown> => obj(expectJson(await node.http.get(`${base}/metrics?range=1h${query}`, { token }), 200, "metrics")["totals"], "totals")["invocations"];
    const before = num(await count(gru, ""), "invocations");
    await upgradeToPro(gru.http, str(expectJson(await gru.http.get("/auth/me", { token }), 200, "me")["id"], "user id"));
    expectJson(await gru.http.post(`${project.path}/function-environments`, { name: "staging" }, { token }), 201, "create staging");
    await activate(gru.http, token, project.tenant.projectId, "say", version, "staging");
    const inStaging = { "x-terrascale-environment": "staging" };
    const answer = await until("staging to run in fra", 30_000, async () => {
      const tried = await call(fra.http, token, project.tenant.projectId, "say", "say", { text: "staging" }, inStaging);
      return tried.status === 200 ? tried : undefined;
    });
    const id = str(answer.headers.get("x-terrascale-invocation"), "invocation id");
    await until("the staging call in the numbers", 15_000, async () => ((await count(gru, "")) === before + 1 ? true : undefined));
    for (const node of nodes) {
      equal([await count(node, "&environment=staging"), await count(node, "&environment=production")], [1, before], `metrics by environment in ${region(node)}`);
      equal(await handler(node, "staging"), [await startOf(node, id), "ok"], `the last run in staging in ${region(node)}`);
      equal((await summary(node))["invocations"], before, `the list counts production in ${region(node)}`);
    }
  });
}
