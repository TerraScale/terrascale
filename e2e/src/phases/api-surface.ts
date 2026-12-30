import { createHmac } from "node:crypto";
import { createServer } from "node:http";
import type { AddressInfo } from "node:net";
import { arr, equal, isObject, obj, ok, str, type JsonObject } from "../assert.ts";
import type { Context } from "../context.ts";
import { expectJson, expectStatus } from "../http.ts";
import type { Step } from "../runner.ts";
import { serverIdentity, serverLimits } from "../server.ts";
import { SseStream, type SseEvent } from "../sse.ts";
import { assertDialogContract } from "../dialog-contract.ts";
import { createTenant, type Tenant } from "../tenant.ts";

const methods = ["get", "put", "post", "delete", "patch", "head", "options", "trace"] as const;

const forbiddenPrefixes = ["/app", "/docs", "/internal", "/auth/social", "/api/docs", "/openapi"];

const forbiddenExact = ["/", "/login", "/register", "/logout", "/terms", "/privacy", "/security", "/billing/webhook", "/oauth/authorize", "/oauth/consent"];

const legalPages = [
  ["/terms", "Terms of Service"],
  ["/privacy", "Privacy Policy"],
  ["/security", "Responsible disclosure"],
] as const;

const isForbidden = (path: string): boolean =>
  forbiddenExact.includes(path) || forbiddenPrefixes.some((prefix) => path.startsWith(prefix));

const paramNames = (operation: unknown, label: string): string[] =>
  arr(obj(operation, label)["parameters"] ?? [], `${label}.parameters`).map((p, i) => str(obj(p, `${label}.parameters[${i}]`)["name"], `${label}.parameters[${i}].name`));

const lines = (event: SseEvent): string[] => event.data.split("\n");

const at = <T>(items: readonly T[], index: number, label: string): T => {
  const item = items[index];
  ok(item !== undefined, `${label}: missing response`);
  return item;
};

const isNullOnly = (schema: unknown): boolean => isObject(schema) && schema["type"] === "null";

const operationsOf = (paths: JsonObject): [string, string, JsonObject][] =>
  Object.entries(paths).flatMap(([path, item]) =>
    methods.flatMap((method) => {
      const operation = obj(item, path)[method];
      return operation === undefined ? [] : [[path, method, obj(operation, `${method} ${path}`)] as [string, string, JsonObject]];
    }),
  );

const sessionCookie = (setCookies: readonly string[]): string => {
  const pairs = setCookies.map((cookie) => cookie.split(";")[0] ?? "").filter((pair) => pair.includes("="));
  ok(pairs.some((pair) => pair.startsWith("ts_session=")), `login must set ts_session cookie (got ${setCookies.join(" | ")})`);
  return pairs.join("; ");
};

export async function apiSurfacePhase(ctx: Context, step: Step): Promise<void> {
  const { http } = ctx;
  let tenant: Tenant | undefined;
  const db = "surfacedb";
  const col = "items";

  await step("OpenAPI 3.1 contract and strict non-API exclusion", async () => {
    const [primary, alias] = await Promise.all([
      http.get("/openapi/terrascale.json", { headers: { "accept-encoding": "gzip, br" } }),
      http.get("/openapi.json", { headers: { "accept-encoding": "br;q=0, gzip" } }),
    ]);
    expectStatus(primary, 200, "GET /openapi/terrascale.json");
    expectStatus(alias, 200, "GET /openapi.json");
    equal(primary.headers.get("content-encoding"), "br", "prefer Brotli at equal weights");
    equal(alias.headers.get("content-encoding"), "gzip", "respect disabled Brotli");
    ok(primary.text === alias.text, "/openapi.json must be byte-identical to /openapi/terrascale.json");
    ok(!primary.text.includes("reserved platform project"), "API reference omits operator project details");
    const doc = obj(primary.body, "openapi document");
    ok(String(doc["openapi"]).startsWith("3.1."), `openapi version must be 3.1.x, got ${String(doc["openapi"])}`);
    const info = obj(doc["info"], "info");
    ok(str(info["description"], "info.description").includes("/assets/logo-terrascale-principal.svg"), "info.description must include principal logo");
    equal(arr(info["x-scalar-sdk-installation"], "info.x-scalar-sdk-installation").length, 4, "four official SDKs in x-scalar-sdk-installation");
    ok(arr(info["x-scalar-links"], "info.x-scalar-links").length > 0, "info.x-scalar-links must not be empty");
    ok(str(obj(doc["externalDocs"], "externalDocs")["url"], "externalDocs.url").endsWith("/docs"), "externalDocs.url must point to /docs");
    obj(obj(obj(doc["components"], "components")["securitySchemes"], "securitySchemes")["BearerAuth"], "BearerAuth scheme");
    const paths = obj(doc["paths"], "paths");
    const operationIds = new Set<string>();
    for (const [path, method, operation] of operationsOf(paths)) {
      const label = `${method.toUpperCase()} ${path}`;
      str(operation["summary"], `${label}.summary`);
      str(operation["description"], `${label}.description`);
      const id = str(operation["operationId"], `${label}.operationId`);
      ok(!operationIds.has(id), `${label}: duplicate operationId ${id}`);
      operationIds.add(id);
      for (const [status, response] of Object.entries(obj(operation["responses"], `${label}.responses`))) {
        for (const media of Object.values(obj(obj(response, `${label} ${status}`)["content"] ?? {}, `${label} ${status}.content`))) {
          const oneOf = obj(obj(media, `${label} ${status} media`)["schema"] ?? {}, `${label} ${status} schema`)["oneOf"];
          ok(!(Array.isArray(oneOf) && oneOf.some(isNullOnly)), `${label} ${status}: response schema must not wrap oneOf [{type:null}, ...]`);
        }
      }
    }
    ok(operationIds.size > 50, `expected a full API surface, got ${operationIds.size} operations`);
    equal(Object.keys(paths).filter(isForbidden), [], "forbidden non-API paths in OpenAPI");
    const documents = obj(paths["/databases/{database}/collections/{collection}/documents"], "short documents path");
    const listParams = paramNames(documents["get"], "GET documents");
    for (const name of ["where", "sort", "select", "include"]) {
      ok(listParams.includes(name), `GET documents must document ?${name} (got ${listParams.join(",")})`);
    }
    obj(obj(paths["/databases/{database}/collections/{collection}/count"], "count path")["get"], "GET count");
    obj(obj(paths["/databases/{database}/collections/{collection}/bulk/insert"], "bulk insert path")["post"], "POST bulk/insert");
    const exportGet = obj(obj(paths["/databases/{database}/collections/{collection}/export"], "export path")["get"], "GET export");
    const exportParams = paramNames(exportGet, "GET export");
    for (const name of ["format", "where", "sort", "select", "limit"]) {
      ok(exportParams.includes(name), `GET export must document ?${name} (got ${exportParams.join(",")})`);
    }
    const exportMedia = Object.keys(obj(obj(obj(exportGet["responses"], "GET export responses")["200"], "GET export 200")["content"], "GET export 200 content"));
    ok(exportMedia.includes("application/x-ndjson") && exportMedia.includes("application/json"), `GET export 200 must document NDJSON and JSON (got ${exportMedia.join(",")})`);
    const live = obj(paths["/databases/{database}/live"], "live path");
    obj(obj(live["post"], "POST live")["requestBody"], "POST live requestBody");
    const liveParams = paramNames(live["get"], "GET live");
    ok(liveParams.includes("collection") && liveParams.includes("format"), `GET live must document collection and format (got ${liveParams.join(",")})`);
    for (const path of ["/webhooks", "/analytics", "/metrics/summary", "/usage", "/events"]) {
      obj(obj(paths[path], path)["get"], `GET ${path}`);
    }
  });

  await step("discovery reports configured payment providers without publishing secrets or warnings", async () => {
    const discovery = expectJson(await http.get("/discovery"), 200, "GET /discovery");
    const capabilities = obj(discovery["capabilities"], "discovery.capabilities");
    equal(obj(capabilities["realtime"], "capabilities.realtime")["eventIdFormat"], "v0", "capabilities.realtime.eventIdFormat");
    const billing = obj(capabilities["billing"], "capabilities.billing");
    equal(billing["enabled"], true, "billing enabled when payment providers are configured");
    const billingProviders = arr(billing["providers"], "capabilities.billing.providers").map((p, i) => str(p, `providers[${i}]`));
    equal(billingProviders, ["polar", "infinitepay", "mercadopago"], "partially configured Stripe must stay disabled while configured providers appear");
    const warnings = arr(discovery["warnings"], "discovery.warnings").map((w, i) => str(w, `warnings[${i}]`));
    equal(warnings, [], "discovery omits configuration diagnostics");
    const raw = JSON.stringify(discovery);
    for (const secret of [
      serverLimits.stripeWebhookSecret,
      serverLimits.infinitePayApiKey,
      serverLimits.mercadoPagoAccessToken,
      serverLimits.mercadoPagoWebhookSecret,
      serverLimits.polarAccessToken,
      serverLimits.polarWebhookSecret,
    ]) {
      ok(!raw.includes(secret), "discovery omits private payment settings");
    }
  });

  await step("Scalar API reference (/api/docs) and assets", async () => {
    const assets = [
      "/api/docs/scalar.js",
      "/api/docs/scalar.aspnetcore.js",
      "/assets/logo.svg",
      "/assets/logo-icon-blue.svg",
      "/assets/logo-terrascale-principal.svg",
      "/assets/world-map.svg",
      "/api-docs.css",
    ];
    const [redirect, page, ...files] = await Promise.all([
      http.get("/api/docs", { redirect: "manual" }),
      http.get("/api/docs/"),
      ...assets.map((asset) => http.get(asset)),
    ]);
    expectStatus(redirect, 302, "GET /api/docs");
    equal(redirect.headers.get("location"), "docs/", "/api/docs redirect location");
    expectStatus(page, 200, "GET /api/docs/");
    ok((page.headers.get("content-type") ?? "").startsWith("text/html"), "Scalar page content-type");
    equal(page.headers.get("cache-control"), "no-cache", "Scalar page cache-control");
    for (const needle of [
      "TerraScale API Reference",
      '"theme":"deepSpace"',
      '"preferredSecurityScheme":["BearerAuth"]',
      "openapi/terrascale.json",
      "ts-api-header",
      'rel="canonical"',
      "api-docs",
    ]) {
      ok(page.text.includes(needle), `Scalar page must contain ${needle}`);
    }
    ok(/initialize\(\s*'[^']*',\s*true,/.test(page.text), "Scalar must enable the dynamic base server URL");
    assets.forEach((asset, i) => {
      const res = at(files, i, asset);
      expectStatus(res, 200, `GET ${asset}`);
      ok(res.text.length > 0, `${asset} must not be empty`);
    });
  });

  await step("fingerprinted files survive a rollout: another build's fingerprint gets this node's file uncached, a missing file is never cached", async () => {
    const login = await http.get("/login");
    expectStatus(login, 200, "GET /login");
    const version = /<meta name="ts-assets" content="([0-9]+-[0-9a-f]{12})"/.exec(login.text)?.[1];
    ok(version !== undefined, "pages name their asset set");
    const [shell, health] = await Promise.all([http.get("/app", { redirect: "manual" }), http.get("/health")]);
    equal(shell.headers.get("x-ts-assets"), version, "console responses carry the same asset set as the page");
    equal(health.headers.get("x-ts-assets"), null, "API answers do not carry the asset set");
    const sheet = /href="\/(components-dialog\.[a-z0-9]{10}\.css)"/.exec(login.text)?.[1];
    ok(sheet !== undefined, "the login page links a fingerprinted stylesheet");
    const [current, other, missing] = await Promise.all([
      http.get(`/${sheet ?? ""}`),
      http.get("/components-dialog.zzzzzzzzzz.css"),
      http.get("/assets/missing-file.zzzzzzzzzz.js"),
    ]);
    expectStatus(current, 200, "GET the current stylesheet");
    expectStatus(other, 200, "GET another build's fingerprint of the same stylesheet");
    equal(other.headers.get("cache-control"), "no-store", "another build's fingerprint is never cached");
    equal(other.headers.get("x-ts-asset-fallback"), "1", "another build's fingerprint is marked as a fallback");
    equal(other.text, current.text, "another build's fingerprint gets this node's file");
    expectStatus(missing, 404, "GET a file that no build has");
    equal(missing.headers.get("cache-control"), "no-store", "a missing file is never cached");
  });

  await step("legal and trust pages (/terms, /privacy, /security) are frame-protected HTML", async () => {
    const pages = await Promise.all(legalPages.map(([path]) => http.get(path)));
    legalPages.forEach(([path, needle], i) => {
      const res = at(pages, i, path);
      expectStatus(res, 200, `GET ${path}`);
      ok((res.headers.get("content-type") ?? "").startsWith("text/html"), `${path} content-type must be text/html`);
      equal(res.headers.get("x-frame-options"), "DENY", `${path} X-Frame-Options`);
      ok(res.text.includes(needle), `${path} must contain ${needle}`);
      for (const link of ['href="/terms"', 'href="/privacy"', 'href="/security"', 'href="/regions"', "mailto:support@terrascale.tech"]) {
        ok(res.text.includes(link), `${path} footer must link ${link}`);
      }
    });
  });

  await step("bulk/insert atomic 201/409, filtered count and project-inferred short routes", async () => {
    tenant = await createTenant(http, "surface", db);
    const token = tenant.key;
    const base = `/databases/${db}/collections`;
    expectJson(await http.post(`/databases/${db}/collections`, { name: col, mode: "Schemaless" }, { token }), 201, `POST ${col}`);
    expectJson(await http.post(`${base}/${col}/indexes`, { name: "sku_unique", fields: ["sku"], unique: true }, { token }), 201, "POST unique sku index");
    const inserted = expectJson(
      await http.post(`${base}/${col}/bulk/insert`, {
        documents: [
          { id: "i1", sku: "A", status: "open" },
          { id: "i2", sku: "B", status: "open" },
          { id: "i3", sku: "C", status: "closed" },
        ],
      }, { token }),
      201,
      "bulk insert",
    );
    equal(inserted["count"], 3, "bulk insert count");
    equal(arr(inserted["items"], "bulk items").map((item, i) => obj(item, `bulk[${i}]`)["id"]), ["i1", "i2", "i3"], "bulk insert ids");
    const duplicate = await http.post(`${base}/${col}/bulk/insert`, { documents: [{ id: "i4", sku: "D", status: "open" }, { id: "i5", sku: "A", status: "open" }] }, { token });
    equal(expectJson(duplicate, 409, "bulk insert duplicate sku")["code"], "unique_violation", "bulk duplicate code");
    const where = encodeURIComponent(JSON.stringify({ status: "open" }));
    const routes = ["/webhooks", "/analytics", "/metrics/summary", "/usage"];
    const userToken = tenant.userToken;
    const [rolledBack, filtered, all, ...shortRoutes] = await Promise.all([
      http.get(`${base}/${col}/documents/i4`, { token }),
      http.get(`${base}/${col}/count?where=${where}`, { token }),
      http.get(`${base}/${col}/count`, { token }),
      ...routes.flatMap((route) => [http.get(route, { token }), http.get(route, { token: userToken })]),
    ]);
    expectStatus(rolledBack, 404, "i4 rolled back atomically");
    equal(expectJson(filtered, 200, "filtered count")["count"], 2, "count where status=open");
    equal(expectJson(all, 200, "total count")["count"], 3, "count all");
    routes.forEach((route, i) => {
      expectJson(at(shortRoutes, i * 2, route), 200, `GET ${route} with API key`);
      equal(expectJson(at(shortRoutes, i * 2 + 1, route), 403, `GET ${route} with user JWT`)["code"], "api_key_required", `${route} JWT code`);
    });
  });

  await step("bulk/create makes all collections or none, and skipExisting leaves those that are there", async () => {
    ok(tenant !== undefined, "tenant from previous step");
    const token = tenant.key;
    const base = `/databases/${db}/collections`;
    const create = (collections: readonly unknown[], skipExisting?: boolean) => http.post(`${base}/bulk/create`, { collections, ...(skipExisting === undefined ? {} : { skipExisting }) }, { token });
    const names = (value: unknown, label: string): unknown[] => arr(value, label).map((item) => obj(item, label)["name"]);
    const people = { name: "people", mode: "Schema", fields: [{ name: "email", type: "Text", unique: true }] };
    const notes = { name: "notes", mode: "Schema", fields: [{ name: "author", type: "Ref", refCollection: "people" }] };
    equal(expectJson(await create([people, notes, { name: col }]), 409, "one name is taken")["code"], "collection_exists", "taken name code");
    expectStatus(await http.get(`${base}/people`, { token }), 404, "nothing was created beside the taken name");
    expectStatus(await create([]), 400, "no collections");
    expectStatus(await create([{ name: "twice" }, { name: "twice" }], true), 409, "one name twice");
    const created = expectJson(await create([people, notes, { name: col }], true), 201, "bulk create");
    equal(names(created["created"], "created"), ["people", "notes"], "created collections");
    equal(names(created["existing"], "existing"), [col], "existing collections");
    expectStatus(await http.post(`${base}/notes/documents`, { id: "n1", author: "nobody" }, { token }), 409, "the reference to a collection of the same request works");
    equal(names(expectJson(await create([people, notes], true), 201, "again")["created"], "created again"), [], "a repeat creates nothing");
    const shelf = (target: string) => ({ name: "shelf", mode: "Schema", fields: [], relations: [{ name: "books", targetCollection: target, localField: "id", targetField: "shelf_id", many: true }] });
    const book = { name: "book", mode: "Schema", fields: [{ name: "shelf_id", type: "Ref", refCollection: "shelf" }] };
    const missing = expectJson(await create([shelf("nowhere"), book]), 400, "relation to an unknown collection");
    ok(String(missing["message"]).includes("shelf.books") && String(missing["message"]).includes("nowhere"), `the refusal names the relation and its target: ${String(missing["message"])}`);
    expectStatus(await http.get(`${base}/shelf`, { token }), 404, "nothing was created beside the unknown relation");
    const linked = expectJson(await create([shelf("book"), book]), 201, "relation to a later collection");
    equal(arr(obj(arr(linked["created"], "created")[0], "shelf")["relations"], "relations").length, 1, "the relation to a later collection is there");
  });

  await step("a transaction names the operation that failed, deletes what may be gone and can answer without documents", async () => {
    ok(tenant !== undefined, "tenant from previous step");
    const token = tenant.key;
    const base = `/databases/${db}`;
    const run = (operations: readonly unknown[], more: object = {}) => http.post(`${base}/transactions`, { operations, ...more }, { token });
    const failed = async (operations: readonly unknown[], status: number, label: string): Promise<unknown> => expectJson(await run(operations), status, label)["operation"];
    const person = (id: string, email: string) => ({ op: "Create", collection: "people", id, data: { email } });
    const put = (id: string) => ({ op: "Upsert", collection: col, id, data: { sku: id } });
    const quiet = expectJson(await run([put("t1"), person("p1", "one@example.com")], { returnDocuments: false }), 200, "write without documents");
    const version = async (collection: string, id: string): Promise<unknown> => expectJson(await http.get(`${base}/collections/${collection}/documents/${id}`, { token }), 200, `read ${id}`)["updatedAt"];
    const first = await version(col, "t1");
    equal(quiet["results"], [{ op: "Upsert", collection: col, id: "t1", updatedAt: first }, { op: "Create", collection: "people", id: "p1", updatedAt: await version("people", "p1") }], "results without documents");
    const guarded = (ifUpdatedAt: unknown, sku: string) => ({ ...put("t1"), data: { sku }, ifUpdatedAt });
    const second = expectJson(await run([person("p9", "nine@example.com"), guarded(first, "second")], { returnDocuments: false }), 200, "write at the version that was read");
    equal(await failed([put("t2"), guarded(first, "stale")], 412, "stale version"), { index: 1, collection: col, id: "t1" }, "operation with a stale version");
    equal(await failed([put("t2"), { op: "Delete", collection: col, id: "t1", ifUpdatedAt: first }], 412, "stale delete"), { index: 1, collection: col, id: "t1" }, "delete with a stale version");
    equal(await failed([{ op: "Upsert", collection: col, id: "gone", data: {}, ifUpdatedAt: first }], 404, "version of a missing document"), { index: 0, collection: col, id: "gone" }, "guard on a missing document");
    equal(await failed([{ ...person("p8", "eight@example.com"), ifUpdatedAt: first }], 400, "version on Create"), { index: 0, collection: "people", id: "p8" }, "operation that may not have a version");
    equal(await failed([guarded("yesterday", "x")], 400, "unreadable version"), { index: 0, collection: col, id: "t1" }, "operation with an unreadable version");
    const kept = expectJson(await http.get(`${base}/collections/${col}/documents/t1`, { token }), 200, "document after refused writes");
    equal([obj(kept["data"], "data")["sku"], kept["updatedAt"]], ["second", obj(arr(second["results"], "results")[1], "result")["updatedAt"]], "refused writes changed nothing and the reply held the version");
    equal(await failed([put("t2"), put("a:b")], 400, "bad id"), { index: 1, collection: col, id: "a:b" }, "operation with a bad id");
    equal(await failed([put("t2"), { op: "Delete", collection: col, id: "gone" }], 404, "missing document"), { index: 1, collection: col, id: "gone" }, "operation on a missing document");
    equal(await failed([put("t2"), { op: "Upsert", collection: "nowhere", id: "x", data: {} }], 404, "missing collection"), { index: 1, collection: "nowhere", id: "x" }, "operation on a missing collection");
    equal(await failed([person("p2", "two@example.com"), person("p3", "three@example.com"), person("p4", "one@example.com")], 409, "taken email"), { index: 2, collection: "people", id: "p4" }, "operation of a run of creates");
    equal(await failed([], 400, "no operations"), undefined, "no operation is at fault");
    expectStatus(await http.get(`${base}/collections/${col}/documents/t2`, { token }), 404, "failed transactions wrote nothing");
    equal(await failed([put("t3"), { ...put("t2"), ifExists: true }], 400, "ifExists on Upsert"), { index: 1, collection: col, id: "t2" }, "operation that may not have ifExists");
    const removed = expectJson(await run([{ op: "Delete", collection: col, id: "t1", ifExists: true }, { op: "Delete", collection: "people", id: "gone", ifExists: true }]), 200, "deletes with ifExists");
    equal(removed["results"], [{ op: "Delete", collection: col, id: "t1" }, { op: "Delete", collection: "people", id: "gone", missing: true }], "deleted and missing");
    expectStatus(await run([{ op: "Delete", collection: col, id: "t1", ifExists: true }]), 200, "a repeat changes nothing");
  });

  await step("a transaction checks documents of other collections without writing them", async () => {
    ok(tenant !== undefined, "tenant from previous step");
    const token = tenant.key;
    const base = `/databases/${db}`;
    const run = (operations: readonly unknown[], more: object = {}) => http.post(`${base}/transactions`, { operations, ...more }, { token });
    const read = async (collection: string, id: string) => expectJson(await http.get(`${base}/collections/${collection}/documents/${id}`, { token }), 200, `read ${id}`);
    const failed = async (operations: readonly unknown[], status: number, label: string): Promise<unknown> => expectJson(await run(operations), status, label)["operation"];
    const put = (id: string, sku: string) => ({ op: "Upsert", collection: col, id, data: { sku } });
    const person = (id: string) => ({ op: "Upsert", collection: "people", id, data: { email: `${id}@example.com` } });
    const check = (collection: string, id: string, ifUpdatedAt?: unknown) => ({ op: "Check", collection, id, ifUpdatedAt });
    expectStatus(await run([put("rules", "v1"), person("signer")]), 200, "documents to check");
    const rules = (await read(col, "rules"))["updatedAt"];
    const signer = (await read("people", "signer"))["updatedAt"];
    const mixed = expectJson(await run([check("people", "signer", signer), put("k1", "one"), check(col, "rules", rules), person("k2"), put("k3", "three")], { returnDocuments: false }), 200, "writes with checks");
    equal(arr(mixed["results"], "results").map((item) => [obj(item, "result")["op"], obj(item, "result")["id"], typeof obj(item, "result")["updatedAt"]]), [["Check", "signer", "undefined"], ["Upsert", "k1", "string"], ["Check", "rules", "undefined"], ["Upsert", "k2", "string"], ["Upsert", "k3", "string"]], "a result for each operation");
    equal([(await read(col, "rules"))["updatedAt"], (await read("people", "signer"))["updatedAt"]], [rules, signer], "checked documents keep their version");
    equal([obj((await read(col, "k3"))["data"], "data")["sku"], obj((await read("people", "k2"))["data"], "data")["email"]], ["three", "k2@example.com"], "writes next to checks");
    expectStatus(await run([check(col, "rules", rules), check("people", "signer", signer)]), 200, "only checks");
    expectStatus(await run([check(col, "rules", rules), { op: "Delete", collection: col, id: "k1" }]), 200, "a check next to a delete");
    expectStatus(await run([put("rules", "v2")]), 200, "change of a checked document");
    equal(await failed([put("k4", "four"), check(col, "rules", rules)], 412, "changed document"), { index: 1, collection: col, id: "rules" }, "check that failed");
    equal(await failed([put("k4", "four"), check(col, "absent", rules)], 404, "missing document"), { index: 1, collection: col, id: "absent" }, "check of a missing document");
    equal(await failed([put("k4", "four"), check("nowhere", "x", rules)], 404, "missing collection"), { index: 1, collection: "nowhere", id: "x" }, "check in a missing collection");
    equal(await failed([put("k4", "four"), check(col, "rules")], 400, "no version"), { index: 1, collection: col, id: "rules" }, "check without a version");
    equal(await failed([{ ...check(col, "rules", rules), data: {} }], 400, "check with data"), { index: 0, collection: col, id: "rules" }, "check with data");
    expectStatus(await http.get(`${base}/collections/${col}/documents/k4`, { token }), 404, "refused transactions wrote nothing");
    const gone = (collection: string, id: string) => ({ op: "Delete", collection, id });
    expectStatus(await run([gone(col, "rules"), gone(col, "k3"), gone("people", "signer"), gone("people", "k2")]), 200, "remove the documents of this step");
  });

  await step("a database export streams every collection, continues at its cursor and ends with a last line", async () => {
    ok(tenant !== undefined, "tenant from previous step");
    const token = tenant.key;
    const base = `/databases/${db}`;
    const measured = { name: "measured", mode: "Schema", fields: [{ name: "value", type: "Real" }] };
    expectStatus(await http.post(`${base}/collections`, measured, { token }), 201, "a collection with decimal numbers");
    const operations = [["measured", "m1", { value: 1.5 }], ["measured", "m2", { value: 2 }], ["notes", "n1", { author: "p1" }]].map(([collection, id, data]) => ({ op: "Create", collection, id, data }));
    expectStatus(await http.post(`${base}/transactions`, { operations }, { token }), 200, "documents to export");
    const read = async (query: string): Promise<JsonObject[]> => {
      const reply = await http.get(`${base}/export${query}`, { token });
      expectStatus(reply, 200, `GET export${query}`);
      return reply.text.trimEnd().split("\n").map((line, i) => obj(JSON.parse(line), `line ${i}`));
    };
    const all = await read("");
    const documents = all.slice(0, -1);
    equal(all.at(-1), { end: true, documents: documents.length }, "last line");
    const place = (line: JsonObject): string => `${String(line["collection"])}/${String(line["id"])}`;
    const places = documents.map(place);
    for (const expected of ["measured/m1", "measured/m2", "notes/n1", "people/p1"]) {
      ok(places.includes(expected), `${expected} is exported (got ${places.join(", ")})`);
    }
    equal(documents.find((line) => place(line) === "measured/m1")?.["data"], { value: 1.5 }, "typed document");
    const paged: JsonObject[] = [];
    let cursor = "";
    for (let page = 0; page <= documents.length; page++) {
      const lines = await read(`?limit=1${cursor}`);
      paged.push(...lines.slice(0, -1));
      const next = lines.at(-1)?.["nextCursor"];
      if (typeof next !== "string") break;
      cursor = `&cursor=${encodeURIComponent(next)}`;
    }
    equal(paged, documents, "one document at a time gives the same documents");
    for (const query of ["?limit=0", "?limit=50001", "?cursor=nonsense"]) {
      expectStatus(await http.get(`${base}/export${query}`, { token }), 400, `GET export${query}`);
    }
  });

  await step("analytics names every endpoint by method and route pattern, never by the values in the path", async () => {
    ok(tenant !== undefined, "tenant from previous step");
    const { key: token, projectId } = tenant;
    const kinds = ["route", "unknown_address", "unsupported_method", "not_recorded", "retired"];
    const body = await (async () => {
      for (let attempt = 0; ; attempt++) {
        const found = expectJson(await http.get(`/analytics?range=24h&database=${db}`, { token }), 200, "GET /analytics for the database");
        const named = arr(found["routes"], "routes").map((item, i) => obj(item, `routes[${i}]`));
        if (named.some((item) => item["name"] === "Bulk insert documents") || attempt >= 20) {
          return found;
        }
        await new Promise((resolve) => setTimeout(resolve, 250));
      }
    })();
    const routes = arr(body["routes"], "routes").map((item, i) => obj(item, `routes[${i}]`));
    ok(routes.length > 0, "analytics lists the endpoints that served traffic");
    for (const route of routes) {
      const name = str(route["name"], "route name");
      ok(kinds.includes(str(route["kind"], `${name}.kind`)), `${name} has a known kind`);
      ok(name.length > 0 && !/^(other|unknown|misc)$/i.test(name), `every endpoint has a real name (got ${name})`);
      if (route["kind"] === "route") {
        ok(/^(GET|POST|PUT|PATCH|DELETE|HEAD)$/.test(str(route["method"], `${name}.method`)), `${name} carries its method`);
        ok(str(route["route"], `${name}.route`).startsWith("/projects/{projectId}"), `${name} carries its route pattern`);
      }
      const samples = Number(route["latencySamples"]);
      ok(samples >= 20 || Number(route["p95Ms"]) === 0, `${name}: p95 needs 20 timed requests`);
      ok(samples === 0 || Number(route["avgMs"]) > 0, `${name}: a timed endpoint reports its average response time`);
    }
    const text = JSON.stringify(routes);
    ok(![projectId, db, col, "i1", "sku_unique"].some((value) => text.includes(value)), "endpoint names and routes never contain the project's ids or names");
    const bulk = routes.find((route) => route["name"] === "Bulk insert documents");
    ok(bulk !== undefined, `bulk insert is named (got ${routes.map((route) => route["name"]).join(", ")})`);
    equal(bulk["method"], "POST", "bulk insert method");
    equal(bulk["route"], "/projects/{projectId}/databases/{database}/collections/{collection}/bulk/insert", "bulk insert route pattern");
    equal(bulk["requests"], 2, "both bulk inserts are counted under one endpoint");
    const count = routes.find((route) => route["name"] === "Count documents" && route["method"] === "GET");
    ok(count !== undefined && Number(count["requests"]) >= 2, "short project-inferred routes count under the same endpoint as the full route");
    const groups = arr(body["endpoints"], "endpoints").map((item, i) => obj(item, `endpoints[${i}]`));
    const sum = (items: readonly JsonObject[]): number => items.reduce((total, item) => total + Number(item["requests"]), 0);
    equal(sum(groups), sum(routes), "the older per-area endpoints list keeps the same totals");
    equal(sum(routes), Number(obj(body["totals"], "totals")["requests"]), "endpoint rows add up to the total");
    ok(groups.some((group) => group["endpointGroup"] === "documents"), "the older endpointGroup values stay unchanged");
  });

  await step("streaming export: NDJSON and JSON attachments honor where, sort and format validation", async () => {
    ok(tenant !== undefined, "tenant from previous step");
    const token = tenant.key;
    const exportPath = `/databases/${db}/collections/${col}/export`;
    const where = encodeURIComponent(JSON.stringify({ status: "open" }));
    const [ndjson, json, invalid] = await Promise.all([
      http.get(`${exportPath}?format=ndjson&sort=id`, { token }),
      http.get(`${exportPath}?format=json&sort=-id&where=${where}&select=sku`, { token }),
      http.get(`${exportPath}?format=csv`, { token }),
    ]);
    expectStatus(ndjson, 200, "GET export ndjson");
    ok((ndjson.headers.get("content-type") ?? "").startsWith("application/x-ndjson"), `ndjson content-type (got ${ndjson.headers.get("content-type")})`);
    ok(/^attachment; filename="?items\.ndjson"?/.test(ndjson.headers.get("content-disposition") ?? ""), `ndjson disposition (got ${ndjson.headers.get("content-disposition")})`);
    equal(ndjson.headers.get("cache-control"), "no-store", "export cache-control");
    equal(ndjson.headers.get("x-content-type-options"), "nosniff", "export nosniff");
    const rows = ndjson.text.split("\n").filter((line) => line.length > 0).map((line, i) => obj(JSON.parse(line), `ndjson[${i}]`));
    equal(rows.map((row) => row["id"]), ["i1", "i2", "i3"], "ndjson ids in sort order");
    ok(ndjson.text.endsWith("\n"), "ndjson must end every document with a newline");
    expectStatus(json, 200, "GET export json");
    ok((json.headers.get("content-type") ?? "").startsWith("application/json"), "json content-type");
    ok(/^attachment; filename="?items\.json"?/.test(json.headers.get("content-disposition") ?? ""), `json disposition (got ${json.headers.get("content-disposition")})`);
    const items = arr(json.body, "json export").map((item, i) => obj(item, `json[${i}]`));
    equal(items.map((item) => item["id"]), ["i2", "i1"], "json export honors where status=open and -id sort");
    equal(Object.keys(obj(at(items, 0, "json[0]")["data"], "json[0].data")), ["sku"], "json export honors select");
    equal(expectJson(invalid, 400, "GET export format=csv")["code"], "validation_error", "invalid format code");
  });

  await step("optimistic concurrency: stale expectedUpdatedAt / If-Match is 412, matching version writes", async () => {
    ok(tenant !== undefined, "tenant from previous step");
    const token = tenant.key;
    const doc = `/databases/${db}/collections/${col}/documents/i2`;
    const stale = "2000-01-01T00:00:00.0000000+00:00";
    const version = str(expectJson(await http.get(doc, { token }), 200, "GET i2")["updatedAt"], "i2.updatedAt");
    const [stalePatch, stalePut] = await Promise.all([
      http.send("PATCH", `${doc}?expectedUpdatedAt=${encodeURIComponent(stale)}`, { token, json: { status: "stale" } }),
      http.send("PUT", doc, { token, json: { sku: "B", status: "stale" }, headers: { "if-match": `"${stale}"` } }),
    ]);
    equal(expectJson(stalePatch, 412, "stale PATCH")["code"], "precondition_failed", "stale PATCH code");
    equal(expectJson(stalePut, 412, "stale PUT")["code"], "precondition_failed", "stale PUT code");
    const replaced = expectJson(await http.send("PUT", doc, { token, json: { sku: "B", status: "replaced" }, headers: { "if-match": `"${version}"` } }), 200, "matching PUT");
    const patched = expectJson(
      await http.send("PATCH", `${doc}?expectedUpdatedAt=${encodeURIComponent(str(replaced["updatedAt"], "replaced.updatedAt"))}`, { token, json: { status: "open" } }),
      200,
      "matching PATCH",
    );
    equal(obj(patched["data"], "patched.data")["status"], "open", "matching PATCH applied");
  });

  await step("dashboard Datastar shell, confirm dialog and surgical live-query row patches", async () => {
    ok(tenant !== undefined, "tenant from previous step");
    const { projectId, key } = tenant;
    const [landing, login] = await Promise.all([
      http.get("/"),
      http.form("/login", { email: tenant.email, password: tenant.password }, { redirect: "manual", headers: { origin: http.baseUrl } }),
    ]);
    expectStatus(landing, 200, "GET / landing");
    expectStatus(login, 303, "POST /login");
    const cookie = sessionCookie(login.headers.getSetCookie());
    const query = `projectId=${projectId}&db=${db}&col=${col}`;
    const datastarHeaders = { cookie, accept: "text/event-stream, text/html, application/json", "accept-encoding": "gzip, br", "datastar-request": "true" };
    const live = await SseStream.open(http.baseUrl, `/app/_/explorer/live-query?${query}`, { headers: datastarHeaders });
    const docs = `/databases/${db}/collections/${col}/documents`;
    try {
      const [explorer, nav] = await Promise.all([
        http.get(`/app/explorer?${query}`, { headers: { cookie } }),
        http.get(`/app/_/navigate?to=${encodeURIComponent(`/app/databases?projectId=${projectId}`)}`, { headers: datastarHeaders }),
      ]);
      expectStatus(explorer, 200, "GET /app/explorer");
      ok(explorer.text.includes('id="ts-confirm"'), "explorer must render the ts-confirm dialog");
      ok(explorer.text.includes("/api/docs"), "explorer must link the API reference");
      ok(!explorer.text.includes("window.confirm("), "explorer must not use window.confirm(");
      ok(explorer.text.includes('id="ts-nav-state"') && explorer.text.includes("data-nav-retry") && explorer.text.includes("window.tsNavigation?.start(") && explorer.text.includes("window.tsNavigation?.track("), "every page carries its own loading and failure view with Retry");
      expectStatus(nav, 200, "GET /app/_/navigate");
      equal(nav.headers.get("content-encoding"), "br", "dashboard navigation compresses Datastar patches");
      equal(live.headers.get("content-encoding"), "br", "live dashboard rows use negotiated compression");
      ok((nav.headers.get("content-type") ?? "").startsWith("text/event-stream"), "navigate content-type");
      ok(nav.text.includes('"_tab":"databases"'), "navigate patches _tab signal");
      ok(nav.text.split("\n\n").some((block) => block.includes("event: datastar-patch-elements") && block.includes("data: selector #ts-main-leaving\n") && block.includes("data: mode after\n")), "navigate stages the next #ts-main after the current view");
      ok(/<main id="ts-main"[^>]* hidden[ >]/.test(nav.text), "navigate keeps the next view hidden until its first frame arrives");
      const frame = nav.text.indexOf("data: selector #ts-tab\n");
      const ready = nav.text.indexOf('data: signals {"_tabLoading":false');
      const follow = nav.text.indexOf("data: selector #ts-tab-link\n");
      ok(frame > nav.text.indexOf("data: selector #ts-main-leaving") && ready > frame && follow > ready, "navigation renders and reveals the tab before subscribing");
      ok(nav.text.slice(follow).includes(`/app/_/stream/databases?projectId=${projectId}`) && nav.text.slice(follow).includes("rendered="), "the live feed resumes from the first render");
      const version = /<main id="ts-main"[^>]* data-shell="([A-F0-9]{32})"/.exec(explorer.text)?.[1];
      ok(version, "the console supplies a version for unchanged workspace controls");
      const target = `/app/_/navigate?to=${encodeURIComponent(`/app/databases?projectId=${projectId}`)}&shell=`;
      const fast = await http.get(target + version, { headers: datastarHeaders });
      expectStatus(fast, 200, "navigate within a project");
      const stage = fast.text.indexOf("data: selector #ts-body-leaving\n");
      const content = fast.text.indexOf("data: selector #ts-tab\n");
      ok(stage >= 0 && content > stage && fast.text.indexOf('data: signals {"_tabLoading":false') > content && fast.text.includes("rendered="), "a partial navigation still renders and subscribes");
      ok(!fast.text.includes('<main id="ts-main"') && fast.text.length < nav.text.length / 2, "an unchanged shell avoids resending workspace controls");
      const stale = await http.get(target + "stale", { headers: datastarHeaders });
      ok(stale.text.includes('<main id="ts-main"') && stale.text.includes(`data-shell="${version}"`), "a stale shell receives the full workspace");
      const signals = (total: number) => (e: SseEvent) => e.event === "datastar-patch-signals" && e.data.includes(`"_explorerLiveTotal":${total}`);
      const sync = (e: SseEvent) => e.event === "datastar-patch-elements" && e.data.includes("window.tsLiveList.sync(");
      const initial = await live.next("initial rows staged", (e) => e.event === "datastar-patch-elements" && lines(e).includes("selector #explorer-documents-incoming"));
      ok(lines(initial).includes("mode append"), `initial rows must be staged for the client sync: ${initial.data.slice(0, 200)}`);
      ok((await live.next("initial sync", sync)).data.includes("window.tsLiveList = {"), "first sync of a stream must define the live list helper");
      await live.next("initial total", signals(3));
      expectJson(await http.post(docs, { id: "i9", sku: "Z", status: "open" }, { token: key }), 201, "insert i9");
      const staged = await live.next("stage i9", (e) => e.event === "datastar-patch-elements" && e.data.includes('id="doc-i9"'));
      ok(lines(staged).includes("mode append") && lines(staged).includes("selector #explorer-documents-incoming"), `insert must stage one row: ${staged.data.slice(0, 200)}`);
      ok(!/id="doc-i[123]"/.test(staged.data), "insert must not resend untouched rows");
      const placed = await live.next("place i9", sync);
      ok(/sync\("explorer-documents", \["doc-i9",/.test(placed.data) && !placed.data.includes("window.tsLiveList = {"), `insert must place i9 first without redefining the helper: ${placed.data.slice(-200)}`);
      await live.next("total after insert", signals(4));
      expectStatus(await http.send("PATCH", `${docs}/i9`, { token: key, json: { status: "shipped" } }), 200, "PATCH i9");
      const morph = await live.next("replace i9 view", (e) => e.event === "datastar-patch-elements" && lines(e).includes("selector #docview-i9"));
      ok(lines(morph).includes("mode replace"), `update must replace #docview-i9 so the open editor survives: ${morph.data.slice(0, 200)}`);
      ok(morph.data.includes("shipped") && !/id="doc-i[123]/.test(morph.data), "update must patch only the i9 view with new data");
      expectStatus(await http.delete(`${docs}/i9`, { token: key }), 200, "DELETE i9");
      const removed = await live.next("remove i9", sync);
      ok(!removed.data.includes('"doc-i9"'), `delete must drop doc-i9 from the synced rows: ${removed.data.slice(-200)}`);
      await live.next("total after delete", signals(3));
    } finally {
      live.close();
    }
    const [download, fieldDownload, overviewTab, analyticsTab, serviceTab, databasesTab] = await Promise.all([
      http.get(`/app/_/explorer/export?${query}&field=status&op=eq&value=open&format=ndjson`, { headers: { cookie } }),
      http.get(`/app/_/explorer/export?${query}&field=status&op=gt&value=sku&against=field&format=ndjson`, { headers: { cookie } }),
      http.get(`/app/_/tabs/overview?projectId=${projectId}`, { headers: { cookie } }),
      http.get(`/app/_/tabs/metrics?projectId=${projectId}&db=${db}&range=7d&sort=errors`, { headers: { cookie } }),
      http.get("/app/_/tabs/health", { headers: { cookie } }),
      http.get(`/app/_/tabs/databases?projectId=${projectId}&db=${db}`, { headers: { cookie } }),
    ]);
    expectStatus(serviceTab, 200, "service status");
    expectStatus(databasesTab, 200, "database storage");
    ok(serviceTab.text.includes("Operational") && databasesTab.text.includes("database-storage"), "service and storage views render");
    for (const tab of [serviceTab, databasesTab, analyticsTab, overviewTab]) {
      ok(![serverIdentity.node, "data-node=", "restore epoch", "S3 object key", "health-peers"].some(value => tab.text.includes(value)), "console fragments omit operator details");
    }
    expectStatus(analyticsTab, 200, "GET /app/_/tabs/metrics");
    ok(analyticsTab.text.includes('data-range="7d"') && analyticsTab.text.includes('id="analytics-traffic-chart"'), "weekly database traffic renders");
    ok(analyticsTab.text.includes('id="analytics-endpoints"') && analyticsTab.text.includes('aria-sort="descending">Errors'), "endpoints ranked by errors");
    ok(analyticsTab.text.includes("Bulk insert documents") && analyticsTab.text.includes("/databases/{database}/collections/{collection}/bulk/insert"), "the endpoints table names each endpoint beside its route pattern");
    expectStatus(download, 200, "GET /app/_/explorer/export");
    ok((download.headers.get("content-disposition") ?? "").startsWith("attachment"), `explorer export must be an attachment (got ${download.headers.get("content-disposition")})`);
    equal(download.text.split("\n").filter((line) => line.length > 0).length, 2, "explorer export honors the explorer filter");
    expectStatus(fieldDownload, 200, "GET /app/_/explorer/export against a field");
    equal(fieldDownload.text.split("\n").filter((line) => line.length > 0).length, 3, "explorer filter compares status with the sku field, not with the text sku");
    expectStatus(overviewTab, 200, "GET /app/_/tabs/overview");
    const topEndpoints = /id="overview-endpoints"[^]*?<\/section>/.exec(overviewTab.text)?.[0] ?? "";
    ok(topEndpoints.includes("ts-overview-endpoint-route") && !/>\s*(other|unknown|misc)\s*</i.test(topEndpoints), "Top endpoints names every row and shows its route");
    ok(!topEndpoints.includes(">—<") && (!topEndpoints.includes('id="overview-endpoints-avg-note"') || topEndpoints.includes(" avg<")), "Top endpoints shows a response time in every row and explains averages");
    ok(overviewTab.text.includes('id="overview-metrics"') && /id="overview-databases"[^]*?class="stat-value ts-stat-value"[^>]*>[1-9][\d,]*<\/strong>/.test(overviewTab.text), "Overview must render traffic and count the project's databases");
    const errorTone = /class="ts-metric-item stat-(\w+)" id="overview-errors"/.exec(overviewTab.text)?.[1];
    const errorSplit = /id="overview-errors"[^]*?([\d,]+) rejected \(4xx\) (?:·|&#xB7;) ([\d,]+) failed \(5xx\)/.exec(overviewTab.text);
    equal(errorTone, errorSplit === null || (errorSplit[1] === "0" && errorSplit[2] === "0") ? "muted" : errorSplit[2] === "0" ? "warn" : "danger", `errors are red only for 5xx and amber for 4xx (${errorSplit?.[0].slice(-40)})`);
    const overviewConnect = await http.get(`/app/_/overview/connect?projectId=${projectId}`, { headers: { cookie } });
    expectStatus(overviewConnect, 200, "GET /app/_/overview/connect");
    ok(overviewConnect.text.includes(`data-quick-connect="${projectId}"`), "Overview Connect tab must render Quick Connect for the active project");
    ok(overviewConnect.text.includes(`/projects/${projectId}/databases`) && overviewConnect.text.includes("YOUR_API_KEY"), "Quick Connect snippets must be prefilled with the project id and key placeholder");
    const update = `/app/_/explorer/update?projectId=${projectId}`;
    const fields = { db, col, id: "i1", mode: "patch" };
    const headers = { cookie, origin: http.baseUrl };
    const current = expectJson(await http.get(`${docs}/i1`, { token: key }), 200, "GET i1");
    const version = str(current["updatedAt"], "i1.updatedAt");
    const original = obj(current["data"], "i1.data");
    const conflict = await http.form(update, { ...fields, original: JSON.stringify(original), json: JSON.stringify({ ...original, status: "stale" }), expectedUpdatedAt: "2000-01-01T00:00:00.0000000+00:00" }, { headers });
    expectStatus(conflict, 200, "explorer stale save");
    ok(conflict.text.includes("Document changed elsewhere"), "explorer stale save must toast a version conflict");
    ok(conflict.text.includes(`selector #doceditor-${col}-i1`) && conflict.text.includes("data-conflict"), "explorer stale save must rebase the editor onto the latest version");
    const saved = await http.form(update, { ...fields, original: JSON.stringify(original), json: JSON.stringify({ ...original, status: "saved" }), expectedUpdatedAt: version }, { headers });
    expectStatus(saved, 200, "explorer matching save");
    ok(saved.text.includes("Document updated"), "explorer matching save must succeed");
    equal(obj(expectJson(await http.get(`${docs}/i1`, { token: key }), 200, "GET i1 after save")["data"], "i1.data")["status"], "saved", "explorer save applied once");
    const imported = await http.form(`/app/_/explorer/import?projectId=${projectId}`, { db, col, documents: '{"id":"n1","sku":"N1","status":"open"}\n{"id":"n2","sku":"N2","status":"open"}' }, { headers });
    expectStatus(imported, 200, "explorer NDJSON import");
    ok(imported.text.includes("Documents imported") && imported.text.includes(`data: selector #ts-main[data-tab='explorer'][data-project='${projectId}'] #ts-tab\n`), "explorer import must toast and re-render the tab");
    const rejected = await http.form(`/app/_/explorer/import?projectId=${projectId}`, { db, col, documents: '[{"id":"n3","sku":"N3"},{"id":"n4","sku":"A"}]' }, { headers });
    ok(rejected.text.includes("Already exists") && /unique/i.test(rejected.text) && !rejected.text.includes("Documents imported"), "explorer import must surface the exact atomic failure");
    expectStatus(await http.get(`${docs}/n3`, { token: key }), 404, "failed import rolled back atomically");
    equal(expectJson(await http.get(`/databases/${db}/collections/${col}/count`, { token: key }), 200, "count after import")["count"], 5, "explorer import inserted two documents");
  });

  await step("explorer document dialogs: add dialog contract, side inspector with a labelled title, delete by name with a version guard", async () => {
    ok(tenant !== undefined, "tenant from previous step");
    const { projectId, key } = tenant;
    const login = await http.form("/login", { email: tenant.email, password: tenant.password }, { redirect: "manual", headers: { origin: http.baseUrl } });
    expectStatus(login, 303, "POST /login");
    const cookie = sessionCookie(login.headers.getSetCookie());
    const explorer = await http.get(`/app/explorer?projectId=${projectId}&db=${db}&col=${col}`, { headers: { cookie } });
    expectStatus(explorer, 200, "GET /app/explorer");
    assertDialogContract(explorer.text, "explorer-insert-drawer", { kind: "form", size: "panel", busyLabel: "Adding document…" });
    const inspector = /<aside\b[^>]*\bid="explorer-inspector"[^>]*>/.exec(explorer.text)?.[0] ?? "";
    ok(inspector.includes('aria-labelledby="explorer-inspector-title"') && inspector.includes("hidden"), "the inspector is a closed side region labelled by its title");
    ok(!/<dialog\b[^>]*\bid="explorer-inspector"/.test(explorer.text), "the inspector is not a modal dialog, so the list stays usable");
    ok(/<h2\b[^>]*\bid="explorer-inspector-title"[^>]*>Document<\/h2>/.test(explorer.text), "the inspector title is a heading");
    ok(/aria-controls="explorer-inspector"[^>]*data-inspect/.test(explorer.text), "each Inspect button controls the inspector");
    ok(explorer.text.includes(`This permanently removes the document from ${col} in ${db}.`) && !explorer.text.includes(`in project '${projectId}'`), "the delete confirm names the collection and database, not the project id");

    const docs = `/databases/${db}/collections/${col}/documents`;
    const doomed = expectJson(await http.post(docs, { id: "d1", sku: "D", status: "open" }, { token: key }), 201, "insert d1");
    const remove = `/app/_/explorer/delete?projectId=${projectId}`;
    const headers = { cookie, origin: http.baseUrl };
    const stale = await http.form(remove, { db, col, id: "d1", expectedUpdatedAt: "2000-01-01T00:00:00.0000000+00:00" }, { headers });
    expectStatus(stale, 200, "console delete with a stale version");
    ok(stale.text.includes("Document changed elsewhere") && !stale.text.includes("Document deleted"), "a stale delete is refused with the reason");
    expectStatus(await http.get(`${docs}/d1`, { token: key }), 200, "the refused delete kept d1");
    const deleted = await http.form(remove, { db, col, id: "d1", expectedUpdatedAt: str(doomed["updatedAt"], "d1.updatedAt") }, { headers });
    expectStatus(deleted, 200, "console delete");
    ok(deleted.text.includes("Document deleted"), "the console delete confirms the result");
    expectStatus(await http.get(`${docs}/d1`, { token: key }), 404, "the console delete removed d1");
  });

  await step("webhook outbox: a committed write reaches the subscriber once, signed, earlier writes never", async () => {
    ok(tenant !== undefined, "tenant from previous step");
    const token = tenant.key;
    const received: { body: string; signature: string }[] = [];
    const receiver = createServer((req, res) => {
      const chunks: Buffer[] = [];
      req.on("data", (chunk: Buffer) => chunks.push(chunk));
      req.on("end", () => {
        received.push({ body: Buffer.concat(chunks).toString("utf8"), signature: String(req.headers["x-terrascale-signature"] ?? "") });
        res.writeHead(200).end();
      });
    });
    await new Promise<void>((resolve) => receiver.listen(0, "127.0.0.1", resolve));
    try {
      const { port } = receiver.address() as AddressInfo;
      const created = expectJson(await http.post("/webhooks", { url: `http://127.0.0.1:${port}/hook`, events: ["document.created"] }, { token }), 201, "POST /webhooks");
      const hookId = str(created["id"], "webhook.id");
      const secret = str(created["secret"], "webhook.secret");
      expectJson(await http.post(`/databases/${db}/collections/${col}/documents`, { id: "w1", sku: "W", status: "open" }, { token }), 201, "insert w1");
      const deadline = Date.now() + 5_000;
      let deliveries: readonly unknown[] = [];
      while (Date.now() < deadline) {
        deliveries = arr(expectJson(await http.get(`/webhooks/${hookId}/deliveries`, { token }), 200, "GET deliveries")["deliveries"], "deliveries");
        if (deliveries.some((delivery) => obj(delivery, "delivery")["status"] !== "pending" && obj(delivery, "delivery")["status"] !== "retrying")) {
          break;
        }
        await new Promise((resolve) => setTimeout(resolve, 25));
      }
      equal(deliveries.map((delivery) => obj(delivery, "delivery")["status"]), ["delivered"], "one terminal delivery row; any earlier write would have its row before w1's");
      equal(received.length, 1, "exactly one delivery for one write after the webhook was created");
      const hit = at(received, 0, "delivery");
      const signed = /^t=(\d+),v1=([0-9a-f]{64})$/.exec(hit.signature);
      ok(signed !== null, `X-TerraScale-Signature has the t=,v1= form (got ${hit.signature})`);
      const expected = createHmac("sha256", secret).update(`${signed[1]}.${hit.body}`).digest("hex");
      equal(signed[2], expected, "X-TerraScale-Signature verifies against the webhook secret");
      const event = obj(JSON.parse(hit.body), "webhook body");
      equal([event["type"], obj(event["data"], "delivery.data")["documentId"]], ["document.created", "w1"], "delivered event");
      ok(str(event["id"], "delivery.id").startsWith("evt_"), `event id derives from the op log (got ${String(event["id"])})`);
    } finally {
      receiver.close();
    }
  });
}
