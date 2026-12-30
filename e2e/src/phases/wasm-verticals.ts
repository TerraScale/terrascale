import { randomUUID } from "node:crypto";
import fs from "node:fs";
import { rename, writeFile } from "node:fs/promises";
import path from "node:path";
import { arr, equal, obj, ok, str, type JsonObject } from "../assert.ts";
import type { Context } from "../context.ts";
import { CustomHostnamesMock } from "../custom-hostnames.ts";
import { expectJson, expectStatus, HttpClient } from "../http.ts";
import { linkToken, waitForMail } from "../mail.ts";
import type { Step } from "../runner.ts";
import { startProbedServer } from "../server-probe.ts";
import { PLATFORM_OWNER_EMAIL } from "../server.ts";
import {
  deployWasmRelease,
  parseJsonReply,
  sendToApp,
  sha256Hex,
  withWasmMarker,
} from "../wasm-fixtures.ts";
import { prepareVerticalFixtures, type VerticalFixtures } from "./wasm-verticals-fixtures.ts";

const suiteWildcard = "*.suite.example";

type TenantInfo = { readonly id: string; readonly externalId: string; readonly host: URL };

function manifestFor(name: "shell" | "retail" | "garage", mountPath: string): JsonObject {
  const withData = name !== "shell";
  return {
    abi: 2,
    name,
    wire: "json",
    instances: "long-lived",
    tenancy: { required: true, feature: name },
    exposes: ["handle_tool"],
    limits: { memoryMb: 128, timeoutMs: 20_000, concurrency: 16 },
    databases: withData
      ? { main: { name: "verticals", scope: "tenant", tenantField: "tenant_id", access: "write" } }
      : {},
    buckets: withData
      ? { files: { name: "uploads", scope: "tenant", access: "write" } }
      : {},
    routes: [{ host: suiteWildcard, path: mountPath, tenant: "subdomain", reserved: ["www"] }],
    sharedAssets: [{ bundle: "theme", path: "/assets" }],
  };
}

function cookiePair(headers: Record<string, string | string[] | undefined>): string {
  const raw = headers["set-cookie"];
  const list = Array.isArray(raw) ? raw : typeof raw === "string" ? [raw] : [];
  const found = list.find((entry) => entry.startsWith("ts-local-app=") || entry.startsWith("__Host-ts-app="));
  ok(found !== undefined, "shared app session cookie missing from Set-Cookie header");
  return found.split(";")[0] ?? "";
}

function compiledModules(dataDir: string): string[] {
  const dir = path.join(dataDir, "wasmtime-cache");
  return fs.readdirSync(dir).filter(name => name.endsWith(".cwasm")).sort().map(name =>
    `${name}:${fs.statSync(path.join(dir, name), { bigint: true }).ino}`);
}

async function requireFixtures(pending: Promise<PromiseSettledResult<VerticalFixtures>>): Promise<VerticalFixtures> {
  const result = await pending;
  if (result.status === "rejected") {
    throw new Error(`failed to build vertical wasm fixtures: ${result.reason instanceof Error ? result.reason.message : String(result.reason)}`);
  }
  return result.value;
}

async function bootstrapOwner(http: HttpClient, mailDir: string): Promise<{ readonly token: string; readonly userId: string }> {
  const seen = new Set<string>();
  expectStatus(await http.post("/auth/login/magic", { email: PLATFORM_OWNER_EMAIL }), 202, "request owner magic link");
  const mail = await waitForMail(mailDir, PLATFORM_OWNER_EMAIL, "Sign in to TerraScale", seen);
  const auth = expectJson(await http.post("/auth/login/magic/verify", { token: linkToken(mail, "/login/magic") }), 200, "verify owner magic link");
  return {
    token: str(auth["token"], "owner token"),
    userId: str(obj(auth["user"], "owner user")["id"], "owner user id"),
  };
}

async function writeRouteFile(dataDir: string, routes: readonly object[]): Promise<void> {
  const file = path.join(dataDir, "app-routes.json");
  await writeFile(`${file}.new`, JSON.stringify(routes));
  await rename(`${file}.new`, file);
}

async function waitForApp(baseUrl: string, host: URL, route: string, expectedVersion: string, headers: Readonly<Record<string, string>> = {}): Promise<void> {
  const deadline = Date.now() + 8_000;
  let lastStatus = 0;
  let lastVersion = "";
  while (Date.now() < deadline) {
    const reply = await sendToApp(baseUrl, host, "GET", route, { headers });
    lastStatus = reply.status;
    lastVersion = reply.status === 200 ? String(parseJsonReply(reply, 200, "route ready")["version"]) : "";
    if (reply.status === 200 && lastVersion === expectedVersion) {
      return;
    }
    await new Promise((resolve) => setTimeout(resolve, 100));
  }
  throw new Error(`${host.hostname}${route} did not serve version ${expectedVersion} within 8000ms (last status ${lastStatus}, version ${lastVersion || "none"})`);
}

async function setFeature(http: HttpClient, token: string, projectId: string, key: string, enabled: boolean, tenantId?: string): Promise<void> {
  const body = tenantId === undefined ? { enabled } : { enabled, tenantId };
  const reply = await http.send("PUT", `/projects/${projectId}/auth/features/${key}`, { token, json: body });
  ok(reply.status === 204 || reply.status === 200, `set feature ${key}${tenantId ? ` for tenant ${tenantId}` : ""} failed with HTTP ${reply.status}: ${reply.text.slice(0, 200)}`);
}

async function uploadSharedTheme(
  http: HttpClient,
  token: string,
  projectId: string,
  css: string,
): Promise<{ readonly shortDigest: string; readonly fullDigest: string }> {
  const content = Buffer.from(css, "utf8");
  const fullDigest = sha256Hex(content);
  const base = `/projects/${projectId}/asset-bundles/theme`;
  const putBlob = await http.send("PUT", `${base}/blobs/${fullDigest}`, {
    token,
    body: content,
    contentType: "application/octet-stream",
  });
  ok(
    putBlob.status === 200 || putBlob.status === 201 || putBlob.status === 204,
    `upload shared theme blob failed at PUT ${base}/blobs/${fullDigest} (HTTP ${putBlob.status}): ${putBlob.text.slice(0, 200)}`,
  );
  const publish = await http.post(`${base}/versions`, {
    assets: [{ path: "theme.css", sha256: fullDigest, contentType: "text/css; charset=utf-8", bytes: content.length }],
  }, { token });
  ok(
    publish.status === 200 || publish.status === 201,
    `publish shared theme bundle failed at POST ${base}/versions (HTTP ${publish.status}): ${publish.text.slice(0, 200)}`,
  );
  return { shortDigest: str(obj(publish.body, "bundle")["shortVersion"], "theme short version"), fullDigest };
}

async function pinTenantVersion(http: HttpClient, token: string, projectId: string, app: string, tenantId: string, version: string): Promise<void> {
  const route = `/projects/${projectId}/apps/${app}/pins/${tenantId}`;
  const reply = await http.send("PUT", route, { token, json: { version } });
  ok(reply.status === 200 || reply.status === 204, `pin ${app} for tenant ${tenantId} to ${version.slice(0, 12)} failed at PUT ${route} (HTTP ${reply.status}): ${reply.text.slice(0, 200)}`);
}

async function clearTenantPin(http: HttpClient, token: string, projectId: string, app: string, tenantId: string): Promise<void> {
  const route = `/projects/${projectId}/apps/${app}/pins/${tenantId}`;
  const reply = await http.delete(route, { token });
  ok(reply.status === 200 || reply.status === 204, `clear pin on ${app} for tenant ${tenantId} failed at DELETE ${route} (HTTP ${reply.status}): ${reply.text.slice(0, 200)}`);
}

function isDeniedOrMissing(value: JsonObject): boolean {
  if (value["ok"] === false) {
    return true;
  }
  return value["result"] === null;
}

export async function wasmVerticalsPhase(_ctx: Context, step: Step, fixturePromise = prepareVerticalFixtures()): Promise<void> {
  const dns = await CustomHostnamesMock.start();
  const serverEnv: Record<string, string> = { TS_E2E_DNS: dns.baseUrl };
  const server = await startProbedServer(async () => serverEnv);
  try {
    const http = new HttpClient(server.baseUrl);
    const owner = await bootstrapOwner(http, server.mailDir);

    const project = expectJson(await http.post("/projects", { name: "wasm_verticals" }, { token: owner.token }), 201, "create verticals project");
    const projectId = str(project["id"], "verticals project id");
    expectStatus(await http.post(`/projects/${projectId}/databases`, { name: "verticals" }, { token: owner.token }), 201, "create shared tenant-scoped database");
    for (const name of ["orders", "jobs"]) {
      expectStatus(await http.post(`/projects/${projectId}/databases/verticals/collections`, {
        name, mode: "Hybrid",
        fields: [{ name: "tenant_id", type: "Text", required: true }],
        indexes: [{ name: "by_tenant", fields: ["tenant_id"] }],
      }, { token: owner.token }), 201, "create app collection");
    }
    expectStatus(await http.post(`/projects/${projectId}/buckets`, { name: "uploads" }, { token: owner.token }), 201, "create tenant-scoped bucket");
    expectJson(
      await http.send("PUT", `/projects/${projectId}/tenancy`, {
        token: owner.token,
        json: { types: [{ key: "org", label: "Organization", fields: [], databases: [] }] },
      }),
      200,
      "configure org tenancy type",
    );

    const makeTenant = async (slug: string, host?: URL): Promise<TenantInfo> => {
      const created = expectJson(
        await http.post(`/projects/${projectId}/tenants`, { type: "org", displayName: slug, externalId: slug, slug }, { token: owner.token }),
        200,
        `create tenant ${slug}`,
      );
      return {
        id: str(created["id"], `${slug} tenant id`),
        externalId: slug,
        host: host ?? new URL(`http://${slug}.suite.example`),
      };
    };

    const customHost = new URL(`http://acme.e2e-${randomUUID().slice(0, 8)}.com`);
    const alpha = await makeTenant("alpha");
    const beta = await makeTenant("beta");
    const customTenant = await makeTenant("custom", customHost);
    const unlicensed = await makeTenant("nolicense");

    for (const feature of ["shell", "retail", "garage"]) {
      await setFeature(http, owner.token, projectId, feature, false);
      await setFeature(http, owner.token, projectId, feature, true, alpha.id);
      await setFeature(http, owner.token, projectId, feature, true, beta.id);
      await setFeature(http, owner.token, projectId, feature, true, customTenant.id);
    }
    await setFeature(http, owner.token, projectId, "shell", true, unlicensed.id);

    const fixtures = await requireFixtures(fixturePromise);
    let shellVersion = "";
    let retailV1 = "";
    let retailV2 = "";
    let garageVersion = "";
    let sessionCookie = "";
    let sessionUserId = "";
    let alphaOrderId = "";
    let alphaCursor = "";
    const alphaFileKey = "invoices/a-secret.txt";
    const alphaFileBody = Buffer.from(`tenant-alpha-invoice-${randomUUID().slice(0, 8)}`, "utf8");

    await step("mount shell (TS), retail (Go) and garage (Rust) on one wildcard host with shared session, custom domain, and 404 feature gate", async () => {
      const [shell, retail, garage] = await Promise.all([
        deployWasmRelease(http, owner.token, projectId, "shell", fixtures.shell.bytes, manifestFor("shell", "/")),
        deployWasmRelease(http, owner.token, projectId, "retail", fixtures.retail.bytes, manifestFor("retail", "/retail")),
        deployWasmRelease(http, owner.token, projectId, "garage", fixtures.garage.bytes, manifestFor("garage", "/garage")),
      ]);
      shellVersion = shell.version;
      retailV1 = retail.version;
      garageVersion = garage.version;

      await writeRouteFile(server.dataDir, [
        { host: suiteWildcard, path: "/", projectId, app: "shell", tenant: "subdomain", reserved: ["www"] },
        { host: suiteWildcard, path: "/retail", projectId, app: "retail", tenant: "subdomain", reserved: ["www"] },
        { host: suiteWildcard, path: "/garage", projectId, app: "garage", tenant: "subdomain", reserved: ["www"] },
      ]);

      await Promise.all([
        waitForApp(http.baseUrl, alpha.host, "/health", shellVersion),
        waitForApp(http.baseUrl, alpha.host, "/retail/health", retailV1),
        waitForApp(http.baseUrl, alpha.host, "/garage/health", garageVersion),
      ]);

      const domainResp = expectJson(
        await http.post(`/projects/${projectId}/app-domains`, {
          host: customHost.hostname,
          path: "/",
          app: "shell",
          tenantId: customTenant.id,
        }, { token: owner.token }),
        201,
        "link custom domain to tenant custom",
      );
      const record = obj(domainResp["verification"], "custom domain DNS TXT challenge");
      dns.txt.set(str(record["name"], "TXT record name"), str(record["value"], "TXT record value"));
      expectJson(
        await http.post(`/projects/${projectId}/app-domains/${str(domainResp["id"], "domain id")}/verify`, {}, { token: owner.token }),
        200,
        "verify custom domain TXT record",
      );
      await waitForApp(http.baseUrl, customTenant.host, "/health", shellVersion);

      const customInfo = parseJsonReply(await sendToApp(http.baseUrl, customTenant.host, "GET", "/health"), 200, "custom domain shell health");
      equal(obj(customInfo["tenant"], "custom domain tenant")["externalId"], customTenant.externalId, "custom domain must resolve linked tenant");

      const reservedReply = await sendToApp(http.baseUrl, new URL("http://www.suite.example"), "GET", "/health");
      ok(reservedReply.status >= 400, `reserved subdomain www must not serve tenant app (got HTTP ${reservedReply.status})`);

      const register = await sendToApp(http.baseUrl, alpha.host, "POST", "/_auth/register", {
        headers: { "Content-Type": "application/x-www-form-urlencoded", Origin: alpha.host.origin },
        body: new URLSearchParams({ email: "user@alpha.example", password: "StrongPassword!123" }).toString(),
      });
      equal(register.status, 303, `shared session register failed (HTTP ${register.status}): ${register.body.slice(0, 200)}`);
      sessionCookie = cookiePair(register.headers);

      const expectedApps = [
        { route: "/health", app: "shell", version: shellVersion },
        { route: "/retail/health", app: "retail", version: retailV1 },
        { route: "/garage/health", app: "garage", version: garageVersion },
      ] as const;
      for (const entry of expectedApps) {
        const reply = parseJsonReply(
          await sendToApp(http.baseUrl, alpha.host, "GET", entry.route, { headers: { Cookie: sessionCookie } }),
          200,
          `shared session on ${entry.app} (${entry.route})`,
        );
        equal(reply["app"], entry.app, `route ${entry.route} served wrong app`);
        equal(reply["version"], entry.version, `route ${entry.route} served wrong version`);
        equal(obj(reply["tenant"], `${entry.app} tenant`)["externalId"], alpha.externalId, `${entry.app} resolved wrong tenant on subdomain`);
        const userId = str(obj(reply["user"], `${entry.app} shared session user`)["id"], `${entry.app} user.id`);
        if (sessionUserId === "") {
          sessionUserId = userId;
        } else {
          equal(userId, sessionUserId, `shared session user differed between shell and ${entry.app}`);
        }
      }

      const betaHealth = parseJsonReply(await sendToApp(http.baseUrl, beta.host, "GET", "/retail/health"), 200, "beta tenant retail health");
      equal(obj(betaHealth["tenant"], "beta tenant")["externalId"], beta.externalId, "beta subdomain resolved wrong tenant");

      const deniedRetail = await sendToApp(http.baseUrl, unlicensed.host, "GET", "/retail/health");
      equal(deniedRetail.status, 404, `tenant without retail feature must receive 404 before Wasm runs (got HTTP ${deniedRetail.status})`);
      const deniedGarage = await sendToApp(http.baseUrl, unlicensed.host, "GET", "/garage/health");
      equal(deniedGarage.status, 404, `tenant without garage feature must receive 404 before Wasm runs (got HTTP ${deniedGarage.status})`);
    });

    await step("isolate tenant rows and files against direct reads and hostile inputs", async () => {
      const insert1 = parseJsonReply(
        await sendToApp(http.baseUrl, alpha.host, "POST", "/retail/orders", {
          headers: { "Content-Type": "application/json", Cookie: sessionCookie },
          body: JSON.stringify({ data: { title: "alpha-order-1" } }),
        }),
        200,
        "alpha retail insert order 1",
      );
      alphaOrderId = str(obj(insert1["result"], "alpha order 1")["id"], "alpha order 1 id");
      parseJsonReply(
        await sendToApp(http.baseUrl, alpha.host, "POST", "/retail/orders", {
          headers: { "Content-Type": "application/json", Cookie: sessionCookie },
          body: JSON.stringify({ data: { title: "alpha-order-2" } }),
        }),
        200,
        "alpha retail insert order 2",
      );
      const paged = parseJsonReply(
        await sendToApp(http.baseUrl, alpha.host, "GET", "/retail/orders?limit=1", { headers: { Cookie: sessionCookie } }),
        200,
        "alpha retail page 1 for cursor",
      );
      alphaCursor = str(obj(paged["result"], "alpha page 1")["nextCursor"], "alpha pagination cursor");

      parseJsonReply(
        await sendToApp(http.baseUrl, alpha.host, "POST", `/retail/files?key=${encodeURIComponent(alphaFileKey)}`, {
          headers: { "Content-Type": "text/plain", Cookie: sessionCookie },
          body: alphaFileBody,
        }),
        200,
        "alpha retail file upload",
      );

      parseJsonReply(
        await sendToApp(http.baseUrl, alpha.host, "POST", "/garage/jobs", {
          headers: { "Content-Type": "application/json", Cookie: sessionCookie },
          body: JSON.stringify({ data: { title: "alpha-job-1" } }),
        }),
        200,
        "alpha garage insert job",
      );
      parseJsonReply(
        await sendToApp(http.baseUrl, alpha.host, "POST", "/garage/files?key=wo-alpha.txt", {
          headers: { "Content-Type": "text/plain", Cookie: sessionCookie },
          body: Buffer.from("alpha-garage-file", "utf8"),
        }),
        200,
        "alpha garage file upload",
      );

      const betaOrders = parseJsonReply(await sendToApp(http.baseUrl, beta.host, "GET", "/retail/orders"), 200, "beta lists retail orders");
      equal(arr(obj(betaOrders["result"], "beta orders page")["items"], "beta orders items").length, 0, "beta saw alpha retail rows");

      const betaFiles = parseJsonReply(await sendToApp(http.baseUrl, beta.host, "GET", "/retail/files-list"), 200, "beta lists retail files");
      equal(arr(obj(betaFiles["result"], "beta files page")["items"], "beta files items").length, 0, "beta saw alpha retail files");

      const betaGarageJobs = parseJsonReply(await sendToApp(http.baseUrl, beta.host, "GET", "/garage/jobs"), 200, "beta lists garage jobs");
      equal(arr(obj(betaGarageJobs["result"], "beta jobs page")["items"], "beta jobs items").length, 0, "beta saw alpha garage rows");

      const betaGarageFiles = parseJsonReply(await sendToApp(http.baseUrl, beta.host, "GET", "/garage/files-list"), 200, "beta lists garage files");
      equal(arr(obj(betaGarageFiles["result"], "beta garage files page")["items"], "beta garage files items").length, 0, "beta saw alpha garage files");

      const probe = parseJsonReply(
        await sendToApp(http.baseUrl, beta.host, "POST", "/retail/probe-isolation", {
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify({
            docId: alphaOrderId,
            cursor: alphaCursor,
            fileKey: alphaFileKey,
            otherTenantId: alpha.id,
          }),
        }),
        200,
        "beta hostile isolation probe",
      );

      ok(isDeniedOrMissing(obj(probe["dbGet"], "dbGet probe")), "hostile db get with tenant A id leaked a row to tenant B");
      const cursorProbe = obj(probe["dbCursor"], "dbCursor probe");
      if (cursorProbe["ok"] === true) {
        const leaked = arr(obj(cursorProbe["result"], "dbCursor result")["items"], "dbCursor items");
        ok(!JSON.stringify(leaked).includes("alpha-order"), "hostile db query with tenant A cursor leaked tenant A rows to tenant B");
      }
      equal(obj(probe["dbInsertForged"], "dbInsertForged probe")["ok"], false, "forged tenant_id in insert body was not refused");
      equal(obj(probe["dbUpdateOther"], "dbUpdateOther probe")["ok"], false, "update targeting tenant A doc id succeeded for tenant B");
      equal(obj(probe["dbDeleteOther"], "dbDeleteOther probe")["ok"], false, "delete targeting tenant A doc id succeeded for tenant B");
      const opTenant = obj(probe["dbOpTenant"], "dbOpTenant probe");
      equal(opTenant["ok"], false, "ts_db op tenant must be forbidden when tenancy.required is true");
      equal(obj(opTenant["error"], "dbOpTenant error")["code"], "forbidden", "ts_db op tenant error code must be forbidden");
      equal(obj(probe["dbInclude"], "dbInclude probe")["ok"], false, "include must be refused on shared tenant-scoped database");
      equal(obj(probe["fileGet"], "fileGet probe")["ok"], false, "hostile file get with tenant A key succeeded for tenant B");
      ok(isDeniedOrMissing(obj(probe["fileHead"], "fileHead probe")), "hostile file head with tenant A key leaked metadata to tenant B");
      equal(obj(probe["fileTraversal"], "fileTraversal probe")["ok"], false, "file key traversal escaping tenant prefix succeeded");

      const stillThere = await sendToApp(http.baseUrl, alpha.host, "GET", `/retail/files?key=${encodeURIComponent(alphaFileKey)}`, {
        headers: { Cookie: sessionCookie },
      });
      equal(stillThere.status, 200, "tenant B probe deleted or corrupted tenant A file");
      ok(stillThere.bytes.equals(alphaFileBody), "tenant A file contents changed after tenant B hostile delete probe");
    });

    await step("read registry, invoke exposed handle_tool in-process with user and tenant, and stop recursion at depth limit", async () => {
      const regReply = parseJsonReply(
        await sendToApp(http.baseUrl, alpha.host, "GET", "/registry", { headers: { Cookie: sessionCookie } }),
        200,
        "shell reads in-process app registry",
      );
      const apps = arr(obj(regReply["result"], "registry result")["apps"], "registry apps").map((entry) => obj(entry, "registry app"));
      for (const expected of ["shell", "retail", "garage"]) {
        const found = apps.find((entry) => entry["app"] === expected);
        ok(found !== undefined, `registry for tenant alpha is missing ${expected}`);
        ok(arr(found["menu"], `${expected} menu`).length >= 1, `${expected} describe_manifest menu missing from registry`);
        ok(arr(found["permissions"], `${expected} permissions`).length >= 1, `${expected} describe_manifest permissions missing from registry`);
        ok(arr(found["tools"], `${expected} tools`).length >= 1, `${expected} describe_manifest tools missing from registry`);
      }

      const apiRegistry = expectJson(await http.get(`/projects/${projectId}/apps/registry?tenant=${encodeURIComponent(alpha.externalId)}`, { token: owner.token }), 200, "GET /apps/registry endpoint");
      ok(arr(apiRegistry["apps"], "API registry apps").length >= 3, "project apps registry endpoint did not list all three apps");

      const unlicensedReg = parseJsonReply(await sendToApp(http.baseUrl, unlicensed.host, "GET", "/registry"), 200, "unlicensed tenant registry");
      const unlicensedApps = arr(obj(unlicensedReg["result"], "unlicensed registry result")["apps"], "unlicensed registry apps")
        .map((entry) => str(obj(entry, "unlicensed app")["app"], "app name"));
      ok(!unlicensedApps.includes("retail") && !unlicensedApps.includes("garage"), `registry leaked disabled apps to unlicensed tenant: ${unlicensedApps.join(", ")}`);

      const callRetail = parseJsonReply(
        await sendToApp(http.baseUrl, alpha.host, "POST", "/call", {
          headers: { "Content-Type": "application/json", Cookie: sessionCookie },
          body: JSON.stringify({ app: "retail", export: "handle_tool", payload: { op: "read_order", id: alphaOrderId } }),
        }),
        200,
        "shell calls retail.handle_tool",
      );
      const retailOut = obj(obj(callRetail["result"], "retail call result")["result"], "retail handle_tool result");
      equal(retailOut["ok"], true, "retail.handle_tool failed reading caller tenant order");
      equal(obj(retailOut["caller"], "retail caller")["app"], "shell", "retail did not receive caller.app=shell");
      equal(obj(retailOut["user"], "retail user")["id"], sessionUserId, "retail did not preserve caller session user");
      equal(obj(retailOut["tenant"], "retail tenant")["externalId"], alpha.externalId, "retail did not preserve caller tenant");
      equal(obj(retailOut["doc"], "retail order doc")["id"], alphaOrderId, "retail did not read tenant A order with its own DB binding");

      const callGarage = parseJsonReply(
        await sendToApp(http.baseUrl, alpha.host, "POST", "/call", {
          headers: { "Content-Type": "application/json", Cookie: sessionCookie },
          body: JSON.stringify({ app: "garage", export: "handle_tool", payload: { op: "echo", ping: "ok" } }),
        }),
        200,
        "shell calls garage.handle_tool",
      );
      const garageOut = obj(obj(callGarage["result"], "garage call result")["result"], "garage handle_tool result");
      equal(obj(garageOut["caller"], "garage caller")["app"], "shell", "garage did not receive caller.app=shell");
      equal(obj(garageOut["user"], "garage user")["id"], sessionUserId, "garage did not preserve caller session user");
      equal(obj(garageOut["tenant"], "garage tenant")["externalId"], alpha.externalId, "garage did not preserve caller tenant");

      const blockedExport = await sendToApp(http.baseUrl, alpha.host, "POST", "/call", {
        headers: { "Content-Type": "application/json", Cookie: sessionCookie },
        body: JSON.stringify({ app: "retail", export: "handle", payload: {} }),
      });
      ok(blockedExport.status === 403 || blockedExport.status === 400, `calling unexposed export handle must be refused (got HTTP ${blockedExport.status})`);

      const blockedTenantApp = await sendToApp(http.baseUrl, unlicensed.host, "POST", "/call", {
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ app: "retail", export: "handle_tool", payload: { op: "echo" } }),
      });
      ok(blockedTenantApp.status === 403 || blockedTenantApp.status === 404, `unlicensed tenant must not call retail.handle_tool (got HTTP ${blockedTenantApp.status})`);

      const recurse = parseJsonReply(
        await sendToApp(http.baseUrl, alpha.host, "POST", "/recurse", {
          headers: { "Content-Type": "application/json", Cookie: sessionCookie },
          body: JSON.stringify({ target: "retail", nextApp: "garage" }),
        }),
        200,
        "recursive ts_app_call stops at depth limit",
      );
      let recOut = obj(recurse["result"], "recursion outer result");
      for (let depth = 0; depth < 4 && recOut["result"] !== undefined; depth++) {
        recOut = obj(recOut["result"], "nested call result");
      }
      equal(recOut["stopped"], true, "recursion did not stop at MaxCallDepth");
      equal(obj(recOut["error"], "recursion error")["code"], "limit_exceeded", "recursion stop error code must be limit_exceeded");
      ok(arr(recOut["chain"], "recursion chain").length <= 5, `recursion exceeded MaxCallDepth=4: ${JSON.stringify(recOut["chain"])}`);
    });

    await step("deploy retail with zero failures on sibling apps, pin tenant B to new release, then promote to all", async () => {
      let stopTraffic = false;
      let shellHits = 0;
      let garageHits = 0;
      let retailHits = 0;
      const failures: string[] = [];

      const pump = async (label: string, route: string, onHit: () => void): Promise<void> => {
        while (!stopTraffic) {
          onHit();
          try {
            const reply = await sendToApp(http.baseUrl, alpha.host, "GET", route, { timeoutMs: 8_000 });
            if (reply.status !== 200) {
              failures.push(`${label} HTTP ${reply.status}`);
            }
          } catch (error) {
            failures.push(`${label} ${error instanceof Error ? error.message : String(error)}`);
          }
          await new Promise((resolve) => setTimeout(resolve, 20));
        }
      };

      const traffic = Promise.all([
        pump("shell", "/health", () => { shellHits += 1; }),
        pump("garage", "/garage/health", () => { garageHits += 1; }),
        pump("retail", "/retail/health", () => { retailHits += 1; }),
      ]);
      try {
        const deployedV2 = await deployWasmRelease(
          http,
          owner.token,
          projectId,
          "retail",
          withWasmMarker(fixtures.retail.bytes, "retail-v2"),
          manifestFor("retail", "/retail"),
          { expectedVersion: retailV1 },
        );
        retailV2 = deployedV2.version;
        ok(retailV2 !== retailV1, "retail v2 must have a distinct version digest");
        await waitForApp(http.baseUrl, alpha.host, "/retail/health", retailV2);
      } finally {
        stopTraffic = true;
        await traffic;
      }
      ok(shellHits >= 5 && garageHits >= 5 && retailHits >= 5, `expected concurrent traffic during deploy (shell=${shellHits}, garage=${garageHits}, retail=${retailHits})`);
      equal(failures.length, 0, `deploy caused failed requests: ${failures.slice(0, 5).join("; ")}`);

      expectJson(
        await http.post(`/projects/${projectId}/apps/retail/rollback`, { version: retailV1, expectedVersion: retailV2 }, { token: owner.token }),
        200,
        "set active retail back to v1 for tenant pin test",
      );
      await waitForApp(http.baseUrl, alpha.host, "/retail/health", retailV1);

      await pinTenantVersion(http, owner.token, projectId, "retail", beta.id, retailV2);
      await waitForApp(http.baseUrl, beta.host, "/retail/health", retailV2);
      const alphaPinned = parseJsonReply(await sendToApp(http.baseUrl, alpha.host, "GET", "/retail/health"), 200, "alpha stays on retail v1");
      equal(alphaPinned["version"], retailV1, "tenant A must remain on retail v1 while tenant B is pinned to v2");
      const betaPinned = parseJsonReply(await sendToApp(http.baseUrl, beta.host, "GET", "/retail/health"), 200, "beta pinned to retail v2");
      equal(betaPinned["version"], retailV2, "tenant B must serve pinned retail v2");

      expectJson(
        await http.post(`/projects/${projectId}/apps/retail/rollback`, { version: retailV2, expectedVersion: retailV1 }, { token: owner.token }),
        200,
        "release retail v2 to all tenants",
      );
      await clearTenantPin(http, owner.token, projectId, "retail", beta.id);
      await waitForApp(http.baseUrl, alpha.host, "/retail/health", retailV2);
      await waitForApp(http.baseUrl, beta.host, "/retail/health", retailV2);
    });

    await step("update shared theme bundle across all three apps without a Wasm deploy", async () => {
      const cssV1 = ":root { --brand: #111111; }\n";
      const cssV2 = ":root { --brand: #2255ff; }\n";
      const themeV1 = await uploadSharedTheme(http, owner.token, projectId, cssV1);

      const themeRoutes = [
        { route: "/theme", version: shellVersion, app: "shell" },
        { route: "/retail/theme", version: retailV2, app: "retail" },
        { route: "/garage/theme", version: garageVersion, app: "garage" },
      ] as const;

      for (const entry of themeRoutes) {
        const reply = await sendToApp(http.baseUrl, alpha.host, "GET", entry.route);
        equal(reply.status, 200, `${entry.app} GET ${entry.route}`);
        equal(parseJsonReply(await sendToApp(http.baseUrl, alpha.host, "GET", entry.route.replace("/theme", "/health")), 200, "theme release")["version"], entry.version, `${entry.app} Wasm version must stay unchanged`);
        ok(reply.body.includes(`/assets/v/${themeV1.shortDigest}/theme.css`), `${entry.app} did not link shared theme v1 (${themeV1.shortDigest}): ${reply.body.slice(0, 200)}`);
      }

      const assetV1 = await sendToApp(http.baseUrl, alpha.host, "GET", `/assets/v/${themeV1.shortDigest}/theme.css`);
      equal(assetV1.status, 200, "shared theme v1 versioned URL");
      equal(assetV1.body, cssV1, "shared theme v1 CSS content");
      ok(String(assetV1.headers["cache-control"] ?? "").includes("immutable"), "versioned shared asset must be immutable");

      const themeV2 = await uploadSharedTheme(http, owner.token, projectId, cssV2);
      ok(themeV2.shortDigest !== themeV1.shortDigest, "shared theme v2 digest must differ from v1");

      for (const entry of themeRoutes) {
        const reply = await sendToApp(http.baseUrl, alpha.host, "GET", entry.route);
        equal(reply.status, 200, `${entry.app} GET ${entry.route} after theme v2`);
        equal(parseJsonReply(await sendToApp(http.baseUrl, alpha.host, "GET", entry.route.replace("/theme", "/health")), 200, "theme release")["version"], entry.version, `${entry.app} Wasm version must not change on shared theme deploy`);
        ok(reply.body.includes(`/assets/v/${themeV2.shortDigest}/theme.css`), `${entry.app} did not pick up shared theme v2 (${themeV2.shortDigest}): ${reply.body.slice(0, 200)}`);
      }

      const oldStillReachable = await sendToApp(http.baseUrl, alpha.host, "GET", `/assets/v/${themeV1.shortDigest}/theme.css`);
      equal(oldStillReachable.status, 200, "previous shared theme version must stay reachable");
      equal(oldStillReachable.body, cssV1, "previous shared theme version CSS unchanged");

      const latestCurrent = await sendToApp(http.baseUrl, alpha.host, "GET", "/assets/theme.css");
      equal(latestCurrent.status, 200, "current shared theme unversioned URL");
      equal(latestCurrent.body, cssV2, "current shared theme unversioned URL must serve v2");
      ok(!String(latestCurrent.headers["cache-control"] ?? "").includes("immutable"), "unversioned shared asset URL must revalidate");
    });

    await step("reuse the local compile cache across server restart and rollback", async () => {
      const filesBefore = compiledModules(server.dataDir);
      ok(filesBefore.length >= 4, "expected four compiled releases before restart");

      await server.restart(serverEnv);

      const restartStarted = Date.now();
      for (const entry of [
        { route: "/health", version: shellVersion, app: "shell" },
        { route: "/retail/health", version: retailV2, app: "retail" },
        { route: "/garage/health", version: garageVersion, app: "garage" },
      ] as const) {
        const reply = parseJsonReply(await sendToApp(http.baseUrl, alpha.host, "GET", entry.route), 200, `${entry.app} after restart`);
        equal(reply["version"], entry.version, `${entry.app} version after restart`);
      }
      const restartWarmMs = Date.now() - restartStarted;
      const filesAfterRestart = compiledModules(server.dataDir);
      equal(filesAfterRestart, filesBefore, `restart recompiled modules instead of hitting cache (before=${filesBefore.length}, after=${filesAfterRestart.length})`);

      const rollbackStarted = Date.now();
      expectJson(
        await http.post(`/projects/${projectId}/apps/retail/rollback`, { version: retailV1, expectedVersion: retailV2 }, { token: owner.token }),
        200,
        "rollback retail to cached v1",
      );
      await waitForApp(http.baseUrl, alpha.host, "/retail/health", retailV1);
      const rollbackMs = Date.now() - rollbackStarted;
      const filesAfterRollback = compiledModules(server.dataDir);
      equal(filesAfterRollback, filesBefore, `rollback recompiled retail v1 instead of hitting cache (before=${filesBefore.length}, after=${filesAfterRollback.length})`);
      ok(restartWarmMs < 10_000 && rollbackMs < 5_000, `cache-backed restart/rollback exceeded budget (restart=${restartWarmMs}ms, rollback=${rollbackMs}ms)`);
    });
  } finally {
    await server.stop();
    await dns.close();
  }
}
