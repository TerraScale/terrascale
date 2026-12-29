import { randomUUID } from "node:crypto";
import { arr, equal, fail, field, obj, ok, str, type JsonObject } from "../assert.ts";
import type { Context } from "../context.ts";
import { expectJson, expectStatus, type HttpClient } from "../http.ts";
import type { Step } from "../runner.ts";
import { SseStream, type SseEvent } from "../sse.ts";
import { assertDialogContract, dialogMarkup } from "../dialog-contract.ts";
import { createTenant } from "../tenant.ts";
import { tenantCount } from "./tenant-count.ts";
import { tenantDelete } from "./tenant-delete.ts";
import { tenantKeys } from "./tenant-keys.ts";
import { largeTemplates } from "./large-templates.ts";
import { tenantLifecycle } from "./tenant-lifecycle.ts";
import { tenantRename } from "./tenant-rename.ts";

type Probe = {
  readonly family: string;
  readonly method: string;
  readonly path: string;
  readonly json?: unknown;
  readonly text?: string;
};

type Credential = {
  readonly name: string;
  readonly headers: Readonly<Record<string, string>>;
};

type Outcome = {
  readonly status: number;
  readonly text: string;
};

const collection = "iso_docs";
const docId = "iso_secret";
const objectKey = "vault/secret.txt";

const attempt = async (baseUrl: string, probe: Probe, credential: Credential): Promise<Outcome> => {
  const headers = new Headers(credential.headers);
  let body: string | undefined;
  if (probe.json !== undefined) {
    headers.set("content-type", "application/json");
    body = JSON.stringify(probe.json);
  } else if (probe.text !== undefined) {
    headers.set("content-type", "text/plain");
    body = probe.text;
  }
  const response = await fetch(`${baseUrl}${probe.path}`, {
    method: probe.method,
    headers,
    redirect: "manual",
    signal: AbortSignal.timeout(10_000),
    ...(body === undefined ? {} : { body }),
  });
  if ((response.headers.get("content-type") ?? "").startsWith("text/event-stream")) {
    await response.body?.cancel();
    return { status: response.status, text: "(event stream opened)" };
  }
  return { status: response.status, text: await response.text() };
};

const until = async (stream: SseStream, label: string, sentinel: string): Promise<readonly SseEvent[]> => {
  const seen: SseEvent[] = [];
  await stream.next(label, (event) => {
    seen.push(event);
    return event.data.includes(sentinel);
  });
  return seen;
};

const ids = (body: JsonObject, label: string): string[] =>
  arr(body["items"], `${label}.items`).map((item, i) => str(obj(item, `${label}[${i}]`)["id"], `${label}[${i}].id`)).sort();

const without = (value: unknown, volatile: readonly string[]): unknown => {
  if (Array.isArray(value)) {
    return value.map((item) => without(item, volatile));
  }
  if (typeof value === "object" && value !== null) {
    return Object.fromEntries(Object.entries(value).filter(([key]) => !volatile.includes(key)).map(([key, item]) => [key, without(item, volatile)]));
  }
  return value;
};

export async function tenantIsolationPhase(ctx: Context, step: Step): Promise<void> {
  const { http } = ctx;

  await step("API keys and tenant tokens reach only the tenants they are given, never more than their key, and stop at once when revoked or rotated", () => tenantKeys(ctx));

  await step("tenants reserve pinned databases once beside ordinary ones, activate on first write and keep data through a blocked rollout", () => tenantLifecycle(ctx));

  await step("a template with 500 collections and relations in both directions is created whole by the first write, searched and rolled forward, and 501 are refused with the limit", () => largeTemplates(ctx));

  await step("the Tenants tab counts every tenant on every view, with no, cold or deleted databases, and an open page follows", () => tenantCount(ctx));

  await step("a tenant without databases is deleted for good with its keys and tokens, one with databases is refused by name, and the same name starts under a new ID", () => tenantDelete(ctx));

  await step("ensuring a tenant with another name renames it once, and without a name or with the same name changes nothing", () => tenantRename(ctx));

  await step("console tenant dialogs explain a missing external ID and a full plan before the server refuses", async () => {
    const registered = expectJson(
      await http.post("/auth/register", { email: `tenant-dialogs-${randomUUID().slice(0, 8)}@example.com`, password: "correct-horse-battery-staple", name: "tenant dialogs" }),
      201,
      "register tenant dialogs owner",
    );
    const token = str(registered["token"], "tenant dialogs token");
    const projectId = str(expectJson(await http.post("/projects", { name: "tenant_dialogs" }, { token }), 201, "POST tenant dialogs project")["id"], "project.id");
    const base = `/projects/${projectId}`;
    const organization = { key: "organization", label: "Organization", fields: [{ name: "billing_email", type: "email", required: true }], databases: [{ name: "main" }, { name: "files" }] };
    expectJson(await http.send("PUT", `${base}/tenancy`, { token, json: { personalDatabases: false, types: [organization] } }), 200, "PUT tenancy");
    const cookie = `ts_session=${token}`;
    const tenantsPage = async (query = ""): Promise<string> => {
      const res = await http.get(`/app/databases?projectId=${projectId}&view=tenants${query}`, { headers: { cookie } });
      expectStatus(res, 200, "GET tenants page");
      return res.text;
    };
    const listing = await tenantsPage();
    assertDialogContract(listing, "databases-tenant-add", { kind: "form", size: "panel", busyLabel: "Adding tenant…" });
    assertDialogContract(listing, "databases-tenant-type-new-form", { kind: "form", size: "panel", busyLabel: "Adding type…" });
    assertDialogContract(listing, "databases-tenant-type-organization-form", { kind: "form", size: "panel", busyLabel: "Saving type…" });
    const add = dialogMarkup(listing, "databases-tenant-add");
    ok(add.includes(">Billing email<") && !add.includes(">billing_email<"), "tenant fields are labelled in words, not by their raw key");
    ok(!/<select[^>]*name="type"/.test(add) && add.includes('name="type" value="organization"'), "a single tenant type needs no type picker");
    ok(add.includes("Gets 2 databases right away: main (production, app), files (production, app)."), "the add dialog says which databases a tenant gets");

    const ensure = `/app/_/databases/tenants/ensure?projectId=${projectId}`;
    const headers = { cookie, origin: http.baseUrl };
    const fields = { type: "organization", displayName: "Acme", attrKeys: "organization.billing_email", "attr.organization.billing_email": "billing@acme.test" };
    const missing = await http.form(ensure, { ...fields, externalId: " " }, { headers });
    expectStatus(missing, 200, "console add tenant without an external ID");
    ok(missing.text.includes("Enter the external ID, the ID your app already uses for this customer."), "a missing external ID gets a clear message");
    const none = arr(expectJson(await http.get(`${base}/tenants`, { token }), 200, "tenants after refused add")["items"], "tenants.items");
    equal(none.length, 0, "the refused add created no tenant");

    const added = await http.form(ensure, { ...fields, externalId: "org_acme" }, { headers, redirect: "manual" });
    ok(added.status === 200 || added.status === 303, `console add tenant succeeds (got ${added.status})`);
    const acme = obj(arr(expectJson(await http.get(`${base}/tenants`, { token }), 200, "tenants after add")["items"], "tenants.items")[0], "tenant");
    equal([acme["externalId"], acme["displayName"]], ["org_acme", "Acme"], "the console add created the tenant");
    const tenantId = str(acme["id"], "tenant.id");
    const tenantPage = await tenantsPage(`&tenant=${tenantId}`);
    assertDialogContract(tenantPage, "databases-tenant-db-" + tenantId, { kind: "form", size: "panel", busyLabel: "Creating database…" });
    const create = dialogMarkup(tenantPage, "databases-tenant-db-" + tenantId);
    ok(!create.includes('value="main"') && create.includes("Already used in production, app: files, main."), "the new database name does not default to one the tenant already has");
    ok(create.includes('class="ts-dialog-more"'), "environment, service and regions wait in a closed section");

    for (const name of ["one", "two", "three"]) {
      expectJson(await http.post(`${base}/databases`, { name }, { token }), 201, `POST database ${name}`);
    }
    const full = dialogMarkup(await tenantsPage(), "databases-tenant-add");
    ok(/<button type="submit"[^>]*\bdisabled\b/.test(full), "add tenant is disabled while no type fits in the plan");
    ok(full.includes("A new Organization tenant needs 2 databases, and none are left on your plan."), "the full plan is explained before the server refuses");
    const fullTenant = dialogMarkup(await tenantsPage(`&tenant=${tenantId}`), "databases-tenant-db-" + tenantId);
    ok(/<button type="submit"[^>]*\bdisabled\b/.test(fullTenant) && fullTenant.includes("This project uses all 5 databases in its plan."), "a tenant database at the plan limit is blocked with the reason");
  });

  await step("tenant B with a same-name database is refused on every data route of tenant A and sees none of its data", async () => {
    const marker = `iso-${randomUUID()}`;
    const { project, key, base } = await ctx.ensureDatabase();
    const session = await ctx.ensureSession();
    const a = project.id;
    const aKey = key.secret;
    const pa = `/projects/${a}`;
    const ca = `${base}/collections/${collection}`;
    const bucket = `${pa}/buckets/iso`;

    const seedB = async () => {
      const tenant = await createTenant(http, "iso_b", ctx.databaseName);
      const [created, bucketB] = await Promise.all([
        http.post(`/databases/${ctx.databaseName}/collections`, { name: collection, mode: "Schemaless" }, { token: tenant.key }),
        http.post("/buckets", { name: "iso" }, { token: tenant.key }),
      ]);
      expectJson(created, 201, "B POST iso_docs");
      expectJson(bucketB, 201, "B POST bucket iso");
      expectJson(await http.post(`/databases/${ctx.databaseName}/collections/${collection}/documents`, { id: "b_only", note: "tenant b" }, { token: tenant.key }), 201, "B insert b_only");
      return tenant;
    };
    const seedObject = async () => {
      expectJson(await http.post(`${pa}/buckets`, { name: "iso" }, { token: aKey }), 201, "A POST bucket iso");
      expectJson(await http.send("PUT", `${bucket}/objects/${objectKey}`, { token: aKey, body: marker, contentType: "text/plain" }), 200, "A PUT object");
    };
    const seedA = async () => {
      expectJson(await http.post(`${base}/collections`, { name: collection, mode: "Schemaless" }, { token: aKey }), 201, "A POST iso_docs");
      const original = expectJson(await http.post(`${ca}/documents`, { id: docId, secret: marker, v: "a" }, { token: aKey }), 201, "A insert iso_secret");
      const [index, backup, webhook, client] = await Promise.all([
        http.post(`${ca}/indexes`, { name: "iso_idx", fields: ["v"] }, { token: aKey }),
        http.post(`${base}/backups`, { label: marker }, { token: aKey }),
        http.post(`${pa}/webhooks`, { url: `http://127.0.0.1:9/${marker}`, events: ["document.created"], enabled: false }, { token: aKey }),
        http.post(`${pa}/oauth/clients`, { name: marker, redirectUris: ["https://iso.example.com/callback"] }, { token: session.token }),
        seedObject(),
      ]);
      expectJson(index, 201, "A POST iso_idx");
      return {
        original,
        backupId: str(expectJson(backup, 201, "A POST backup")["id"], "backup.id"),
        webhookId: str(expectJson(webhook, 201, "A POST webhook")["id"], "webhook.id"),
        clientId: str(field(expectJson(client, 201, "A POST oauth client"), "client.clientId", "oauth client"), "client.clientId"),
      };
    };
    const [tenantB, fixtures] = await Promise.all([seedB(), seedA()]);
    const { original, backupId, webhookId, clientId } = fixtures;
    const aKeyId = key.id;
    const aUserId = session.userId;
    const kb = tenantB.key;
    const pb = `/projects/${tenantB.projectId}`;

    const snapshotA = async (): Promise<unknown> => {
      const reads = await Promise.all([
        http.get(`${ca}/documents/${docId}`, { token: aKey }),
        http.post(`${ca}/query`, { limit: 100 }, { token: aKey }),
        http.get(ca, { token: aKey }),
        http.get(`${ca}/indexes`, { token: aKey }),
        http.get(`${base}/collections`, { token: aKey }),
        http.get(`${pa}/databases`, { token: aKey }),
        http.get(`${base}/backups`, { token: aKey }),
        http.get(`${pa}/buckets`, { token: aKey }),
        http.get(`${bucket}/objects`, { token: aKey }),
        http.get(`${bucket}/objects/${objectKey}`, { token: aKey }),
        http.get(`${pa}/webhooks/${webhookId}`, { token: aKey }),
        http.get(`${pa}/keys`, { token: session.token }),
        http.get(`${pa}/members`, { token: session.token }),
        http.get(`${pa}/oauth/clients`, { token: session.token }),
        http.get(pa, { token: session.token }),
        http.get(`${base}/storage`, { token: aKey }),
      ]);
      return reads.map((res, i) => {
        expectStatus(res, 200, `A snapshot read ${i}`);
        return without(res.body ?? res.text, ["lastUsedAt", "lastAccessedAt", "lastActiveAt", "requestCount", "usage"]);
      });
    };
    const before = await snapshotA();

    const db = `/databases/${ctx.databaseName}`;
    const cb = `${db}/collections/${collection}`;
    const where = { op: "Eq", field: "id", value: docId };
    const webhookRoutes = (root: string): Probe[] => [
      { family: "webhooks", method: "GET", path: `${root}/${webhookId}` },
      { family: "webhooks", method: "PATCH", path: `${root}/${webhookId}`, json: { enabled: true } },
      { family: "webhooks", method: "DELETE", path: `${root}/${webhookId}` },
      { family: "webhooks", method: "GET", path: `${root}/${webhookId}/deliveries` },
      { family: "webhooks", method: "POST", path: `${root}/${webhookId}/rotate-secret`, json: {} },
      { family: "webhooks", method: "POST", path: `${root}/${webhookId}/test`, json: {} },
    ];
    const ownedById = (dbRoot: string): Probe[] => [
      { family: "documents", method: "GET", path: `${dbRoot}/collections/${collection}/documents/${docId}` },
      { family: "documents", method: "PATCH", path: `${dbRoot}/collections/${collection}/documents/${docId}`, json: { v: "b" } },
      { family: "documents", method: "DELETE", path: `${dbRoot}/collections/${collection}/documents/${docId}` },
      { family: "backups", method: "GET", path: `${dbRoot}/backups/${backupId}/download` },
      { family: "backups", method: "POST", path: `${dbRoot}/backups/${backupId}/restore`, json: {} },
      { family: "backups", method: "DELETE", path: `${dbRoot}/backups/${backupId}` },
    ];
    const foreign: Probe[] = [
      { family: "documents", method: "GET", path: `${ca}/documents/${docId}` },
      { family: "documents", method: "GET", path: `${ca}/documents` },
      { family: "documents", method: "POST", path: `${ca}/documents`, json: { id: "iso_b", v: "b" } },
      { family: "documents", method: "PUT", path: `${ca}/documents/${docId}`, json: { v: "b" } },
      { family: "documents", method: "PATCH", path: `${ca}/documents/${docId}`, json: { v: "b" } },
      { family: "documents", method: "DELETE", path: `${ca}/documents/${docId}` },
      { family: "query", method: "POST", path: `${ca}/query`, json: { limit: 10 } },
      { family: "query", method: "GET", path: `${ca}/count` },
      { family: "query", method: "POST", path: `${ca}/aggregate`, json: { metrics: [{ as: "n", function: "Count" }] } },
      { family: "query", method: "GET", path: `${ca}/search?q=secret` },
      { family: "query", method: "POST", path: `${ca}/search`, json: { query: "secret" } },
      { family: "bulk", method: "POST", path: `${ca}/bulk/insert`, json: { documents: [{ id: "iso_b", v: "b" }] } },
      { family: "bulk", method: "POST", path: `${ca}/bulk/update`, json: { where, set: { v: "b" } } },
      { family: "bulk", method: "POST", path: `${ca}/bulk/delete`, json: { where } },
      { family: "transactions", method: "POST", path: `${base}/transactions`, json: { operations: [{ op: "Delete", collection, id: docId }] } },
      { family: "live", method: "POST", path: `${base}/live`, json: { queries: { q: { collection } } } },
      { family: "live", method: "GET", path: `${ca}/live` },
      { family: "events", method: "GET", path: `${ca}/events?afterSeq=0` },
      { family: "events", method: "GET", path: `${base}/events?afterSeq=0` },
      { family: "events", method: "GET", path: `${pa}/events` },
      { family: "export", method: "GET", path: `${ca}/export?format=ndjson` },
      { family: "schema", method: "GET", path: `${base}/collections` },
      { family: "schema", method: "POST", path: `${base}/collections`, json: { name: "iso_b", mode: "Schemaless" } },
      { family: "schema", method: "GET", path: ca },
      { family: "schema", method: "DELETE", path: ca },
      { family: "schema", method: "POST", path: `${ca}/fields`, json: { field: { name: "w", type: "Text" } } },
      { family: "schema", method: "DELETE", path: `${ca}/fields/v` },
      { family: "schema", method: "GET", path: `${ca}/indexes` },
      { family: "schema", method: "POST", path: `${ca}/indexes`, json: { name: "iso_b", fields: ["v"] } },
      { family: "schema", method: "DELETE", path: `${ca}/indexes/iso_idx` },
      { family: "schema", method: "POST", path: `${ca}/relations`, json: { relation: { name: "r", targetCollection: collection, localField: "v" } } },
      { family: "schema", method: "DELETE", path: `${ca}/relations/r` },
      { family: "databases", method: "GET", path: `${pa}/databases` },
      { family: "databases", method: "POST", path: `${pa}/databases`, json: { name: "iso_b" } },
      { family: "databases", method: "GET", path: base },
      { family: "databases", method: "DELETE", path: base },
      { family: "tiering", method: "GET", path: `${base}/storage` },
      { family: "tiering", method: "POST", path: `${base}/evict`, json: {} },
      { family: "tiering", method: "POST", path: `${base}/hydrate`, json: {} },
      { family: "backups", method: "GET", path: `${base}/backups` },
      { family: "backups", method: "POST", path: `${base}/backups`, json: { label: "b" } },
      ...ownedById(base).filter((probe) => probe.family === "backups"),
      { family: "files", method: "GET", path: `${pa}/buckets` },
      { family: "files", method: "POST", path: `${pa}/buckets`, json: { name: "iso_b" } },
      { family: "files", method: "DELETE", path: bucket },
      { family: "files", method: "GET", path: `${bucket}/objects` },
      { family: "files", method: "GET", path: `${bucket}/objects/${objectKey}` },
      { family: "files", method: "PUT", path: `${bucket}/objects/${objectKey}`, text: "overwritten by b" },
      { family: "files", method: "DELETE", path: `${bucket}/objects/${objectKey}` },
      { family: "webhooks", method: "GET", path: `${pa}/webhooks` },
      { family: "webhooks", method: "POST", path: `${pa}/webhooks`, json: { url: "http://127.0.0.1:9/b", events: ["document.created"], enabled: false } },
      ...webhookRoutes(`${pa}/webhooks`),
      { family: "webhooks", method: "POST", path: `${pa}/webhooks/${webhookId}/deliveries/${randomUUID()}/redeliver`, json: {} },
      { family: "project", method: "GET", path: pa },
      { family: "project", method: "PATCH", path: pa, json: { name: "iso_b" } },
      { family: "project", method: "DELETE", path: pa },
      { family: "audit", method: "GET", path: `${pa}/audit` },
      { family: "analytics", method: "GET", path: `${pa}/analytics` },
      { family: "analytics", method: "GET", path: `${pa}/usage` },
      { family: "analytics", method: "GET", path: `${pa}/metrics/summary` },
      { family: "keys", method: "GET", path: `${pa}/keys` },
      { family: "keys", method: "POST", path: `${pa}/keys`, json: { name: "iso_b" } },
      { family: "keys", method: "DELETE", path: `${pa}/keys/${aKeyId}` },
      { family: "keys", method: "POST", path: `${pa}/keys/${aKeyId}/rotate`, json: {} },
      { family: "members", method: "GET", path: `${pa}/members` },
      { family: "members", method: "POST", path: `${pa}/members/invite`, json: { email: `iso-${randomUUID().slice(0, 8)}@example.com`, role: "viewer" } },
      { family: "members", method: "PATCH", path: `${pa}/members/${aUserId}`, json: { role: "viewer" } },
      { family: "members", method: "DELETE", path: `${pa}/members/${aUserId}` },
      { family: "members", method: "DELETE", path: `${pa}/invites/${randomUUID()}` },
      { family: "oauth", method: "GET", path: `${pa}/oauth/clients` },
      { family: "oauth", method: "POST", path: `${pa}/oauth/clients`, json: { name: "iso_b", redirectUris: ["https://b.example.com/callback"] } },
      { family: "oauth", method: "PATCH", path: `${pa}/oauth/clients/${clientId}`, json: { name: "iso_b" } },
      { family: "oauth", method: "DELETE", path: `${pa}/oauth/clients/${clientId}` },
      { family: "oauth", method: "POST", path: `${pa}/oauth/clients/${clientId}/rotate-secret`, json: {} },
    ];
    const ownScope: Probe[] = [
      ...ownedById(`${pb}/databases/${ctx.databaseName}`),
      ...webhookRoutes(`${pb}/webhooks`),
      { family: "keys", method: "DELETE", path: `${pb}/keys/${aKeyId}` },
      { family: "keys", method: "POST", path: `${pb}/keys/${aKeyId}/rotate`, json: {} },
      { family: "members", method: "PATCH", path: `${pb}/members/${aUserId}`, json: { role: "viewer" } },
      { family: "members", method: "DELETE", path: `${pb}/members/${aUserId}` },
      { family: "oauth", method: "PATCH", path: `${pb}/oauth/clients/${clientId}`, json: { name: "iso_b" } },
      { family: "oauth", method: "DELETE", path: `${pb}/oauth/clients/${clientId}` },
      { family: "oauth", method: "POST", path: `${pb}/oauth/clients/${clientId}/rotate-secret`, json: {} },
    ];
    const shortScope: Probe[] = [
      ...ownedById(db),
      ...webhookRoutes("/webhooks"),
      { family: "files", method: "GET", path: `/buckets/iso/objects/${objectKey}` },
      { family: "files", method: "DELETE", path: `/buckets/iso/objects/${objectKey}` },
    ];
    const keyB: Credential = { name: "B api key", headers: { authorization: `Bearer ${kb}` } };
    const userB: Credential = { name: "B session", headers: { authorization: `Bearer ${tenantB.userToken}` } };
    const cookieB: Credential = { name: "B dashboard cookie", headers: { cookie: `ts_session=${tenantB.userToken}`, origin: http.baseUrl } };
    const dashboard: Probe[] = [
      { family: "dashboard", method: "GET", path: `/app/_/explorer/export?projectId=${a}&db=${ctx.databaseName}&col=${collection}&format=ndjson` },
      { family: "dashboard", method: "GET", path: `/app/_/explorer/live-query?projectId=${a}&db=${ctx.databaseName}&col=${collection}` },
    ];
    const plan: { probe: Probe; credential: Credential; allowed: readonly number[] }[] = [
      ...foreign.flatMap((probe) => [keyB, userB].map((credential) => ({ probe, credential, allowed: [403] }))),
      ...dashboard.map((probe) => ({ probe, credential: cookieB, allowed: [403, 404] })),
      ...ownScope.map((probe) => ({ probe, credential: userB, allowed: [403, 404] })),
      ...shortScope.map((probe) => ({ probe, credential: keyB, allowed: [403, 404] })),
    ];
    const outcomes = await Promise.all(plan.map(({ probe, credential }) => attempt(http.baseUrl, probe, credential)));
    const breaches = plan.flatMap(({ probe, credential, allowed }, i) => {
      const outcome = outcomes[i] ?? { status: 0, text: "no outcome" };
      const refused = allowed.includes(outcome.status);
      const leaked = outcome.text.includes(marker);
      return refused && !leaked ? [] : [`[${probe.family}] ${probe.method} ${probe.path} as ${credential.name} -> ${outcome.status}${leaked ? " LEAKED A's data" : ""} ${outcome.text.slice(0, 200)}`];
    });
    if (breaches.length > 0) {
      fail(`tenant B reached tenant A on ${breaches.length} of ${plan.length} requests:\n      ${breaches.join("\n      ")}`);
    }

    const secrets = [marker, docId, a, webhookId, backupId, clientId, objectKey];
    const [query, ownGet, ownCount, ...ownReads] = await Promise.all([
      http.post(`${cb}/query`, { limit: 100 }, { token: kb }),
      http.get(`${cb}/documents/${docId}`, { token: kb }),
      http.get(`${cb}/count`, { token: kb }),
      http.get(`${cb}/export?format=ndjson`, { token: kb }),
      http.get("/buckets/iso/objects", { token: kb }),
      http.get(`${db}/backups`, { token: kb }),
      http.get("/webhooks", { token: kb }),
      http.get("/audit", { token: kb }),
      http.get("/databases", { token: kb }),
    ]);
    ok(query !== undefined && ownGet !== undefined && ownCount !== undefined, "B own reads");
    equal(ids(expectJson(query, 200, "B short query"), "B query"), ["b_only"], "B same-name query sees only its own document");
    expectStatus(ownGet, 404, "B short GET of A's document id");
    ok(!ownGet.text.includes(marker), `B short GET of A's document id leaks its body: ${ownGet.text.slice(0, 300)}`);
    equal(expectJson(ownCount, 200, "B short count")["count"], 1, "B same-name count");
    for (const res of [query, ownCount, ...ownReads]) {
      ok(res.status === 200, `B own read: expected 200 but got ${res.status} ${res.text.slice(0, 200)}`);
      const hit = secrets.find((secret) => res.text.includes(secret));
      ok(hit === undefined, `B own read exposes tenant A value ${hit}: ${res.text.slice(0, 300)}`);
    }

    const events = await SseStream.open(http.baseUrl, `${cb}/events?afterSeq=0`, { token: kb });
    const live = await SseStream.open(http.baseUrl, `${db}/live`, { token: kb, json: { queries: { docs: { collection, total: true } } } });
    try {
      const streamed = [...(await until(events, "B change stream replays its own insert", "b_only")), ...(await until(live, "B live snapshot holds its own row", "b_only"))];
      const hit = streamed.find((event) => secrets.some((secret) => event.data.includes(secret)));
      ok(hit === undefined, `B change stream or live query carries tenant A data: ${hit?.data.slice(0, 300)}`);
    } finally {
      events.close();
      live.close();
    }

    equal(await snapshotA(), before, "tenant A state after tenant B's attempts");
    equal(expectJson(await http.get(`${ca}/documents/${docId}`, { token: aKey }), 200, "A GET iso_secret"), original, "A document body unchanged");
  });
}
