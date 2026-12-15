import { execFile } from "node:child_process";
import { mkdtemp, readFile, rm } from "node:fs/promises";
import { request, type IncomingMessage } from "node:http";
import { tmpdir } from "node:os";
import path from "node:path";
import { text } from "node:stream/consumers";
import { promisify } from "node:util";
import { arr, equal, obj, ok, str } from "../assert.ts";
import type { Context } from "../context.ts";
import { expectJson, expectStatus } from "../http.ts";
import type { Step } from "../runner.ts";
import { cliDll } from "../server.ts";
import { directoryOf } from "./tenant-lifecycle.ts";

const run = promisify(execFile);

const name = "brew";

async function buildStarter(): Promise<Buffer> {
  const root = await mkdtemp(path.join(tmpdir(), "terrascale-e2e-app-"));
  try {
    const cwd = path.join(root, name);
    await run("dotnet", [cliDll, "new", cwd]);
    await run("dotnet", [cliDll, "build", cwd]);
    return await readFile(path.join(cwd, "bin", `${name}.wasm`));
  } finally {
    await rm(root, { recursive: true, force: true });
  }
}

export async function prepareStarter(): Promise<PromiseSettledResult<Buffer>> {
  const [result] = await Promise.allSettled([buildStarter()]);
  return result;
}

export async function appsPhase(ctx: Context, step: Step, starter = prepareStarter()): Promise<void> {
  await step("deploy the starter, vote, give a registered app user one personal database and retain the app after a rejected release, then read admin-only execution logs", async () => {
    const { http } = ctx;
    const { token } = await ctx.ensureSession();
    const { a } = await ctx.ensureProjects();
    const app = `/projects/${a.id}/apps/${name}`;
    const result = await starter;
    if (result.status === "rejected") {
      throw result.reason;
    }
    const component = result.value;
    const settings = `/projects/${a.id}/tenancy`;
    const configure = async (fields: object[]) =>
      expectJson(await http.send("PUT", settings, { token, json: { personalDatabases: true, types: [{ key: "person", fields }] } }), 200, "configure personal databases");
    await configure([{ name: "department", type: "text", required: true }]);
    const deploy = (bytes: Buffer) => http.post(`${app}/deploy`, { component: bytes.toString("base64") }, { token });
    const deployed = expectJson(await deploy(component), 200, "deploy starter");
    try {
      const version = str(deployed["version"], "deployed version");
      const origin = new URL(str(deployed["url"], "app URL"));
      const visit = async (method: "GET" | "POST", route: string): Promise<string> => {
        const headers = method === "POST"
          ? { Host: origin.host, Origin: origin.origin, "Content-Type": "application/x-www-form-urlencoded" }
          : { Host: origin.host };
        const response = await new Promise<IncomingMessage>((resolve, reject) => {
          request(http.baseUrl + route, { method, headers, signal: AbortSignal.timeout(15_000) }, resolve)
            .on("error", reject).end();
        });
        const body = await text(response);
        equal(response.statusCode, 200, `${method} ${route} ${body.slice(0, 200)}`);
        equal(response.headers["x-app-version"], version, "active app version");
        return body;
      };

      const page = await visit("GET", "/");
      const action = str(/action="(\/_actions\/coffee\?[^"]+)"/.exec(page)?.[1], "coffee form action");
      const voted = await visit("POST", action.replaceAll("&amp;", "&"));
      ok(voted.includes("1 vote in total"), "starter shows the recorded vote");
      const member = new URLSearchParams({ email: `member-${version.slice(0, 8)}@example.com`, password: "correct-horse-battery-staple" }).toString();
      const signIn = async (mode: "register" | "login"): Promise<void> => {
        const response = await new Promise<IncomingMessage>((resolve, reject) => {
          request(`${http.baseUrl}/_auth/${mode}`, {
            method: "POST",
            headers: { Host: origin.host, Origin: origin.origin, "Content-Type": "application/x-www-form-urlencoded", "Content-Length": String(member.length) },
            signal: AbortSignal.timeout(15_000),
          }, resolve).on("error", reject).end(member);
        });
        const body = await text(response);
        ok(response.statusCode === 302 || response.statusCode === 303, `app ${mode}: ${response.statusCode} ${body.slice(0, 200)}`);
        ok(response.headers["set-cookie"] !== undefined, `app ${mode} sets a session cookie`);
      };
      const people = async () => arr(expectJson(await http.get(`/projects/${a.id}/tenants?type=person`, { token }), 200, "person tenants")["items"], "people.items")
        .map((item, i) => str(obj(item, `person ${i}`)["id"], `person ${i}.id`));
      await signIn("register");
      const issues = async () => arr(expectJson(await http.get(`${settings}/issues`, { token }), 200, "provisioning issues")["items"], "issues");
      const blockedDeadline = Date.now() + 5_000;
      let blocked = await issues();
      while (blocked.every((item) => obj(item, "issue")["state"] !== "blocked") && Date.now() < blockedDeadline) {
        await new Promise((resolve) => setTimeout(resolve, 50));
        blocked = await issues();
      }
      const issue = obj(blocked[0], "blocked signup");
      equal(issue["state"], "blocked", "missing required attributes block provisioning without failing signup");
      await configure([]);
      expectJson(await http.post(`${settings}/issues/${str(issue["id"], "issue id")}/retry`, {}, { token }), 200, "retry after correcting the settings");
      const deadline = Date.now() + 5_000;
      let person = await people();
      while (person.length === 0 && Date.now() < deadline) {
        await new Promise((resolve) => setTimeout(resolve, 50));
        person = await people();
      }
      equal(person.length, 1, "registration creates one person tenant");
      const personal = async () => (await directoryOf(http, a.id, str(person[0], "person id"), token)).map((db) => {
        const tenant = obj(db["tenant"], "personal.tenant");
        return { id: db["id"], name: tenant["name"], environment: tenant["environment"], service: tenant["service"], state: tenant["state"] };
      });
      const created = await personal();
      equal(created.map(({ id: _, ...spec }) => spec), [{ name: "main", environment: "production", service: "app", state: "ready" }], "one default personal database");
      await signIn("login");
      equal(await people(), person, "login keeps one person tenant");
      equal(await personal(), created, "login keeps the same personal database");
      const rejected = expectJson(await deploy(component.subarray(0, 8)), 400, "deploy truncated starter");
      equal(rejected["code"], "invalid_app", "rejected release");
      equal(JSON.parse(await visit("GET", "/api/results")), { coffee: 1, tea: 0, total: 1 }, "retained poll results");
      const invoked = expectJson(await http.post(`${app}/invoke`, { path: "/api/missing", body: "" }, { token }), 200, "admin invoke");
      equal([invoked["status"], invoked["version"]], [404, version], "invoke returns the app status and release");
      const stale = expectJson(await http.post(`${app}/invoke`, { path: "/api/missing", body: "", expectedVersion: "0".repeat(64) }, { token }), 409, "stale invoke");
      equal(stale["code"], "app_conflict", "stale release");
      const reader = expectJson(await http.post(`/projects/${a.id}/keys`, { name: "app-logs-reader", scopes: ["read"] }, { token }), 201, "create read key");
      const readKey = str(reader["secret"], "read key secret");
      equal(expectJson(await http.post(`${app}/invoke`, { path: "/api/results", body: "" }, { token: readKey }), 403, "read key invoke")["code"], "insufficient_scope", "invoke needs admin");
      equal(expectJson(await http.get(`${app}/logs`, { token: readKey }), 403, "read key logs")["code"], "insufficient_scope", "logs need admin");
      expectStatus(await http.delete(`/projects/${a.id}/keys/${str(obj(reader["key"], "read key")["id"], "read key id")}`, { token }), 200, "delete read key");
      equal(expectJson(await http.get(`${app}/logs?limit=0`, { token }), 400, "logs limit")["code"], "invalid_app", "logs limit range");
      const logs = expectJson(await http.get(`${app}/logs?limit=3`, { token }), 200, "app logs");
      const entries = arr(logs["items"], "logs.items").map((item, i) => obj(item, `log ${i}`));
      equal(entries.length, 3, "logs honor the limit");
      ok(entries.every((entry) => typeof entry["at"] === "string" && typeof entry["durationMs"] === "number"), "log timing");
      equal(entries.map(({ at: _, durationMs: __, ...entry }) => entry), [
        { method: "POST", trigger: "invoke", status: 409, version, error: "app_conflict" },
        { method: "POST", trigger: "invoke", status: 404, version, error: null },
        { method: "GET", trigger: "web", status: 200, version, error: null },
      ], "logs keep only run metadata, newest first, including failures");
    } finally {
      expectStatus(await http.delete(app, { token }), 200, "delete starter");
    }
    expectStatus(await http.get(`${app}/logs`, { token }), 404, "logs end with the app");
  });
}
