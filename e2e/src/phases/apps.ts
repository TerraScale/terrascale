import { createHmac, randomUUID } from "node:crypto";
import { execFile } from "node:child_process";
import { mkdir, mkdtemp, readFile, rename, rm, writeFile } from "node:fs/promises";
import { request, type IncomingMessage } from "node:http";
import { tmpdir } from "node:os";
import path from "node:path";
import { text } from "node:stream/consumers";
import { promisify } from "node:util";
import { arr, equal, obj, ok, str } from "../assert.ts";
import type { Context } from "../context.ts";
import { assertDialogContract, dialogMarkup } from "../dialog-contract.ts";
import { expectJson, expectStatus, HttpClient } from "../http.ts";
import { linkToken, waitForMail } from "../mail.ts";
import { allowPlatformFeature, expectFeatureDisabled, restorePlatformFeature } from "../platform-gates.ts";
import type { Step } from "../runner.ts";
import { cliDll, PLATFORM_OWNER_EMAIL, resolveServerBinary, serverLimits, ServerProcess, startLimitMs } from "../server.ts";
import { appAuthStep } from "./app-auth.ts";
import { directoryOf } from "./tenant-lifecycle.ts";

const run = promisify(execFile);

const name = "brew";
const script = "export const brew = \"e2e\";\n";

function leb(value: number): Buffer {
  const bytes: number[] = [];
  do {
    const low = value & 0x7f;
    value >>>= 7;
    bytes.push(value === 0 ? low : low | 0x80);
  } while (value !== 0);
  return Buffer.from(bytes);
}

function withMarker(component: Buffer, marker: string): Buffer {
  const label = Buffer.from("e2e-release");
  const content = Buffer.concat([leb(label.length), label, Buffer.from(marker)]);
  return Buffer.concat([component, Buffer.from([0]), leb(content.length), content]);
}

async function buildStarter(): Promise<Buffer> {
  const root = await mkdtemp(path.join(tmpdir(), "terrascale-e2e-app-"));
  try {
    const cwd = path.join(root, name);
    await run("dotnet", [cliDll, "new", cwd]);
    const source = path.join(cwd, "App.cs");
    const original = await readFile(source, "utf8");
    await writeFile(source, original.replace('if (request.Path != "/")', `if (request.Path == "/shop")
        {
            if (request.Payment is { } paid)
            {
                request.Set("paid", paid.Reference + ":" + paid.Mode + ":" + paid.Amount + ":" + paid.Currency);
                return Response.AcceptPayment();
            }
            var reference = request.Field("ref", "ord_pix");
            var currency = request.Field("currency", "brl");
            return UI.Page("Shop", UI.Checkout("Pay", reference, 2500, currency)).WithBrand("Shop", "blue", "pt-BR");
        }
        if (request.Path == "/api/paid") return Response.Text(request.Get("paid"));
        if (request.Path == "/api/mine")
        {
            if (request.Method == "POST") return Response.Text("saved").Insert("notes", "shared", """{"title":"Private"}""");
            if (request.Documents is null) return Response.Find("notes", "shared");
            return Response.Text(request.Documents.Rows.Count == 0 ? "empty" : "found");
        }
        if (request.Path != "/")`));
    await mkdir(path.join(cwd, "dist", "browser", "scripts"), { recursive: true });
    await writeFile(path.join(cwd, "dist", "browser", "scripts", "brew.js"), script);
    await writeFile(path.join(cwd, "dist", "browser", "netwasm.browser.mjs"), script);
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
  await step("apps stay disabled for an ordinary owner until the platform owner allows that account, then deploy the starter with versioned browser assets, vote, reject a stale submission, roll back, give a registered app user one personal database and retain the app after a rejected release, then read admin-only execution logs", async () => {
    const { http } = ctx;
    const { token, userId } = await ctx.ensureSession();
    const { a } = await ctx.ensureProjects();
    const owner = await ctx.ensurePlatformOwner();
    const app = `/projects/${a.id}/apps/${name}`;
    const result = await starter;
    if (result.status === "rejected") {
      throw result.reason;
    }
    const component = result.value;
    const settings = `/projects/${a.id}/tenancy`;
    const notes = { name: "notes", mode: "Schema", fields: [{ name: "title", type: "Text", required: true }] };
    const template = { name: "notebook", version: 1, collections: [notes] };
    expectJson(await http.post(`/projects/${a.id}/schema-templates`, template, { token }), 200, "publish personal notes schema");
    const databases = [{ name: "main", template: template.name, version: template.version }];
    const configure = async (fields: object[]) =>
      expectJson(await http.send("PUT", settings, { token, json: { personalDatabases: true, types: [{ key: "person", fields, databases }] } }), 200, "configure personal databases");
    await configure([{ name: "department", type: "text", required: true }]);
    const deploy = (bytes: Buffer) => http.post(`${app}/deploy`, { component: bytes.toString("base64") }, { token });
    expectFeatureDisabled(await deploy(component), "deploy starter before the platform owner allows apps");
    const shell = async (): Promise<string> => {
      const page = await http.get("/app/account", { headers: { cookie: `ts_session=${token}` } });
      expectStatus(page, 200, "GET /app/account shell");
      return page.text;
    };
    const offersApps = (html: string): boolean[] => [
      html.includes('id="ts-cmdk-item-tab-apps"'),
      html.includes('data-go-shortcut="apps"'),
      html.includes("Refresh the list (Apps)"),
    ];
    const gated = await shell();
    equal(offersApps(gated), [false, false, false], "palette, shortcuts dialog and refresh shortcut hide Apps while the gate is off");
    ok(gated.includes('data-go-shortcut="databases"') && gated.includes('id="ts-cmdk-item-tab-databases"'), "shortcuts dialog and palette still list open pages");
    ok(!gated.includes('id="ts-cmdk-item-tab-admin"') && !gated.includes('id="ts-cmdk-item-tab-containers"') && !gated.includes('data-go-shortcut="admin"'), "palette and shortcuts never offer admin or containers to an ordinary owner");
    await allowPlatformFeature(http, owner.token, userId, "apps");
    equal(offersApps(await shell()), [true, true, true], "palette and shortcuts dialog offer Apps once the gate allows it");
    try {
      const deployed = expectJson(await deploy(component), 200, "deploy starter");
      try {
        const first = str(deployed["version"], "deployed version");
        let version = first;
        const origin = new URL(str(deployed["url"], "app URL"));
        const send = async (method: "GET" | "POST", route: string, accept?: string, address = origin, expected?: string, cookie?: string) => {
          const headers: Record<string, string> = method === "POST"
            ? { Host: address.host, Origin: address.origin, "Content-Type": "application/x-www-form-urlencoded" }
            : { Host: address.host };
          if (expected !== undefined) headers["X-App-Version"] = expected;
          if (cookie) headers["Cookie"] = cookie;
          if (accept !== undefined) {
            headers["Accept"] = accept;
          }
          const response = await new Promise<IncomingMessage>((resolve, reject) => {
            request(http.baseUrl + route, { method, headers, signal: AbortSignal.timeout(15_000) }, resolve)
              .on("error", reject).end();
          });
          return { status: response.statusCode, headers: response.headers, body: await text(response) };
        };
        const visit = async (method: "GET" | "POST", route: string): Promise<string> => {
          const response = await send(method, route);
          equal(response.status, 200, `${method} ${route} ${response.body.slice(0, 200)}`);
          equal(response.headers["x-app-version"], version, "active app version");
          return response.body;
        };
        const asset = async (release: string): Promise<void> => {
          const response = await send("GET", `/_assets/${release}/scripts/brew.js`);
          equal(response.status, 200, `asset of ${release} ${response.body.slice(0, 200)}`);
          equal(response.body, script, "bundled browser asset");
          equal(response.headers["content-type"], "text/javascript; charset=utf-8", "asset media type");
          equal(response.headers["cache-control"], "public, max-age=31536000, immutable", "asset caching");
          equal(response.headers["x-app-version"], release, "asset release");
          equal(response.headers["etag"], `"${release}"`, "asset entity tag");
        };
        const results = async () => JSON.parse(await visit("GET", "/api/results"));

        const routeFile = path.join(ctx.dataDir, "app-routes.json");
        const mount = "/classes/inbox";
        const tenant = new URL("http://demo.club.example");
        const scoped = (route: string, host = tenant) => send("GET", route, undefined, host);
        const domains = `/projects/${a.id}/app-domains`;
        const pending = new URL(`http://pending-${a.id.toLowerCase()}.com`);
        const registration = expectJson(await http.post(domains, { host: pending.hostname, app: name, path: "/team" }, { token }), 201, "request route");
        equal(registration["status"], "pending_verification", "a host needs ownership verification");
        equal(obj(registration["verification"], "DNS challenge")["type"], "TXT", "DNS verification");
        equal((await scoped("/team", pending)).headers["x-app-version"], undefined, "an unverified name cannot serve the project app");
        expectStatus(await http.delete(`${domains}/${str(registration["id"], "route id")}`, { token }), 200, "remove pending route");
        await writeFile(routeFile + ".new", JSON.stringify([
          { host: "club.example", projectId: a.id, app: name },
          { host: "*.club.example", projectId: a.id, app: name },
          { host: tenant.hostname, path: "/classes", projectId: a.id, app: "other" },
          { host: tenant.hostname, path: mount, projectId: a.id, app: name },
        ]));
        await rename(routeFile + ".new", routeFile);
        const loaded = Date.now() + 6_000;
        let mounted = await scoped(mount);
        while (mounted.status === 404 && Date.now() < loaded) {
          await new Promise((resolve) => setTimeout(resolve, 100));
          mounted = await scoped(mount);
        }
        equal(mounted.status, 200, "longest mount on an exact host");
        ok(mounted.body.includes(`src="${mount}/_assets/${first}/netwasm.browser.mjs"`)
          && mounted.body.includes(`action="${mount}/_events?`) && mounted.body.includes(`href="${mount}/api/results"`), "mounted assets, stream and links");
        equal((await scoped(`${mount}/_assets/${first}/scripts/brew.js`)).body, script, "mounted browser asset");
        ok((await scoped(mount + "/_auth/login")).body.includes(`${mount}/_auth/register?`), "mounted account links");
        equal((await scoped("/")).status, 404, "exact host never falls through to wildcard");
        equal((await scoped(mount + "-other")).headers["x-app-version"], undefined, "prefix must end at a segment boundary");
        equal((await scoped("/", new URL("http://club.example"))).status, 200, "apex domain");
        equal((await scoped("/", new URL("http://other.club.example"))).headers["x-app-version"], first, "single tenant label");
        equal((await scoped("/", new URL("http://a.b.club.example"))).status, 404, "wildcard excludes multiple labels");
        const home = await send("GET", "/");
        equal(home.status, 200, "starter home");
        equal(home.headers["x-app-version"], first, "starter home release");
        const page = home.body;
        ok(page.includes(`/_assets/${first}/netwasm.browser.mjs`), "home loads its own release entry");
        ok(/script-src [^;]*blob:/.test(str(home.headers["content-security-policy"], "home policy")), "browser entry can load its adapter");
        for (const route of ["/_auth/login", "/_pay", "/api/results", `/_assets/${first}/netwasm.browser.mjs`]) {
          const other = await send("GET", route);
          const policy = str(other.headers["content-security-policy"], route);
          ok(!policy.includes("blob:"), `${route} keeps the default policy`);
        }
        const action = str(/action="(\/_actions\/coffee\?[^"]+)"/.exec(page)?.[1], "coffee form action").replaceAll("&amp;", "&");
        ok(action.includes(`version=${first}`), "form action pins the rendered release");
        const mountedAction = str(/action="([^"]+\/_actions\/coffee\?[^"]+)"/.exec(mounted.body)?.[1], "mounted action").replaceAll("&amp;", "&");
        equal(mountedAction, mount + action, "mounted form stays on the selected app");
        const vote = await send("POST", mountedAction, undefined, tenant);
        equal(vote.status, 200, "mounted submission");
        const voted = vote.body;
        ok(voted.includes("1 vote in total"), "starter shows the recorded vote");
        await asset(first);
        equal((await send("GET", `/_assets/${first}/scripts/missing.js`)).status, 404, "unknown asset");

        const updated = expectJson(await deploy(withMarker(component, "second")), 200, "deploy second release");
        version = str(updated["version"], "second version");
        ok(version !== first, "second release has a new version");
        equal(arr(updated["releases"], "releases").map((item, i) => str(obj(item, `release ${i}`)["version"], `release ${i}.version`)), [version, first], "release history");
        const staleApi = await send("GET", "/api/results", "application/json", origin, first);
        equal(staleApi.status, 409, "old island cannot read a new release");
        equal(staleApi.headers["x-app-conflict"], "release", "island can distinguish release changes from data conflicts");
        equal((await send("GET", "/api/results", "application/json", origin, version)).status, 200, "current island can read");
        const stale = await send("POST", action, "text/html");
        ok(!str(stale.headers["content-security-policy"], "error policy").includes("blob:"), "stale errors keep the default policy");
        equal(stale.status, 409, `stale submission ${stale.body.slice(0, 200)}`);
        ok(stale.body.includes("nothing was saved"), "stale submission explains that nothing was saved");
        equal(await results(), { coffee: 1, tea: 0, total: 1 }, "stale submission changes nothing");
        await asset(first);
        await asset(version);

        const restored = expectJson(await http.post(`${app}/rollback`, { version: first, expectedVersion: version }, { token }), 200, "roll back");
        equal(restored["version"], first, "rollback activates the first release");
        version = first;
        equal(await results(), { coffee: 1, tea: 0, total: 1 }, "rollback keeps poll results");
        const appsTab = await http.get(`/app/_/tabs/apps?projectId=${a.id}`, { headers: { cookie: `ts_session=${token}` } });
        expectStatus(appsTab, 200, "GET /app/_/tabs/apps");
        assertDialogContract(appsTab.text, `delete-app-${name}`, { kind: "confirm", size: "compact", confirmText: name, busyLabel: "Deleting app…" });
        assertDialogContract(appsTab.text, "create-app-drawer", { kind: "form", size: "panel", busyLabel: "Deploying app…" });
        ok(dialogMarkup(appsTab.text, `delete-app-${name}`).includes("stops answering right away"), "delete app says the address stops answering");
        ok(appsTab.text.includes("Roll back this app?"), "rollback asks with a title that matches its button");
        const member = new URLSearchParams({ email: `member-${version.slice(0, 8)}@example.com`, password: "correct-horse-battery-staple" }).toString();
        const signIn = async (mode: "register" | "login", form = member): Promise<string> => {
          const response = await new Promise<IncomingMessage>((resolve, reject) => {
            request(`${http.baseUrl}/_auth/${mode}`, {
              method: "POST",
              headers: { Host: origin.host, Origin: origin.origin, "Content-Type": "application/x-www-form-urlencoded", "Content-Length": String(form.length) },
              signal: AbortSignal.timeout(15_000),
            }, resolve).on("error", reject).end(form);
          });
          const body = await text(response);
          ok(response.statusCode === 302 || response.statusCode === 303, `app ${mode}: ${response.statusCode} ${body.slice(0, 200)}`);
          ok(response.headers["set-cookie"] !== undefined, `app ${mode} sets a session cookie`);
          return response.headers["set-cookie"].map((value) => value.split(";")[0]).join("; ");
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
        equal(created.map(({ id: _, ...spec }) => spec), [{ name: "main", environment: "production", service: "app", state: "pending" }], "one personal database awaiting its first write");
        const firstUser = await signIn("login");
        equal(await people(), person, "login keeps one person tenant");
        equal(await personal(), created, "login keeps the same personal database");
        const bound = expectJson(await http.post(`${app}/deploy`, { component: withMarker(component, "personal").toString("base64"), database: "@personal" }, { token }), 200, "deploy a personal release");
        version = str(bound["version"], "personal version");
        equal(obj(arr(bound["releases"], "personal releases")[0], "personal release")["database"], { name: "@personal", id: "@personal", readOnly: false }, "release binds each user to their personal database");
        equal(await results(), { coffee: 1, tea: 0, total: 1 }, "personal release keeps shared poll results");
        const mine = (cookie: string, method: "POST" | "GET" = "GET") => send(method, "/api/mine", undefined, origin, version, cookie);
        equal((await mine("")).status, 401, "a personal read requires sign-in");
        equal((await mine(firstUser, "POST")).body, "saved", "write in the first user's database");
        equal((await personal())[0]?.state, "ready", "first write activates the personal schema");
        const secondUser = await signIn("register", member.replace("member-", "other-"));
        const provisionBy = Date.now() + 5000;
        let other = await mine(secondUser);
        while (other.status === 503 && Date.now() < provisionBy) {
          await new Promise((resolve) => setTimeout(resolve, 50));
          other = await mine(secondUser);
        }
        equal(other.body, "empty", "the second user cannot see the first user's note");
        equal((await mine(secondUser, "POST")).body, "saved", "the same document id is available to another user");
        equal((await mine(firstUser)).body, "found", "the first user still sees their note");
        const removedPerson = str((await people()).find((id) => !person.includes(id)), "the second user's tenant");
        for (const db of await directoryOf(http, a.id, removedPerson, token)) {
          expectJson(await http.delete(`/projects/${a.id}/databases/${str(db["name"], "personal database")}`, { token }), 200, "delete the second user's database");
        }
        expectJson(await http.delete(`/projects/${a.id}/tenants/${removedPerson}`, { token }), 200, "delete the second user's tenant");
        ok((await mine(secondUser)).status !== 200, "a deleted personal tenant answers nothing");
        const returned = await signIn("login", member.replace("member-", "other-"));
        const renewBy = Date.now() + 5000;
        let renewed = await mine(returned);
        while (renewed.status === 503 && Date.now() < renewBy) {
          await new Promise((resolve) => setTimeout(resolve, 50));
          renewed = await mine(returned);
        }
        equal(renewed.body, "empty", "the account stays and starts with an empty personal database");
        equal((await mine(returned, "POST")).body, "saved", "the new personal database can be written");
        ok(!(await people()).includes(removedPerson) && (await people()).length === 2, "the personal tenant has a new ID");
        equal((await mine(firstUser)).body, "found", "the first user keeps their note");
        const rejected = expectJson(await deploy(component.subarray(0, 8)), 400, "deploy truncated starter");
        equal(rejected["code"], "invalid_app", "rejected release");
        equal(await results(), { coffee: 1, tea: 0, total: 1 }, "retained poll results");
        await asset(first);
        const invoked = expectJson(await http.post(`${app}/invoke`, { path: "/api/missing", body: "" }, { token }), 200, "admin invoke");
        equal([invoked["status"], invoked["version"]], [404, version], "invoke returns the app status and release");
        const staleInvoke = expectJson(await http.post(`${app}/invoke`, { path: "/api/missing", body: "", expectedVersion: "0".repeat(64) }, { token }), 409, "stale invoke");
        equal(staleInvoke["code"], "app_conflict", "stale release");
        const reader = expectJson(await http.post(`/projects/${a.id}/keys`, { name: "app-logs-reader", scopes: ["read"] }, { token }), 201, "create read key");
        const readKey = str(reader["secret"], "read key secret");
        expectStatus(await http.get(domains, { token: readKey }), 403, "project keys cannot manage app domains");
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
        await restorePlatformFeature(http, owner.token, userId, "apps");
        equal((await send("GET", "/api/results")).status, 403, "revocation stops the existing public app");
        await allowPlatformFeature(http, owner.token, userId, "apps");
        equal(await results(), { coffee: 1, tea: 0, total: 1 }, "reopening Apps retains the deployment and data");
      } finally {
        expectStatus(await http.delete(app, { token }), 200, "delete starter");
      }
      expectStatus(await http.get(`${app}/logs`, { token }), 404, "logs end with the app");
    } finally {
      await restorePlatformFeature(http, owner.token, userId, "apps").catch(() => undefined);
    }
    expectFeatureDisabled(await deploy(component), "deploy starter after the default is restored");
  });

  await step("app auth directory acts as an OpenID Connect issuer: per-app discovery and ES256 keys, PKCE S256 code flow, single-use codes, userinfo, introspection, revocation, step-up with prompt=login and max_age, rotating refresh tokens with reuse detection and offline_access, sid claims with durable back-channel logout tokens (including sessions pruned by newer sign-ins) and per-session status lookup, cross-app and console isolation, user disable and session revocation, narrow auth:users and auth:clients API key scopes, refresh idle and absolute expiry, client secret rotation, and signing-key rotation with overlap or emergency retirement", () => appAuthStep(ctx, starter));
}

export async function appPaymentsPhase(_ctx: Context, step: Step, starter = prepareStarter()): Promise<void> {
  await step("hosted app payments: multi-provider /_pay picker, currency filtering, provider switching, InfinitePay Pix /payment_check and Mercado Pago HMAC webhook", async () => {
    const result = await starter;
    if (result.status === "rejected") {
      throw result.reason;
    }
    const component = result.value;
    const payServer = await ServerProcess.create(resolveServerBinary());
    try {
      payServer.start();
      await payServer.waitUntilReady(startLimitMs);
      const payHttp = new HttpClient(payServer.baseUrl);
      const ownerMailSeen = new Set<string>();
      expectStatus(await payHttp.post("/auth/login/magic", { email: PLATFORM_OWNER_EMAIL }), 202, "owner magic link on pay server");
      const ownerMail = await waitForMail(payServer.mailDir, PLATFORM_OWNER_EMAIL, "Sign in to TerraScale", ownerMailSeen);
      const ownerAuth = expectJson(await payHttp.post("/auth/login/magic/verify", { token: linkToken(ownerMail, "/login/magic") }), 200, "owner sign in on pay server");
      const ownerToken = str(ownerAuth["token"], "pay owner token");
      const proj = expectJson(await payHttp.post("/projects", { name: "shop_proj" }, { token: ownerToken }), 201, "create shop project");
      const projId = str(proj["id"], "shop project id");

      const ipKeyFile = path.join(payServer.dataDir, "ip-key.txt");
      const mpKeyFile = path.join(payServer.dataDir, "mp-key.txt");
      const mpHookFile = path.join(payServer.dataDir, "mp-hook.txt");
      const polarKeyFile = path.join(payServer.dataDir, "polar-key.txt");
      const polarHookFile = path.join(payServer.dataDir, "polar-hook.txt");
      const paymentsFile = path.join(payServer.dataDir, "app-payments.json");
      await writeFile(ipKeyFile, serverLimits.infinitePayApiKey);
      await writeFile(mpKeyFile, serverLimits.mercadoPagoAccessToken);
      await writeFile(mpHookFile, serverLimits.mercadoPagoWebhookSecret);
      await writeFile(polarKeyFile, serverLimits.polarAccessToken);
      await writeFile(polarHookFile, serverLimits.polarWebhookSecret);
      await writeFile(paymentsFile, JSON.stringify([
        { projectId: projId, app: name, merchant: "pix", provider: "infinitepay", label: "InfinitePay", handle: serverLimits.infinitePayHandle, keyFile: ipKeyFile, apiBase: payServer.paymentProviders.baseUrl },
        { projectId: projId, app: name, merchant: "mp", provider: "mercadopago", label: "Mercado Pago", keyFile: mpKeyFile, webhookFile: mpHookFile, sandbox: true, apiBase: payServer.paymentProviders.baseUrl },
        { projectId: projId, app: name, merchant: "polar", provider: "polar", label: "Polar", keyFile: polarKeyFile, webhookFile: polarHookFile, productId: serverLimits.polarHobbyProductId, sandbox: true, apiBase: payServer.paymentProviders.baseUrl },
      ]));

      await payServer.restart({ TS_APP_PAYMENTS_FILE: paymentsFile });
      const deployed = expectJson(await payHttp.post(`/projects/${projId}/apps/${name}/deploy`, { component: component.toString("base64") }, { token: ownerToken }), 200, "deploy shop app");
      const version = str(deployed["version"], "shop version");
      const origin = new URL(str(deployed["url"], "shop url"));
      const appReq = (method: "GET" | "POST", route: string, body?: string, extraHeaders?: Record<string, string>) =>
        new Promise<{ status: number; headers: IncomingMessage["headers"]; body: string }>((resolve, reject) => {
          const headers: Record<string, string> = { Host: origin.host, ...extraHeaders };
          const req = request({ hostname: "127.0.0.1", port: Number(origin.port), path: route, method, headers }, async (res) => {
            try {
              resolve({ status: res.statusCode ?? 0, headers: res.headers, body: await text(res) });
            } catch (err) {
              reject(err);
            }
          });
          req.on("error", reject);
          if (body !== undefined) {
            req.write(body);
          }
          req.end();
        });

      const regBody = new URLSearchParams({ email: `buyer-${randomUUID().slice(0, 8)}@example.com`, password: "correct-horse-battery-staple" }).toString();
      const register = await appReq(
        "POST",
        "/_auth/register",
        regBody,
        { Origin: origin.origin, "Content-Type": "application/x-www-form-urlencoded", "Content-Length": String(Buffer.byteLength(regBody)) },
      );
      ok(register.status === 302 || register.status === 303, `register hosted app buyer: ${register.status} ${register.body.slice(0, 200)}`);
      const buyerCookie = (register.headers["set-cookie"] ?? []).map((c) => c.split(";")[0]).join("; ");

      const brlReview = await appReq("GET", `/_pay?page=${encodeURIComponent("/shop?ref=ord_pix&currency=brl")}&ref=ord_pix&version=${version}`, undefined, { Cookie: buyerCookie });
      equal(brlReview.status, 200, "BRL /_pay renders multi-provider picker");
      ok(brlReview.body.includes('data-provider="infinitepay"') && brlReview.body.includes('data-provider="mercadopago"') && brlReview.body.includes('data-provider="polar"'), "BRL checkout lists all three configured providers");
      ok(!brlReview.body.includes('data-provider="stripe"'), "unconfigured Stripe never appears on hosted app /_pay");
      const brlCsp = str(brlReview.headers["content-security-policy"], "BRL /_pay CSP");
      ok(brlCsp.includes("checkout.infinitepay.io") && brlCsp.includes("mercadopago.com.br") && brlCsp.includes("polar.sh") && !brlCsp.includes("checkout.stripe.com"), "CSP form-action includes only configured providers");

      const usdReview = await appReq("GET", `/_pay?page=${encodeURIComponent("/shop?ref=ord_usd&currency=usd")}&ref=ord_usd&version=${version}`, undefined, { Cookie: buyerCookie });
      equal(usdReview.status, 200, "USD /_pay filters out BRL-only InfinitePay");
      ok(!usdReview.body.includes('data-provider="infinitepay"') && usdReview.body.includes('data-provider="mercadopago"') && usdReview.body.includes('data-provider="polar"'), "USD checkout hides BRL-only InfinitePay");

      const startPix = await appReq(
        "POST",
        `/_pay?page=${encodeURIComponent("/shop?ref=ord_pix&currency=brl")}&ref=ord_pix&version=${version}`,
        new URLSearchParams({ merchant: "pix", amount: "2500", currency: "brl", mode: "infinitepay_test" }).toString(),
        { Origin: origin.origin, Cookie: buyerCookie, "Content-Type": "application/x-www-form-urlencoded" },
      );
      equal(startPix.status, 303, "POST /_pay with InfinitePay Pix redirects");
      ok(str(startPix.headers["location"], "InfinitePay redirect").includes("/mock-ip/"), "InfinitePay hosted app link URL");
      const appIpLink = payServer.paymentProviders.lastInfinitePayLink();
      ok(appIpLink !== undefined && appIpLink.amount === 2500, "InfinitePay hosted app link recorded");

      const ipHookPayload = JSON.stringify({
        order_nsu: appIpLink!.orderNsu,
        transaction_nsu: `apptx_${randomUUID().replaceAll("-", "")}`,
        invoice_slug: appIpLink!.slug,
        amount: 2500,
        paid_amount: 2500,
        capture_method: "pix",
      });
      equal((await appReq("POST", "/_pay/webhook/pix", ipHookPayload, { "Content-Type": "application/json" })).status, 204, "unpaid InfinitePay check ignored cleanly");
      equal((await appReq("GET", "/api/paid")).body, "", "order stays unfulfilled before /payment_check confirms paid");

      payServer.paymentProviders.markInfinitePayPaid(appIpLink!.orderNsu);
      equal((await appReq("POST", "/_pay/webhook/pix", ipHookPayload, { "Content-Type": "application/json" })).status, 204, "paid InfinitePay webhook fulfills order");
      equal((await appReq("GET", "/api/paid")).body, "ord_pix:infinitepay_test:2500:brl", "guest received and accepted InfinitePay Pix receipt");
      equal((await appReq("POST", "/_pay/webhook/pix", ipHookPayload, { "Content-Type": "application/json" })).status, 204, "duplicate InfinitePay webhook is idempotent");

      const startPolarFirst = await appReq(
        "POST",
        `/_pay?page=${encodeURIComponent("/shop?ref=ord_switch&currency=brl")}&ref=ord_switch&version=${version}`,
        new URLSearchParams({ merchant: "polar", amount: "2500", currency: "brl", mode: "polar_test" }).toString(),
        { Origin: origin.origin, Cookie: buyerCookie, "Content-Type": "application/x-www-form-urlencoded" },
      );
      equal(startPolarFirst.status, 303, "start unconfirmed order with Polar");
      const switchToMp = await appReq(
        "POST",
        `/_pay?page=${encodeURIComponent("/shop?ref=ord_switch&currency=brl")}&ref=ord_switch&version=${version}`,
        new URLSearchParams({ merchant: "mp", amount: "2500", currency: "brl", mode: "mercadopago_test" }).toString(),
        { Origin: origin.origin, Cookie: buyerCookie, "Content-Type": "application/x-www-form-urlencoded" },
      );
      equal(switchToMp.status, 303, "switch unconfirmed order to Mercado Pago");
      ok(str(switchToMp.headers["location"], "Mercado Pago redirect").includes("/mock-mp/sandbox/"), "Mercado Pago sandbox preference URL");
      const appMpPref = payServer.paymentProviders.lastMercadoPagoPreference();
      ok(appMpPref !== undefined && appMpPref.amount === 25, "Mercado Pago hosted app preference recorded");
      const appMpPaymentId = String(Math.floor(100_000_000 + Math.random() * 899_999_999));
      payServer.paymentProviders.registerMercadoPagoPayment(appMpPaymentId, appMpPref!.externalReference, 25, "BRL", "approved");
      const mpTs = String(Math.floor(Date.now() / 1000));
      const mpReqId = `app-mp-${randomUUID().slice(0, 8)}`;
      const mpSig = createHmac("sha256", serverLimits.mercadoPagoWebhookSecret).update(`id:${appMpPaymentId};request-id:${mpReqId};ts:${mpTs};`).digest("hex");
      const mpPayload = JSON.stringify({ type: "payment", action: "payment.created", data: { id: appMpPaymentId } });
      equal((await appReq("POST", `/_pay/webhook/mp?data.id=${appMpPaymentId}&type=payment`, mpPayload, { "Content-Type": "application/json", "x-signature": `ts=${mpTs},v1=${mpSig}`, "x-request-id": mpReqId })).status, 204, "Mercado Pago hosted app webhook fulfills switched order");
      equal((await appReq("GET", "/api/paid")).body, "ord_switch:mercadopago_test:2500:brl", "guest received and accepted Mercado Pago receipt after provider switch");
    } finally {
      await payServer.stop();
    }
  });
}
