import { randomUUID } from "node:crypto";
import { arr, equal, field, num, obj, ok, str, type JsonObject } from "../assert.ts";
import type { Context } from "../context.ts";
import { expectJson, expectStatus, type HttpClient, type HttpResponse } from "../http.ts";
import { linkToken, waitForMail } from "../mail.ts";
import type { Step } from "../runner.ts";
import { functionsHiddenSteps } from "./functions-hidden.ts";
import { createKey, createTenant, type Tenant } from "../tenant.ts";
import {
  activate, allowFunctions, call, deployReady, manifest, roundTripHandlers, settled, signInByMail, startFunctionsNode, until, uploadVersion, type FunctionsNode,
} from "../functions.ts";

const platformProjectId = "00000000000000000000000001";
const functionScopes = ["functions:read", "functions:invoke", "functions:deploy", "functions:logs", "functions:secrets", "functions:manage"] as const;
const legacyScopes = [
  "db:read", "db:write", "db:admin", "backups:manage", "apps:read", "apps:invoke", "apps:deploy", "apps:logs", "files:read", "files:write",
  "files:admin", "live:subscribe", "webhooks:manage", "tenancy:manage", "metrics:read", "audit:read", "auth:users:read", "auth:users:write",
  "auth:clients:manage", "auth:pools:manage", "auth:sign-in",
] as const;

type Role = "viewer" | "member" | "admin";
type Route = { readonly method: string; readonly path: string; readonly role: Role; readonly scope: string | null; readonly json?: unknown };

const code = (response: HttpResponse): unknown => (response.body as JsonObject | undefined)?.["code"];

async function probe(httpClient: HttpClient, route: Route, projectId: string, token: string): Promise<number> {
  const controller = new AbortController();
  const response = await fetch(`${httpClient.baseUrl}/projects/${projectId}${route.path}`, {
    method: route.method,
    headers: { authorization: `Bearer ${token}`, ...(route.json === undefined ? {} : { "content-type": "application/json" }) },
    ...(route.json === undefined ? {} : { body: JSON.stringify(route.json) }),
    signal: controller.signal,
  });
  controller.abort();
  return response.status;
}

async function storedKey(httpClient: HttpClient, tenant: Tenant, name: string, scopes: readonly string[]): Promise<{ id: string; secret: string; scopes: readonly unknown[] }> {
  const body = expectJson(await httpClient.post(`/projects/${tenant.projectId}/keys`, { name, scopes }, { token: tenant.userToken }), 201, `POST key ${name}`);
  return { id: str(field(body, "key.id", name), `${name}.id`), secret: str(body["secret"], `${name}.secret`), scopes: arr(field(body, "key.scopes", name), `${name}.scopes`) };
}

async function userId(httpClient: HttpClient, token: string): Promise<string> {
  return str(expectJson(await httpClient.get("/auth/me", { token }), 200, "GET /auth/me")["id"], "user id");
}

async function verifyEmail(node: FunctionsNode, tenant: Tenant): Promise<void> {
  const verify = linkToken(await waitForMail(node.mailDir, tenant.email, "Verify", new Set(), 10_000), "/verify-email");
  expectJson(await node.http.post("/auth/verify-email", { token: verify }, { token: tenant.userToken }), 200, `verify ${tenant.email}`);
}

async function join(node: FunctionsNode, owner: Tenant, role: Role): Promise<string> {
  const email = `fn-${role}-${randomUUID().slice(0, 8)}@example.com`;
  const registered = expectJson(await node.http.post("/auth/register", { email, password: "correct-horse-battery-staple", name: role }), 201, `register ${role}`);
  const token = str(registered["token"], `${role} token`);
  const invite = expectJson(await node.http.post(`/projects/${owner.projectId}/members/invite`, { email, role }, { token: owner.userToken }), 201, `invite ${role}`);
  expectJson(await node.http.post("/projects/invites/accept", { token: str(invite["token"], "invite token") }, { token }), 200, `${role} accepts`);
  return token;
}

export async function openStream(httpClient: HttpClient, projectId: string, fn: string, token: string): Promise<{ readonly seen: (text: string) => boolean; readonly ended: Promise<void>; readonly close: () => void }> {
  const controller = new AbortController();
  const response = await fetch(`${httpClient.baseUrl}/projects/${projectId}/functions/${fn}/logs/stream`, { headers: { authorization: `Bearer ${token}`, accept: "text/event-stream" }, signal: controller.signal });
  equal(response.status, 200, "the log stream opens");
  const reader = response.body?.getReader();
  ok(reader !== undefined, "the log stream has a body");
  const decoder = new TextDecoder();
  let text = "";
  const ended = (async () => {
    for (;;) {
      const chunk = await reader!.read().catch(() => ({ done: true, value: undefined }));
      if (chunk.done) return;
      text += decoder.decode(chunk.value, { stream: true });
    }
  })();
  return { seen: (needle) => text.includes(needle), ended, close: () => controller.abort() };
}

function routes(fn: string, version: string, keyId: string): Route[] {
  const f = `/functions/${fn}`;
  return [
    { method: "GET", path: "/functions", role: "viewer", scope: "functions:read" },
    { method: "POST", path: "/functions", role: "admin", scope: "functions:deploy", json: {} },
    { method: "GET", path: f, role: "viewer", scope: "functions:read" },
    { method: "PATCH", path: "/functions/ghost", role: "admin", scope: "functions:manage", json: {} },
    { method: "DELETE", path: "/functions/ghost", role: "admin", scope: "functions:manage" },
    { method: "POST", path: "/functions/ghost/restore", role: "admin", scope: "functions:manage" },
    { method: "GET", path: `${f}/versions`, role: "viewer", scope: "functions:read" },
    { method: "POST", path: "/functions/ghost/versions", role: "admin", scope: "functions:deploy", json: {} },
    { method: "GET", path: `${f}/versions/${version}`, role: "viewer", scope: "functions:read" },
    { method: "GET", path: `${f}/versions/${version}/source`, role: "viewer", scope: "functions:read" },
    { method: "GET", path: `${f}/environments/production`, role: "viewer", scope: "functions:read" },
    { method: "POST", path: "/functions/ghost/environments/production/activate", role: "admin", scope: "functions:deploy", json: {} },
    { method: "PATCH", path: "/functions/ghost/environments/production", role: "admin", scope: "functions:deploy", json: {} },
    { method: "POST", path: `${f}/handlers/whoami/call`, role: "member", scope: "functions:invoke", json: {} },
    { method: "POST", path: `${f}/handlers/whoami/test`, role: "member", scope: "functions:invoke", json: {} },
    { method: "GET", path: `${f}/invocations`, role: "member", scope: "functions:logs" },
    { method: "GET", path: `${f}/invocations/inv_missing`, role: "member", scope: "functions:logs" },
    { method: "GET", path: `${f}/logs/stream`, role: "member", scope: "functions:logs" },
    { method: "GET", path: `${f}/metrics`, role: "viewer", scope: "functions:read" },
    { method: "GET", path: `${f}/issues`, role: "member", scope: "functions:logs" },
    { method: "GET", path: "/function-environments", role: "viewer", scope: "functions:read" },
    { method: "POST", path: "/function-environments", role: "admin", scope: "functions:manage", json: {} },
    { method: "PATCH", path: "/function-environments/ghost", role: "admin", scope: "functions:manage", json: {} },
    { method: "DELETE", path: "/function-environments/ghost", role: "admin", scope: "functions:manage" },
    { method: "GET", path: "/function-secrets", role: "admin", scope: "functions:secrets" },
    { method: "PUT", path: "/function-secrets/ghost/PROBE", role: "admin", scope: "functions:secrets", json: {} },
    { method: "DELETE", path: "/function-secrets/ghost/PROBE", role: "admin", scope: "functions:secrets" },
    { method: "POST", path: `/keys/${keyId}/functions-access`, role: "admin", scope: null },
  ];
}

export async function functionsApiPhase(ctx: Context, step: Step): Promise<void> {
  let node: FunctionsNode | undefined;
  try {
    node = await startFunctionsNode("functions-api", { TS_FUNCTIONS_EGRESS_TEST_HOSTS: "rebind.test=127.0.0.1" });
    const fnNode = node;
    const http = fnNode.http;
    const owner = await signInByMail(http, fnNode.mailDir, fnNode.ownerEmail);
    const unverified = await createTenant(http, "fnteam", "main", true);
    await verifyEmail(fnNode, unverified);
    const team: Tenant = { ...unverified, key: (await createKey(http, unverified, "fnteam-verified-key")).secret };
    const free = await createTenant(http, "fnfree", "main");
    const p = `/projects/${team.projectId}`;
    const fn = "orders";
    let v1 = { id: "", number: 0 };
    let v2 = { id: "", number: 0 };

    await step("functions api: functions default to on when nothing is stored, and switching the gate off hides them while the platform owner keeps access", async () => {
      equal(arr(expectJson(await http.get(`${p}/functions`, { token: team.userToken }), 200, "list with default gate on")["items"], "items"), [], "functions are on by default when nothing is stored");
      expectStatus(await http.send("PUT", `/projects/${platformProjectId}/auth/features/functions`, { token: owner.token, json: { enabled: false } }), 204, "turn functions off globally");
      equal((await http.get(`${p}/functions`, { token: team.userToken })).status, 404, "functions are hidden once the owner disables them");
      equal((await http.get(`${p}/functions`, { token: team.key })).status, 404, "an API key sees the same 404");
      expectJson(await http.get(`/projects/${platformProjectId}/functions`, { token: owner.token }), 200, "the platform owner reaches functions without the feature");
      await allowFunctions(http, owner.token, team);
      await allowFunctions(http, owner.token, free);
      equal(arr(expectJson(await http.get(`${p}/functions`, { token: team.userToken }), 200, "list after enabling")["items"], "items"), [], "no functions yet");
    });

    await functionsHiddenSteps(step, ctx.http, fnNode, owner.token, team, routes("orders", "ver_missing", "key_missing"));

    await step("functions api: a version is ready only after its check, and a mismatched version is rejected and cannot be activated", async () => {
      const created = expectJson(await http.post(`${p}/functions`, { name: fn, language: "javascript", description: "e2e" }, { token: team.userToken }), 201, "create the function");
      equal(created["name"], fn, "created name");
      ok(created["grants"] === undefined || arr(created["grants"], "grants").length === 0, "a new function has no grants");
      const rejected = expectJson(await uploadVersion(http, team.userToken, team.projectId, fn, manifest(["roundTrip"])), 201, "upload a mismatched version");
      const rejectedId = str(rejected["id"], "rejected id");
      const state = await until("the mismatched version to be rejected", 60_000, async () => {
        const version = expectJson(await http.get(`${p}/functions/${fn}/versions/${rejectedId}`, { token: team.userToken }), 200, "version");
        return version["state"] === "rejected" ? version : undefined;
      });
      ok(arr(state["diagnostics"], "diagnostics").some((d) => obj(d, "diagnostic")["code"] === "manifest_mismatch"), "the diagnostics name the mismatch");
      const refused = await http.post(`${p}/functions/${fn}/environments/production/activate`, { version: rejectedId }, { token: team.userToken });
      equal([refused.status, code(refused)], [409, "version_not_ready"], "a rejected version is never activated");
      v1 = await deployReady(http, team.userToken, team.projectId, fn, roundTripHandlers);
      await activate(http, team.userToken, team.projectId, fn, v1.id);
      const answer = await call(http, team.key, team.projectId, fn, "whoami", {});
      equal(answer.status, 200, "whoami runs");
      ok(num(obj(answer.body, "whoami")["pid"], "pid") > 0, "whoami answers the runner pid");
      equal(answer.headers.get("x-terrascale-version"), String(v1.number), "the version header names v1");
      ok((answer.headers.get("x-terrascale-invocation") ?? "").length > 0, "the invocation header is set");
      const usage = await until("function code to show in usage", 15_000, async () => {
        const project = expectJson(await http.get(`${p}/usage`, { token: team.userToken }), 200, "usage");
        return num(project["functionCodeBytes"], "functionCodeBytes") > 0 ? project : undefined;
      });
      equal(usage["bucketsCount"], 0, "the function code bucket is not counted as a bucket");
    });

    await step("functions api: a user error keeps its status, a crash answers 500, and both are in the history", async () => {
      const rejected = await call(http, team.key, team.projectId, fn, "reject", {});
      equal([rejected.status, code(rejected)], [409, "out_of_stock"], "UserError keeps its status and code");
      const failed = await call(http, team.key, team.projectId, fn, "fail", {});
      equal([failed.status, code(failed)], [500, "function_failed"], "a crash answers function_failed");
      const failedId = str(failed.headers.get("x-terrascale-invocation"), "failed invocation");
      const detail = await until("the failed invocation in history", 15_000, async () => {
        const res = await http.get(`${p}/functions/${fn}/invocations/${failedId}`, { token: team.userToken });
        return res.status === 200 ? obj(res.body, "invocation") : undefined;
      });
      equal(detail["status"], "failed", "history records the crash");
      equal(obj(detail["error"], "error")["message"], "failed on purpose", "history keeps the error message");
      const list = expectJson(await http.get(`${p}/functions/${fn}/invocations`, { token: team.userToken }), 200, "invocations");
      ok(arr(list["items"], "items").length >= 3, "the list holds every invocation");
    });

    await step("functions api: a database read needs a grant, and a key cannot grant what it does not hold", async () => {
      const base = `${p}/databases/main`;
      expectJson(await http.post(`${base}/collections`, { name: "notes", mode: "Schemaless" }, { token: team.key }), 201, "create notes");
      expectJson(await http.post(`${base}/collections/notes/documents`, { id: "n1", text: "granted" }, { token: team.key }), 201, "write n1");
      const args = { database: "main", collection: "notes", id: "n1" };
      const denied = obj(obj((await call(http, team.key, team.projectId, fn, "roundTrip", args)).body, "roundTrip")["answer"], "answer");
      equal(denied["kind"], "denied", "without a grant the read is refused");
      const manager = await createKey(http, team, "fn-manager", ["functions:manage"]);
      const escalation = await http.send("PATCH", `${p}/functions/${fn}`, { token: manager.secret, json: { grants: [{ kind: "database", name: "main", access: "write" }] } });
      equal([escalation.status, code(escalation)], [403, "grant_exceeds_caller"], "a key without db:write cannot grant write");
      const reader = await createKey(http, team, "fn-reader-manager", ["db:read", "functions:manage"]);
      expectJson(await http.send("PATCH", `${p}/functions/${fn}`, { token: reader.secret, json: { grants: [{ kind: "database", name: "main", access: "read" }] } }), 200, "grant read");
      const answer = await call(http, team.key, team.projectId, fn, "roundTrip", args);
      const document = obj(obj(answer.body, "roundTrip")["answer"], "answer");
      equal(document["kind"], "document", "with the grant the read answers the document");
      ok(JSON.stringify(document).includes("granted"), "the document is the one written");
      const id = str(answer.headers.get("x-terrascale-invocation"), "invocation");
      const detail = await until("the round trip in history", 15_000, async () => {
        const res = await http.get(`${p}/functions/${fn}/invocations/${id}`, { token: team.userToken });
        return res.status === 200 ? obj(res.body, "invocation") : undefined;
      });
      ok(arr(detail["logs"], "logs").some((line) => obj(line, "line")["message"] === "round trip"), "the log line is in the history");
    });

    await step("functions api: a key that cannot use the project's databases cannot point a function at another one", async () => {
      expectJson(await http.post(`${p}/databases`, { name: "private" }, { token: team.userToken }), 201, "create private");
      expectJson(await http.post(`${p}/databases/private/collections`, { name: "notes", mode: "Schemaless" }, { token: team.key }), 201, "create private notes");
      expectJson(await http.post(`${p}/databases/private/collections/notes/documents`, { id: "n1", text: "kept private" }, { token: team.key }), 201, "write private n1");
      const environment = `${p}/function-environments/production`;
      const mapped = { settings: { databases: { main: "private" } } };
      for (const [name, scopes] of [["fn-map-none", ["functions:invoke", "functions:manage"]], ["fn-map-read", ["db:read", "functions:invoke", "functions:manage"]]] as const) {
        const key = await createKey(http, team, name, scopes);
        const refused = await http.send("PATCH", environment, { token: key.secret, json: mapped });
        equal([refused.status, code(refused)], [403, "grant_exceeds_caller"], `${name} cannot map main to private: ${refused.text}`);
        const answer = await call(http, key.secret, team.projectId, fn, "roundTrip", { database: "main", collection: "notes", id: "n1" });
        ok(!answer.text.includes("kept private"), "the function still reads main");
      }
      const both = await createKey(http, team, "fn-map-both", ["db:read", "db:write", "functions:manage"]);
      expectJson(await http.send("PATCH", environment, { token: both.secret, json: mapped }), 200, "a key with read and write maps main to private");
      const manager = await createKey(http, team, "fn-map-values", ["functions:manage"]);
      expectJson(await http.send("PATCH", environment, { token: manager.secret, json: { settings: { databases: { main: "private" }, values: { MODE: "test" } } } }), 200, "other settings change while the mapping stays the same");
      const back = await http.send("PATCH", environment, { token: manager.secret, json: { settings: { databases: {} } } });
      equal([back.status, code(back)], [403, "grant_exceeds_caller"], "removing a mapping also needs the rights");
      expectJson(await http.send("PATCH", environment, { token: team.userToken, json: { settings: { databases: {}, values: {} } } }), 200, "an Admin removes the mapping");

      const environments = `${p}/function-environments`;
      expectJson(await http.post(environments, { name: "mapped" }, { token: team.userToken }), 201, "create an environment");
      expectJson(await http.send("PATCH", `${environments}/mapped`, { token: team.userToken, json: mapped }), 200, "an Admin maps main to private there");
      const kept = await http.delete(`${environments}/mapped`, { token: manager.secret });
      equal([kept.status, code(kept)], [403, "grant_exceeds_caller"], `deleting an environment removes its mapping: ${kept.text}`);
      expectJson(await http.delete(`${environments}/mapped`, { token: (await createKey(http, team, "fn-map-delete", ["db:read", "db:write", "functions:manage"])).secret }), 200, "a key with read and write deletes it");
      expectJson(await http.post(environments, { name: "plain" }, { token: team.userToken }), 201, "create an environment without a mapping");
      expectJson(await http.delete(`${environments}/plain`, { token: manager.secret }), 200, "without a mapping functions:manage is enough");
    });

    await step("functions api: a key kept out of the project's databases cannot reach them through a function of its own", async () => {
      const created = expectJson(await http.post(`${p}/keys`, { name: "fn-kept-out", scopes: ["db:read", "db:write", ...functionScopes], projectDatabases: false }, { token: team.userToken }), 201, "a key kept out of the databases");
      const token = str(created["secret"], "kept out key");
      equal((await http.get(`${p}/databases/main/collections/notes/documents/n1`, { token })).status, 404, "the key cannot read main itself");
      const own = "kept-out";
      expectJson(await http.post(`${p}/functions`, { name: own, language: "javascript" }, { token }), 201, "the key makes a function");
      for (const grant of [{ kind: "database", name: "main", access: "read" }, { kind: "queue", name: "main/notes", access: "read" }]) {
        const refused = await http.send("PATCH", `${p}/functions/${own}`, { token, json: { grants: [grant] } });
        equal([refused.status, code(refused)], [403, "grant_exceeds_caller"], `a ${grant.kind} grant: ${refused.text}`);
      }
      const mapping = await http.send("PATCH", `${p}/function-environments/production`, { token, json: { settings: { databases: { other: "main" } } } });
      equal([mapping.status, code(mapping)], [403, "grant_exceeds_caller"], `a database mapping: ${mapping.text}`);
      const mine = await deployReady(http, token, team.projectId, own, roundTripHandlers);
      await activate(http, token, team.projectId, own, mine.id);
      const answer = await call(http, token, team.projectId, own, "roundTrip", { database: "main", collection: "notes", id: "n1" });
      equal(obj(obj(answer.body, "roundTrip")["answer"], "answer")["kind"], "denied", `its function cannot read main: ${answer.text}`);
      const slipped = await deployReady(http, token, team.projectId, fn, roundTripHandlers);
      const production = `${p}/functions/${fn}/environments/production`;
      for (const refused of [
        await http.post(`${production}/activate`, { version: slipped.id }, { token }),
        await http.send("PATCH", production, { token, json: { candidate: { version: slipped.id, percent: 50 } } }),
        await http.post(`${p}/functions/${fn}/handlers/whoami/test`, { version: slipped.id }, { token }),
      ]) equal([refused.status, code(refused)], [403, "grant_exceeds_caller"], `its own code does not run with the grants of another function: ${refused.text}`);
      equal((await call(http, token, team.projectId, fn, "whoami", {})).status, 200, "it may call a function that an Admin set up");
    });

    await step("functions api: a gradual rollout splits calls, activating finishes it, and an older version rolls back", async () => {
      v2 = await deployReady(http, team.userToken, team.projectId, fn, roundTripHandlers);
      expectJson(await http.send("PATCH", `${p}/functions/${fn}/environments/production`, { token: team.userToken, json: { candidate: { version: v2.id, percent: 50 } } }), 200, "start a 50 percent rollout");
      const seen = new Map<string, number>();
      for (let i = 0; i < 40; i++) {
        const answer = await call(http, team.key, team.projectId, fn, "whoami", {});
        equal(answer.status, 200, "rollout call");
        const version = answer.headers.get("x-terrascale-version") ?? "";
        seen.set(version, (seen.get(version) ?? 0) + 1);
      }
      ok((seen.get(String(v1.number)) ?? 0) > 0 && (seen.get(String(v2.number)) ?? 0) > 0, `both versions served: ${JSON.stringify([...seen])}`);
      const state = expectJson(await http.get(`${p}/functions/${fn}/environments/production`, { token: team.userToken }), 200, "state");
      equal(field(state, "candidate.percent", "state"), 50, "the candidate share is 50");
      await activate(http, team.userToken, team.projectId, fn, v2.id);
      for (let i = 0; i < 5; i++) equal((await call(http, team.key, team.projectId, fn, "whoami", {})).headers.get("x-terrascale-version"), String(v2.number), "v2 serves every call");
      const byNumber = await http.post(`${p}/functions/${fn}/environments/production/activate`, { version: String(v1.number) }, { token: team.userToken });
      equal(byNumber.status, 400, "a version number is never accepted where a version is chosen");
      ok(byNumber.text.includes(v1.id), `the answer names the id to use: ${byNumber.text}`);
      await activate(http, team.userToken, team.projectId, fn, v1.id);
      const back = expectJson(await http.get(`${p}/functions/${fn}/environments/production`, { token: team.userToken }), 200, "state after rollback");
      equal(field(back, "active.id", "state"), v1.id, "v1 is active again");
      ok(back["candidate"] === undefined, "the rollout ended");
      equal((await call(http, team.key, team.projectId, fn, "whoami", {})).headers.get("x-terrascale-version"), String(v1.number), "v1 serves after the rollback");
    });

    await step("functions api: going back to an older version ends a running gradual rollout of a third one", async () => {
      const v3 = await deployReady(http, team.userToken, team.projectId, fn, roundTripHandlers);
      await activate(http, team.userToken, team.projectId, fn, v2.id);
      expectJson(await http.send("PATCH", `${p}/functions/${fn}/environments/production`, { token: team.userToken, json: { candidate: { version: v3.id, percent: 99 } } }), 200, "start a rollout of v3");
      await activate(http, team.userToken, team.projectId, fn, v1.id);
      const state = expectJson(await http.get(`${p}/functions/${fn}/environments/production`, { token: team.userToken }), 200, "state after going back");
      ok(state["candidate"] === undefined, `no rollout is left: ${JSON.stringify(state["candidate"])}`);
      for (let i = 0; i < 5; i++) equal((await call(http, team.key, team.projectId, fn, "whoami", {})).headers.get("x-terrascale-version"), String(v1.number), "v1 serves every call");
    });

    await step("functions api: an Idempotency-Key replays the answer, and the same key with another body answers 422", async () => {
      const key = `e2e-${randomUUID()}`;
      const first = await call(http, team.key, team.projectId, fn, "whoami", { n: 1 }, { "Idempotency-Key": key, "Idempotency-Retention": "2" });
      equal(first.status, 200, "first call");
      const again = await call(http, team.key, team.projectId, fn, "whoami", { n: 1 }, { "Idempotency-Key": key });
      equal(again.status, 200, "replay status");
      equal(again.headers.get("idempotent-replayed"), "true", "the replay says so");
      equal(again.headers.get("x-terrascale-invocation"), first.headers.get("x-terrascale-invocation"), "the replay names the first invocation");
      equal(again.text, first.text, "the replay answers the same body");
      const reused = await call(http, team.key, team.projectId, fn, "whoami", { n: 2 }, { "Idempotency-Key": key });
      equal([reused.status, code(reused)], [422, "idempotency_key_reused"], "another body with the same key");
      const bad = await call(http, team.key, team.projectId, fn, "whoami", { n: 1 }, { "Idempotency-Key": `e2e-${randomUUID()}`, "Idempotency-Retention": "31" });
      equal(bad.status, 400, "a retention above 30 days is refused");
    });

    await step("functions api: a log stream ends once its member is removed, and no later line reaches it", async () => {
      const member = await join(fnNode, team, "member");
      const memberId = await userId(http, member);
      const stream = await openStream(http, team.projectId, fn, member);
      const early = `early-${randomUUID()}`;
      equal((await call(http, team.key, team.projectId, fn, "host", { log: early })).status, 200, "a call while the member streams");
      await until("the early line on the stream", 20_000, async () => (stream.seen(early) ? true : undefined));
      expectStatus(await http.send("DELETE", `${p}/members/${memberId}`, { token: team.userToken }), 200, "remove the member");
      const ended = await Promise.race([stream.ended.then(() => true), new Promise<boolean>((resolve) => setTimeout(() => resolve(false), 40_000))]);
      stream.close();
      ok(ended, "the stream ends within its recheck interval");
      const late = `late-${randomUUID()}`;
      equal((await call(http, team.key, team.projectId, fn, "host", { log: late })).status, 200, "a call after the removal");
      await new Promise((resolve) => setTimeout(resolve, 3_000));
      ok(!stream.seen(late), "no line after the removal reached the removed member");
      ok([403, 404].includes((await http.get(`${p}/functions/${fn}/invocations`, { token: member })).status), "the removed member is refused");
    });

    await step("functions api: a dry-run test answers the invocation, and secret values are never answered", async () => {
      const tested = expectJson(await http.post(`${p}/functions/${fn}/handlers/whoami/test`, { dryRun: true }, { token: team.userToken }), 200, "test whoami");
      equal(obj(tested["invocation"], "invocation")["status"], "ok", "the test ran");
      const value = `s3cr3t-${randomUUID()}`;
      const put = await http.send("PUT", `/projects/${team.projectId}/function-secrets/production/API_TOKEN`, { token: team.userToken, json: { value } });
      expectJson(put, 200, "set a secret");
      ok(!put.text.includes(value), "setting a secret does not echo it");
      const list = await http.get(`/projects/${team.projectId}/function-secrets`, { token: team.userToken });
      expectJson(list, 200, "list secrets");
      ok(list.text.includes("API_TOKEN") && !list.text.includes(value), "the list names the secret without its value");
      equal(expectJson(await http.send("DELETE", `/projects/${team.projectId}/function-secrets/production/API_TOKEN`, { token: team.userToken }), 200, "delete")["deleted"], true, "the secret is deleted");
    });

    await step("functions api: a secret a function reads is redacted from its event, logs and output in the history", async () => {
      const vault = "vault";
      const value = `s3cr3t-${randomUUID()}`;
      expectJson(await http.send("PUT", `/projects/${team.projectId}/function-secrets/production/API_TOKEN`, { token: team.userToken, json: { value } }), 200, "set the secret");
      expectJson(await http.post(`${p}/functions`, { name: vault, language: "javascript" }, { token: team.userToken }), 201, "create vault");
      const version = await deployReady(http, team.userToken, team.projectId, vault, roundTripHandlers, { secrets: ["API_TOKEN"] });
      await activate(http, team.userToken, team.projectId, vault, version.id);
      const answer = await call(http, team.key, team.projectId, vault, "host", { log: `token is ${value}`, echo: value, calls: [{ op: "secrets.get", request: { name: "API_TOKEN" } }] });
      equal(answer.status, 200, `host call: ${answer.text}`);
      ok(answer.text.includes(value), "the caller gets the function's own answer");
      const id = str(answer.headers.get("x-terrascale-invocation"), "invocation");
      const detail = await until("the vault invocation in history", 15_000, async () => {
        const res = await http.get(`${p}/functions/${vault}/invocations/${id}`, { token: team.userToken });
        return res.status === 200 ? res : undefined;
      });
      ok(!detail.text.includes(value), "the history never holds the secret value");
      const body = obj(detail.body, "invocation");
      for (const part of ["event", "output", "logs"] as const) ok(JSON.stringify(body[part]).includes("[secret API_TOKEN]"), `the ${part} shows the redaction marker`);
      expectJson(await http.send("DELETE", `/projects/${team.projectId}/function-secrets/production/API_TOKEN`, { token: team.userToken }), 200, "delete the secret");
    });

    await step("functions api: a function cannot fetch metadata, private, CGNAT, loopback or rebinding addresses, in IPv4 or IPv6 form", async () => {
      const targets = ["https://169.254.169.254/latest/meta-data/", "https://10.0.0.1/", "https://100.64.0.1/", "https://rebind.test/", "https://127.0.0.1/",
        "https://[::ffff:169.254.169.254]/", "https://[::169.254.169.254]/", "https://[::127.0.0.1]/", "https://[::ffff:0:169.254.169.254]/",
        "https://[fd00::1]/", "https://[::1]/", "https://[fe80::1]/", "https://[::ffff:10.0.0.1]/",
        "https://metadata.oraclecloud.com/", "https://metadata.google.internal/"];
      const answer = await call(http, team.key, team.projectId, fn, "host", { calls: targets.map((url) => ({ op: "fetch", request: { url, method: "GET" } })) });
      equal(answer.status, 200, `host fetches: ${answer.text}`);
      const answers = arr(obj(answer.body, "host")["answers"], "answers").map((a) => obj(a, "answer"));
      equal(answers.length, targets.length, "one answer per fetch");
      const open = targets.filter((_, i) => answers[i]?.["kind"] !== "blocked" || answers[i]?.["code"] !== "address_not_allowed");
      equal(open, [], `every target is blocked by the address rule: ${answer.text}`);
    });

    await step("functions api: every route enforces its role for members and its scope for API keys", async () => {
      const viewer = await join(fnNode, team, "viewer");
      const member = await join(fnNode, team, "member");
      const admin = await join(fnNode, team, "admin");
      const target = await storedKey(http, team, "fn-target", ["read", "write", "admin"]);
      const table = routes(fn, v1.id, target.id);
      const roleToken: Record<Role, string> = { viewer, member, admin };
      const rank: Record<Role, number> = { viewer: 0, member: 1, admin: 2 };
      const keys = new Map<string, string>();
      for (const scope of functionScopes) keys.set(scope, (await createKey(http, team, `fn-${scope}`, [scope])).secret);
      const problems: string[] = [];
      for (const route of table) {
        const label = `${route.method} ${route.path}`;
        for (const role of ["viewer", "member", "admin"] as const) {
          const status = await probe(http, route, team.projectId, roleToken[role]);
          const allowed = rank[role] >= rank[route.role];
          if (allowed === (status === 403 || status === 401)) problems.push(`${label} as ${role}: ${status}`);
        }
        for (const scope of functionScopes) {
          const status = await probe(http, route, team.projectId, str(keys.get(scope), scope));
          const allowed = route.scope === scope;
          if (allowed === (status === 403 || status === 401)) problems.push(`${label} with ${scope}: ${status}`);
        }
      }
      equal(problems, [], "every route answers its role and scope rule");
    });

    await step("functions api: an old full-access key lacks Functions until an Admin adds it, and fn scopes reach Apps only", async () => {
      const legacy = await storedKey(http, team, "fn-legacy", legacyScopes);
      equal(legacy.scopes, ["read", "write", "admin"], "the key has every scope an old full-access key had, and no Functions scope");
      const listed = arr(expectJson(await http.get(`${p}/keys`, { token: team.userToken }), 200, "keys")["items"], "keys").map((k) => obj(k, "key"));
      equal(listed.find((k) => k["id"] === legacy.id)?.["scopes"], ["read", "write", "admin"], "the old key lists no Functions scope");
      equal((await http.get(`${p}/functions`, { token: legacy.secret })).status, 403, "the old key cannot reach Functions");
      equal((await http.post(`${p}/keys/${legacy.id}/functions-access`, {}, { token: legacy.secret })).status, 403, "a key cannot add Functions to itself");
      const added = expectJson(await http.post(`${p}/keys/${legacy.id}/functions-access`, {}, { token: team.userToken }), 200, "an Admin adds Functions");
      const scopes = arr(added["scopes"], "scopes");
      for (const scope of functionScopes) ok(scopes.includes(scope), `the key gains ${scope}`);
      expectJson(await http.get(`${p}/functions`, { token: legacy.secret }), 200, "the key now reaches Functions");
      const apps = await storedKey(http, team, "fn-apps", ["fn:read"]);
      ok(!apps.scopes.some((scope) => String(scope).startsWith("functions:")), `fn:read grants no Functions scope: ${JSON.stringify(apps.scopes)}`);
      equal((await http.get(`${p}/functions`, { token: apps.secret })).status, 403, "fn:read never reaches Functions");
    });

    await step("functions api: the Free plan answers 402 past its function and environment limits", async () => {
      const fp = `/projects/${free.projectId}`;
      for (let i = 0; i < 10; i++) expectJson(await http.post(`${fp}/functions`, { name: `f${i}`, language: "javascript" }, { token: free.userToken }), 201, `free function ${i}`);
      const over = await http.post(`${fp}/functions`, { name: "f10", language: "javascript" }, { token: free.userToken });
      equal([over.status, code(over)], [402, "plan_limit_exceeded"], "the eleventh function");
      const env = await http.post(`${fp}/function-environments`, { name: "preview" }, { token: free.userToken });
      equal([env.status, code(env)], [402, "plan_limit_exceeded"], "a second environment on Free");
      expectStatus(await http.send("DELETE", `${fp}/functions/f9`, { token: free.userToken }), 200, "delete one");
    });

    await step("functions api: a busy project answers 429, which is not billed", async () => {
      const fp = `/projects/${free.projectId}`;
      const busyFn = "busy";
      expectJson(await http.post(`${fp}/functions`, { name: busyFn, language: "javascript" }, { token: free.userToken }), 201, "create busy");
      const version = await deployReady(http, free.userToken, free.projectId, busyFn, roundTripHandlers);
      await activate(http, free.userToken, free.projectId, busyFn, version.id);
      const before = await settled(http, free);
      const served = await call(http, free.key, free.projectId, busyFn, "whoami", {});
      equal(served.status, 200, "a served call");
      const servedId = str(served.headers.get("x-terrascale-invocation"), "served invocation");
      const history = async (count: number) => {
        const items = await until(`${count} busy invocations in history`, 15_000, async () => {
          const list = expectJson(await http.get(`${fp}/functions/${busyFn}/invocations`, { token: free.userToken }), 200, "busy history");
          const rows = arr(list["items"], "busy invocations");
          return rows.length >= count ? rows.map((row) => obj(row, "busy invocation")) : undefined;
        });
        equal(items.length, count, "only admitted calls appear in busy history");
        return items;
      };
      const units = (row: JsonObject, handler: string, status: string): number => {
        equal([row["handler"], row["status"]], [handler, status], "busy invocation");
        const cpuMs = num(row["cpuMs"], `${handler} cpuMs`);
        ok(Number.isSafeInteger(cpuMs) && cpuMs >= 0, `${handler} records nonnegative integer CPU milliseconds`);
        return Math.max(1, Math.ceil(cpuMs / 100));
      };
      const first = obj((await history(1))[0], "served invocation");
      equal(first["id"], servedId, "history identifies the served call");
      const servedUnits = units(first, "whoami", "ok");
      const billed = await settled(http, free, before + servedUnits);
      equal(billed - before, servedUnits, "the served call is billed for its recorded CPU");
      const slotsInUse = async (): Promise<number> => {
        const metrics = expectJson(await fnNode.internal.get("/internal/metrics", { headers: { "x-terrascale-peer-secret": fnNode.peerSecret } }), 200, "metrics");
        return num(obj(metrics["functionsCapacity"], "capacity")["slotsInUse"], "slotsInUse");
      };
      const hold = new AbortController();
      const holding = call(http, free.key, free.projectId, busyFn, "sleep", {}, {}, hold.signal).catch(() => undefined);
      await until("the sleeping call to hold a slot", 15_000, async () => ((await slotsInUse()) >= 1 ? true : undefined));
      const capped = await call(http, free.key, free.projectId, busyFn, "whoami", {});
      equal([capped.status, code(capped)], [429, "functions_project_busy"], "the Free project is at its concurrency");
      ok(Number(capped.headers.get("retry-after")) >= 1, "429 carries Retry-After");
      hold.abort();
      await holding;
      await until("the slot to free", 40_000, async () => ((await slotsInUse()) === 0 ? true : undefined));
      const calls = await history(2);
      equal(calls.find((row) => row["id"] === servedId), first, "history retains the served call");
      const cancelled = obj(calls.find((row) => row["id"] !== servedId), "cancelled invocation");
      const cancelledUnits = units(cancelled, "sleep", "cancelled");
      const after = await settled(http, free, billed + cancelledUnits);
      equal(after - billed, cancelledUnits, "only the cancelled call is billed for its recorded CPU, the 429 adds zero units");
    });

    await step("functions api: with TS_FUNCTIONS off every functions route answers like a route that does not exist, and the API reference has no functions paths", async () => {
      const off = await createTenant(ctx.http, "fnoff", "main");
      const kept = ["content-type", "cache-control", "x-frame-options", "content-security-policy", "allow", "www-authenticate"];
      const shape = async (method: string, path: string, headers: Record<string, string>, json: unknown): Promise<string> => {
        const response = await fetch(`${ctx.http.baseUrl}${path}`, {
          method, headers: { ...headers, ...(json === undefined ? {} : { "content-type": "application/json" }) }, ...(json === undefined ? {} : { body: JSON.stringify(json) }),
        });
        const text = (await response.text()).replace(/[0-9a-f]{32}|[0-9A-HJKMNP-TV-Z]{26}|\d{4}-\d\d-\d\dT[0-9:.]+Z?/g, "<id>");
        return JSON.stringify([response.status, kept.map((name) => [name, response.headers.get(name)]), text.split(path).join("<path>")]);
      };
      const callers: Record<string, Record<string, string>> = {
        anonymous: { accept: "application/json" },
        browser: { accept: "text/html,application/xhtml+xml" },
        session: { accept: "application/json", authorization: `Bearer ${off.userToken}` },
        key: { accept: "application/json", authorization: `Bearer ${off.key}` },
      };
      const paths = routes("orders", "ver_missing", "key_missing").map((route) => ({ ...route, path: `/projects/${off.projectId}${route.path}` }));
      paths.push({ method: "GET", path: "/functions", role: "viewer", scope: null }, { method: "POST", path: "/functions/orders/handlers/whoami/call", role: "member", scope: null, json: {} });
      for (const route of paths) {
        for (const [who, headers] of Object.entries(callers)) {
          const missing = route.path.replace(/\/(functions|function-environments|function-secrets)(?=\/|$)/, "/fnparity").replace("/functions-access", "/fnparity-access");
          equal(await shape(route.method, route.path, headers, route.json), await shape(route.method, missing, headers, route.json), `${who} ${route.method} ${route.path} answers like a missing route`);
        }
      }
      for (const [requested, stored] of [[undefined, ["read", "write", "admin"]], [["read"], ["read"]], [["admin"], ["admin"]]] as const) {
        const body = expectJson(await ctx.http.post(`/projects/${off.projectId}/keys`, requested === undefined ? { name: "off-all" } : { name: "off-key", scopes: requested }, { token: off.userToken }), 201, `a key with ${JSON.stringify(requested)}`);
        equal(field(body, "key.scopes", "key"), stored, `${JSON.stringify(requested)} stores no Functions scope`);
      }
      const listedKeys = await ctx.http.get(`/projects/${off.projectId}/keys`, { token: off.userToken });
      expectJson(listedKeys, 200, "list keys");
      ok(!listedKeys.text.includes("functions:") && !listedKeys.text.includes("legacyFullAccess"), `the key list names no Functions scope: ${listedKeys.text}`);
      const refused = await ctx.http.post(`/projects/${off.projectId}/keys`, { name: "off-refused", scopes: ["functions:read"] }, { token: off.userToken });
      equal(refused.status, 400, "functions:read is refused");
      ok(!refused.text.includes("functions:") && refused.text.includes("apps:read") && refused.text.includes("auth:clients:manage"), `the invalid-scope message lists the main scopes: ${refused.text}`);
      const appKey = expectJson(await ctx.http.post(`/projects/${off.projectId}/keys`, { name: "off-apps", scopes: ["apps:read"] }, { token: off.userToken }), 201, "a key for apps without Functions");
      ok(!JSON.stringify(field(appKey, "key.scopes", "key")).includes("functions:"), "a key for apps gets no Functions scope");
      const cookie = { cookie: `ts_session=${off.userToken}`, accept: "text/html" };
      const page = async (tab: string): Promise<Response> => fetch(`${ctx.http.baseUrl}/app/${tab}?projectId=${off.projectId}`, { headers: cookie, redirect: "manual" });
      const [hidden, unknown] = [await page("functions"), await page("fnparity")];
      equal([hidden.status, hidden.headers.get("location")], [unknown.status, unknown.headers.get("location")], "the console answers the Functions page like a page that does not exist");
      for (const tab of ["overview", "keys", "team"]) {
        const html = await (await page(tab)).text();
        const shown = ['data-tab="functions"', "/app/functions", "functions-editor", "functions.css", "functions:invoke", "Database functions"].filter((mark) => html.includes(mark));
        ok(html.includes("app-shell"), `the console renders ${tab}`);
        equal(shown, [], `the ${tab} page shows no part of Functions`);
      }
      const reference = expectJson(await ctx.http.get("/openapi.json"), 200, "the API reference");
      ok(!JSON.stringify(obj(obj(reference["components"], "components")["schemas"], "schemas")["ApiKeyInfo"] ?? {}).includes("legacyFullAccess"), "ApiKeyInfo has no Functions field");
      const leaked = Object.keys(obj(reference["paths"], "paths")).filter((path) => /\/functions(\/|$)|function-environments|function-secrets|functions-access/.test(path));
      equal(leaked, [], "the API reference lists no functions paths while Functions is off");
    });
  } finally {
    await node?.stop();
  }
}
