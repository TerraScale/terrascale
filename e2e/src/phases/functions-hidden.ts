import { arr, equal, obj, ok, str, type JsonObject } from "../assert.ts";
import { allowFunctions, type FunctionsNode } from "../functions.ts";
import { expectJson, expectStatus, type HttpClient } from "../http.ts";
import type { Step } from "../runner.ts";
import { createKey, createTenant, type Tenant } from "../tenant.ts";

export type HiddenRoute = { readonly method: string; readonly path: string; readonly json?: unknown };

const kept = ["content-type", "cache-control", "x-frame-options", "content-security-policy", "allow", "www-authenticate"];

const marks = ["functions:", "data-tab=\"functions\"", "/app/functions", "functions-editor", "functions.css", "Database functions"];

const tabs = ["overview", "databases", "webhooks", "keys", "team", "audit", "usage", "account", "functions"];

const plain = (text: string, tenant: Tenant): string => text.split(tenant.projectId).join("<project>")
  .replace(/ts_[a-z]+_[A-Za-z0-9_-]+|[0-9a-f]{32,}|[0-9A-HJKMNP-TV-Z]{26}|\d{4}-\d\d-\d\dT[0-9:.]+Z?/g, "<id>");

const callers = (tenant: Tenant): Readonly<Record<string, Record<string, string>>> => ({
  nobody: { accept: "application/json" },
  browser: { accept: "text/html,application/xhtml+xml" },
  "a wrong key": { accept: "application/json", authorization: "Bearer ts_key_wrong" },
  session: { accept: "application/json", authorization: `Bearer ${tenant.userToken}` },
  key: { accept: "application/json", authorization: `Bearer ${tenant.key}` },
});

async function answer(http: HttpClient, method: string, path: string, headers: Record<string, string>, json: unknown): Promise<string> {
  const response = await fetch(`${http.baseUrl}${path}`, {
    method, headers: { ...headers, ...(json === undefined ? {} : { "content-type": "application/json" }) }, ...(json === undefined ? {} : { body: JSON.stringify(json) }),
  });
  const text = (await response.text()).split(path).join("<path>").replace(/[0-9a-f]{32}|[0-9A-HJKMNP-TV-Z]{26}/g, "<id>");
  return JSON.stringify([response.status, kept.map((name) => [name, response.headers.get(name)]), text]);
}

async function keysAsSeen(http: HttpClient, tenant: Tenant): Promise<string[]> {
  const seen: string[] = [];
  const path = `/projects/${tenant.projectId}/keys`;
  for (const scopes of [undefined, ["read"], ["write"], ["admin"], ["functions:read"], ["apps:read"], ["nothing"]]) {
    const made = await http.post(path, { name: `made-${scopes?.join() ?? "full"}`, ...(scopes === undefined ? {} : { scopes }) }, { token: tenant.userToken });
    seen.push(`${JSON.stringify(scopes)}: ${made.status} ${plain(made.text, tenant)}`);
  }
  const listed = arr(expectJson(await http.get(path, { token: tenant.userToken }), 200, "keys")["items"], "keys").map((item) => obj(item, "key"));
  seen.push(JSON.stringify(listed.map((key) => [key["name"], key["scopes"]])));
  seen.push(JSON.stringify(expectJson(await http.get("/auth/key", { token: tenant.key }), 200, "the calling key")["scopes"]));
  const audit = await http.get(`/projects/${tenant.projectId}/audit?limit=50`, { token: tenant.userToken });
  expectJson(audit, 200, "audit");
  seen.push(String(audit.text.includes("functions:")));
  return seen;
}

export async function functionsHiddenSteps(step: Step, off: HttpClient, node: FunctionsNode, ownerToken: string, allowed: Tenant, routes: readonly HiddenRoute[]): Promise<void> {
  const on = node.http;
  let other: Tenant | undefined;

  await step("functions hidden: an account without the feature gets the same keys, scopes and audit entries as with functions off", async () => {
    other = await createTenant(on, "fnhidden", "main");
    const same = await createTenant(off, "fnhidden", "main");
    equal(await keysAsSeen(on, other), await keysAsSeen(off, same), "keys with functions on and off");
  });
  if (other === undefined) return;
  const hidden = other;

  await step("functions hidden: every functions route answers it, a stranger and nobody like a route that does not exist", async () => {
    const problems: string[] = [];
    for (const route of routes) {
      const missing = route.path.replace(/^\/(functions|function-environments|function-secrets)(?=\/|$)/, "/fnparity").replace("/functions-access", "/fnparity-access");
      for (const [who, headers] of Object.entries(callers(hidden))) {
        for (const prefix of [`/projects/${hidden.projectId}`, ...(route.path.startsWith("/function") ? [""] : []), ...(["session", "key"].includes(who) ? [`/projects/${allowed.projectId}`] : [])]) {
          const [got, wanted] = [await answer(on, route.method, prefix + route.path, headers, route.json), await answer(on, route.method, prefix + missing, headers, route.json)];
          if (got !== wanted) problems.push(`${who} ${route.method} ${prefix}${route.path}: ${got.slice(0, 200)} instead of ${wanted.slice(0, 200)}`);
        }
      }
    }
    equal(problems, [], "no answer differs");
  });

  await step("functions hidden: its console pages and the public API reference do not name functions", async () => {
    for (const tab of tabs) {
      const page = await fetch(`${on.baseUrl}/app/${tab}?projectId=${hidden.projectId}`, { headers: { cookie: `ts_session=${hidden.userToken}`, accept: "text/html" }, redirect: "manual" });
      const html = await page.text();
      equal(page.status, tab === "functions" ? 302 : 200, `the page ${tab}`);
      equal(marks.filter((mark) => html.includes(mark)), [], `the page ${tab} names no functions`);
    }
    const [here, there] = [await on.get("/openapi.json"), await off.get("/openapi.json")];
    const paths = Object.keys(obj(expectJson(here, 200, "the API reference")["paths"], "paths"));
    equal(paths.filter((path) => /\/function/.test(path)), [], "the API reference lists no functions paths");
    equal(here.text.split(on.baseUrl).join("URL") === there.text.split(off.baseUrl).join("URL"), true, "the API reference is the one with functions off");
    const found = await on.post("/mcp", { jsonrpc: "2.0", id: 1, method: "tools/call", params: { name: "search_tools", arguments: { query: "invoke function handler", limit: 25 } } }, { token: hidden.key, headers: { accept: "application/json, text/event-stream" } });
    ok(found.text.includes("total") && !found.text.includes("/functions"), `the MCP search names no functions: ${found.text.slice(0, 300)}`);
  });

  await step("functions hidden: a key made before the feature gains no rights when the account gets it, until an admin adds them", async () => {
    const path = `/projects/${hidden.projectId}`;
    const before = await createKey(on, hidden, "before");
    await allowFunctions(on, ownerToken, hidden, false);
    expectJson(await on.get(`${path}/functions`, { token: hidden.userToken }), 200, "the account reaches functions now");
    const refused = await on.get(`${path}/functions`, { token: before.secret });
    equal([refused.status, (refused.body as JsonObject)["code"]], [403, "insufficient_scope"], "the older key");
    const listed = arr(expectJson(await on.get(`${path}/keys`, { token: hidden.userToken }), 200, "keys")["items"], "keys").map((item) => obj(item, "key"));
    equal(listed.filter((key) => JSON.stringify(key["scopes"]).includes("functions:")), [], "no older key names a functions scope");
    const made = await createKey(on, hidden, "after");
    expectJson(await on.get(`${path}/functions`, { token: made.secret }), 200, "a key made now");
    const id = str(listed.find((key) => key["name"] === "before")?.["id"], "key id");
    expectJson(await on.post(`${path}/keys/${id}/functions-access`, {}, { token: hidden.userToken }), 200, "an admin adds functions");
    expectJson(await on.get(`${path}/functions`, { token: before.secret }), 200, "the older key after that");
    const user = str(expectJson(await on.get("/auth/me", { token: hidden.userToken }), 200, "me")["id"], "user id");
    expectStatus(await on.send("PUT", "/projects/00000000000000000000000001/auth/features/functions", { token: ownerToken, json: { tenantId: user, enabled: false } }), 204, "take the feature away");
    const after = await on.get(`${path}/keys`, { token: hidden.userToken });
    ok(!after.text.includes("functions:"), "without the feature the key list names no functions scope");
    equal((await on.get(`${path}/functions`, { token: made.secret })).status, 404, "and its keys do not reach functions");
  });
}
