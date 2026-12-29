import fs from "node:fs";
import path from "node:path";
import { randomUUID } from "node:crypto";
import { DatabaseSync } from "node:sqlite";
import { arr, equal, num, obj, ok, str, type JsonObject } from "../assert.ts";
import { ClusterNode } from "../cluster.ts";
import type { Context } from "../context.ts";
import { expectJson, expectStatus, type HttpResponse } from "../http.ts";
import type { Step } from "../runner.ts";
import { createKey, createTenant, type Tenant } from "../tenant.ts";
import { functionsHistorySteps, sayCode } from "./functions-history.ts";
import { activate, allowFunctions, call, callWhenAdmitted, manifest, settled, signInByMail, startFunctionsPair, until, uploadModule, type FunctionsNode, type FunctionsPair } from "../functions.ts";
import { resolveServerBinary, resolveDotnetRoot } from "../server.ts";

const code = `export async function add(ctx, args) {
  await ctx.db.insert("main", "notes", { text: args.text });
  if (args.ms) await new Promise((resolve) => setTimeout(resolve, args.ms));
  return (await ctx.db.query("main", "notes", {})).length;
}
export async function count(ctx) {
  return (await ctx.db.query("main", "notes", {})).length;
}
`;

export type Project = { readonly tenant: Tenant; readonly path: string };

const problem = (answer: HttpResponse): unknown => (answer.body as JsonObject | undefined)?.["code"];

async function startRegions(name: string, previous?: string): Promise<FunctionsPair> {
  return startFunctionsPair(name, { TS_FUNCTIONS_TEST_ENGINE: "0" }, [{ region: "gru", binary: previous }, { region: "fra" }]);
}

async function deploy(gru: FunctionsNode, fra: FunctionsNode, project: Project, fn: string, grants: readonly JsonObject[], handlers: readonly string[] = ["add", "count"], source = code): Promise<string> {
  const token = project.tenant.userToken;
  expectJson(await gru.http.post(`${project.path}/functions`, { name: fn, language: "javascript" }, { token }), 201, `create ${fn}`);
  const version = str(expectJson(await uploadModule(gru.http, token, project.tenant.projectId, fn, manifest(handlers), source), 201, `upload ${fn}`)["id"], "version id");
  const checked = await until(`${fn} to be checked`, 60_000, async () => {
    const found = expectJson(await gru.http.get(`${project.path}/functions/${fn}/versions/${version}`, { token }), 200, "version");
    return found["state"] === "preparing" ? undefined : found;
  });
  equal(checked["state"], "ready", `${fn} is ready: ${JSON.stringify(checked["diagnostics"])}`);
  expectJson(await gru.http.send("PATCH", `${project.path}/functions/${fn}`, { token, json: { grants } }), 200, `grants of ${fn}`);
  await activate(gru.http, token, project.tenant.projectId, fn, version);
  await until(`${fn} to reach the other region`, 30_000, async () => {
    const state = await fra.http.get(`${project.path}/functions/${fn}/environments/production`, { token });
    return state.status === 200 && JSON.stringify(state.body).includes(version) ? true : undefined;
  });
  return version;
}

async function createProject(gru: FunctionsNode, fra: FunctionsNode, ownerToken: string, prefix: string): Promise<Project> {
  const tenant = await createTenant(gru.http, prefix, "main");
  await allowFunctions(gru.http, ownerToken, str(expectJson(await gru.http.get("/auth/me", { token: tenant.userToken }), 200, "me")["id"], "user id"));
  const project = { tenant, path: `/projects/${tenant.projectId}` };
  expectJson(await gru.http.post(`${project.path}/databases/main/collections`, { name: "notes", mode: "Schemaless" }, { token: tenant.userToken }), 201, "create notes");
  equal(expectJson(await gru.http.get(`${project.path}/databases/main`, { token: tenant.userToken }), 200, "main")["regions"], ["gru"], "main is only in gru");
  await deploy(gru, fra, project, "notes", [{ kind: "database", name: "main", access: "write" }]);
  return project;
}

const platformOwner = async (node: FunctionsNode): Promise<string> => (await signInByMail(node.http, node.mailDir, node.ownerEmail)).token;

async function notes(node: FunctionsNode, project: Project): Promise<number> {
  return arr(expectJson(await node.http.get(`${project.path}/databases/main/collections/notes/documents?limit=500`, { token: project.tenant.userToken }), 200, "notes")["items"], "items").length;
}

async function callsFromTheOtherRegion(gru: FunctionsNode, fra: FunctionsNode, project: Project): Promise<void> {
  const { tenant } = project;
  const caller = (await createKey(gru.http, tenant, "caller", ["functions:invoke"])).secret;
  const reader = (await createKey(gru.http, tenant, "reader", ["db:read"])).secret;
  await until("the keys to reach the other region", 30_000, async () => ((await fra.http.get(`${project.path}/databases/main`, { token: reader })).status === 200 ? true : undefined));
  equal((await callWhenAdmitted(gru.http, caller, tenant.projectId, "notes", "add", { text: "first" })).body, 1, "a call in the region of the database");
  const before = await settled(gru.http, tenant);

  const read = await callWhenAdmitted(fra.http, caller, tenant.projectId, "notes", "count", {});
  equal([read.status, read.body], [200, 1], `a read from the other region sees the document: ${read.text}`);
  const headers = { "Idempotency-Key": `region-${randomUUID()}` };
  const written = await call(fra.http, caller, tenant.projectId, "notes", "add", { text: "second" }, headers);
  equal([written.status, written.body], [200, 2], `a write from the other region: ${written.text}`);
  for (const node of [fra, gru]) {
    const repeat = await call(node.http, caller, tenant.projectId, "notes", "add", { text: "second" }, headers);
    equal([repeat.status, repeat.body, repeat.headers.get("idempotent-replayed")], [200, 2, "true"], `the repeat on ${node.node.spec.region}: ${repeat.text}`);
  }
  const cpu = await Promise.all([read, written].map(async (answer) => {
    const id = str(answer.headers.get("x-terrascale-invocation"), "invocation id");
    return until("the call in the history of gru", 15_000, async () => {
      const found = await gru.http.get(`${project.path}/functions/notes/invocations/${id}`, { token: tenant.userToken });
      return found.status === 200 ? num(obj(found.body, "invocation")["cpuMs"], "cpuMs") : undefined;
    });
  }));
  const units = cpu.reduce((sum, ms) => sum + Math.max(1, Math.ceil(ms / 100)), 0);
  const billed = await settled(gru.http, tenant, before + units + 3).catch((error: unknown) => { throw new Error(`${String(error)}; before ${before}, CPU of the two calls ${cpu.join(" and ")} ms`); });
  equal(billed - before, units + 3, "two calls by their CPU, and their two reads and one write, are counted once");

  const tested = expectJson(await fra.http.post(`${project.path}/functions/notes/handlers/add/test`, { event: { text: "dry" } }, { token: caller }), 200, "dry run from the other region");
  equal([obj(tested["invocation"], "invocation")["output"], tested["rolledBack"]], [2, true], `the dry run reads both documents and keeps nothing: ${JSON.stringify(tested)}`);
  equal(await notes(gru, project), 2, "two documents are stored");
  equal((await call(fra.http, reader, tenant.projectId, "notes", "count", {})).status, 403, "a key that may not call is refused in the other region");
}

function count(file: string, sql: string, projectId: string): number {
  const db = new DatabaseSync(file, { readOnly: true });
  try {
    return Number(db.prepare(sql).get(projectId)?.["n"]);
  } finally {
    db.close();
  }
}

const historyFile = (node: FunctionsNode): string => path.join(node.dataDir, "_functions_history.db");

const history = (node: FunctionsNode, projectId: string): number => count(historyFile(node), "SELECT COUNT(*) AS n FROM invocations WHERE project_id = ?", projectId);

function records(node: FunctionsNode, projectId: string): number {
  return ["functions", "versions", "environments", "deployments", "activations", "secrets", "idempotency"]
    .reduce((sum, name) => sum + count(path.join(node.dataDir, "dbs", "_system.db"), `SELECT COUNT(*) AS n FROM col_fn_${name} WHERE f_project_id = ?`, projectId), 0);
}

function codeFiles(node: FunctionsNode, projectId: string): number {
  return fs.readdirSync(node.dataDir, { recursive: true, withFileTypes: true }).filter((entry) => entry.isFile() && path.join(entry.parentPath, entry.name).includes(projectId) && !entry.name.includes(".db")).length;
}

async function gone(nodes: readonly FunctionsNode[], projectId: string): Promise<void> {
  let left = "";
  await until("the project to leave nothing behind", 90_000, async () => {
    left = nodes.map((node) => `${node.node.spec.region}: ${records(node, projectId)} records, ${codeFiles(node, projectId)} files`).join("; ");
    return nodes.every((node) => records(node, projectId) === 0 && codeFiles(node, projectId) === 0) ? true : undefined;
  }).catch((error: unknown) => { throw new Error(`${String(error)} (${left})`); });
}

async function withLogs(pair: FunctionsPair, body: () => Promise<void>): Promise<void> {
  try {
    await body();
  } catch (error) {
    console.log(`  --- ${error instanceof Error ? error.stack : String(error)}`);
    for (const { node } of pair.nodes) console.log(`  --- log of ${node.spec.region} ---\n${node.logs.dump()}`);
    throw error;
  }
}

export async function functionsRegionsPhase(_ctx: Context, runStep: Step): Promise<void> {
  const pair = await startRegions("functions-regions");
  try {
    const [gru, fra] = pair.nodes;
    const step: Step = (name, body) => runStep(name, () => withLogs(pair, body));
    const token = (project: Project): string => project.tenant.userToken;
    let ownerToken = "";
    let project: Project | undefined;
    let earlier: Project | undefined;
    await step("functions regions: a call, a repeat and a dry run in a region without the database run where it is, and are counted once", async () => {
      ownerToken = await platformOwner(gru);
      project = await createProject(gru, fra, ownerToken, "fnregion");
      await callsFromTheOtherRegion(gru, fra, project);
    });
    if (project === undefined) return;
    const kept = project;
    await step("functions regions: a second project with a function of the same name, and a function without a database", async () => {
      earlier = await createProject(gru, fra, ownerToken, "fnearlier");
      equal((await callWhenAdmitted(gru.http, token(earlier), earlier.tenant.projectId, "notes", "count", {})).status, 200, "a call in the second project");
      await deploy(gru, fra, kept, "say", [], ["say"], sayCode);
    });
    if (earlier === undefined) return;
    await functionsHistorySteps(step, gru, fra, kept, earlier);

    await step("functions regions: a function whose databases share no region is refused before it starts", async () => {
      expectJson(await gru.http.post(`${kept.path}/databases`, { name: "far", regions: ["fra"] }, { token: token(kept) }), 201, "a database in fra");
      await deploy(gru, fra, kept, "apart", [{ kind: "database", name: "main", access: "write" }, { kind: "database", name: "far", access: "read" }]);
      const before = await notes(gru, kept);
      for (const node of pair.nodes) {
        for (const [what, answer] of [
          ["call", await call(node.http, token(kept), kept.tenant.projectId, "apart", "add", { text: "never" })],
          ["test", await node.http.post(`${kept.path}/functions/apart/handlers/add/test`, { dryRun: false }, { token: token(kept) })],
        ] as const) {
          equal([answer.status, problem(answer)], [409, "function_databases_apart"], `${what} on ${node.node.spec.region}: ${answer.text}`);
          ok(answer.text.includes("main (gru)") && answer.text.includes("far (fra)"), `the answer names the databases: ${answer.text}`);
        }
      }
      equal(await notes(gru, kept), before, "nothing was written");
    });

    await step("functions regions: a server lost during a call that was sent on answers outcome unknown, and without a server in the region nothing runs", async () => {
      const ran = earlier!.tenant;
      await until("the call history of the earlier project", 15_000, async () => (history(gru, ran.projectId) > 0 ? true : undefined));
      const before = await notes(gru, kept);
      let early: HttpResponse | undefined;
      const send = (): Promise<HttpResponse> => call(fra.http, token(kept), kept.tenant.projectId, "notes", "add", { text: "lost", ms: 8_000 }).then((answer) => (early = answer));
      let lost = send();
      await until("the write to land", 30_000, async () => {
        if ((await notes(gru, kept)) === before + 1) return true;
        if (early !== undefined && problem(early) === "functions_busy") {
          console.log("    the server was full, the call is sent again");
          early = undefined;
          lost = send();
        }
        return undefined;
      }).catch((error: unknown) => { throw new Error(`${String(error)}; the call answered ${early === undefined ? "nothing" : `${early.status} ${early.text}`}`); });
      await gru.node.kill();
      const unknown = await lost;
      equal([unknown.status, problem(unknown)], [502, "function_outcome_unknown"], `the call that was sent on: ${unknown.text}`);
      const refused = await call(fra.http, token(kept), kept.tenant.projectId, "notes", "count", {});
      equal([refused.status, problem(refused)], [503, "region_unavailable"], `no server in gru: ${refused.text}`);
    });

    await step("functions regions: a deleted project leaves no functions behind, also one deleted while functions were off, and other projects keep theirs", async () => {
      ok(earlier !== undefined, "the earlier project exists");
      const past = earlier!;
      const { TS_FUNCTIONS: _on, ...without } = gru.node.spec.env;
      const off = new ClusterNode(resolveServerBinary(), resolveDotnetRoot(), { ...gru.node.spec, env: without });
      off.start();
      try {
        await off.waitReady(60_000);
        expectStatus(await gru.http.delete(past.path, { token: token(past) }), 200, "delete a project while functions are off");
        await gone(pair.nodes, past.tenant.projectId);
      } finally {
        await off.stop();
      }
      ok(history(gru, past.tenant.projectId) > 0 && history(gru, kept.tenant.projectId) > 0, "both projects still have call history");
      const unknown = "00000000000000000000000002";
      const db = new DatabaseSync(historyFile(gru));
      try {
        db.prepare("INSERT INTO call_counts SELECT ?, function, minute_ms, environment, handler, version_number, trigger, invocations, errors, cpu_ms, hist FROM call_counts WHERE project_id = ?").run(unknown, kept.tenant.projectId);
      } finally {
        db.close();
      }
      gru.node.start();
      await gru.node.waitReady(60_000);
      await until("the call history of the deleted project to go", 30_000, async () => (history(gru, past.tenant.projectId) === 0 ? true : undefined));
      ok(history(gru, kept.tenant.projectId) > 0, "the project that exists keeps its call history");
      ok(count(historyFile(gru), "SELECT COUNT(*) AS n FROM call_counts WHERE project_id = ?", unknown) > 0, "a project that is only missing, without a delete mark, keeps its call history");

      await until("functions to run again", 60_000, async () => ((await call(fra.http, token(kept), kept.tenant.projectId, "notes", "count", {})).status === 200 ? true : undefined));
      const stored = records(gru, kept.tenant.projectId);
      ok(stored >= 6 && codeFiles(gru, kept.tenant.projectId) > 0, `the project that still exists keeps its functions: ${stored} records`);
      expectStatus(await gru.http.delete(kept.path, { token: token(kept) }), 200, "delete the project");
      await gone(pair.nodes, kept.tenant.projectId);
      await until("its call history to go", 15_000, async () => (history(gru, kept.tenant.projectId) === 0 ? true : undefined));
    });
  } finally {
    await pair.stop();
  }

  const previous = process.env["TS_PREVIOUS_SERVER_BIN"];
  if (previous !== undefined && previous.length > 0) {
    await runStep("functions regions: this build sends calls on to a server that still runs the build before it", async () => {
      const mixed = await startRegions("functions-mixed", previous);
      try {
        const [gru, fra] = mixed.nodes;
        await withLogs(mixed, async () => callsFromTheOtherRegion(gru, fra, await createProject(gru, fra, await platformOwner(gru), "fnmixed")));
      } finally {
        await mixed.stop();
      }
    });
  }
}
