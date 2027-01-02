import { createHmac, randomUUID } from "node:crypto";
import { createClient } from "../../../sdk/ts/dist/index.js";
import { arr, equal, obj, ok, str, type JsonObject } from "../assert.ts";
import type { Context } from "../context.ts";
import { expectJson, type HttpClient, type HttpResponse } from "../http.ts";
import { createKey } from "../tenant.ts";

const b64 = (value: string | Buffer): string => Buffer.from(value).toString("base64url");

export const mintTenantToken = (secret: string, claims: { k: string; p: string; t: string; s: string; iat: number; exp: number }): string => {
  const signingKey = createHmac("sha256", secret).update("terrascale:tenant-token:v1").digest();
  const signed = `ts_tt_${b64(JSON.stringify({ v: 1, ...claims }))}`;
  return `${signed}.${b64(createHmac("sha256", signingKey).update(signed).digest())}`;
};

const code = (response: HttpResponse, status: number, label: string): string => {
  equal(response.status, status, `${label} status (${response.text.slice(0, 200)})`);
  return response.status >= 400 ? str(obj(response.body, label)["code"], `${label}.code`) : "";
};

type TenantDb = { readonly tenantId: string; readonly name: string };

async function tenantFiles(http: HttpClient, base: string, token: string, key: string, acme: string, beta: string): Promise<void> {
  const scopes = [`/tenants/${acme}`, `/tenants/${beta}`, ""] as const;
  const path = "/buckets/shared/objects/note.txt";
  const names = async (scope: string) => {
    const page = expectJson(await http.get(`${base}${scope}/buckets`, { token }), 200, "list scoped buckets");
    return arr(page["items"], "buckets").map((item) => obj(item, "bucket")["name"]);
  };
  for (const scope of scopes) {
    equal(await names(scope), [], "buckets created in earlier scopes are hidden");
    const created = expectJson(await http.post(`${base}${scope}/buckets`, { name: "shared" }, { token }), 201, "create scoped bucket");
    equal(created["name"], "shared", "create returns the logical bucket name");
    expectJson(await http.send("PUT", `${base}${scope}${path}`, { token, body: scope || "project", contentType: "text/plain" }), 200, "upload scoped note");
  }
  for (const scope of scopes) {
    equal(await names(scope), ["shared"], "list only the logical bucket in this scope");
    const read = await http.get(`${scope}${path}`, { token: key });
    equal([read.status, read.text], [200, scope || "project"], "same key retains independent bytes");
  }

  const files = createClient({ url: http.baseUrl, apiKey: key }).files().forTenant(acme);
  const result = await files.bucket("shared").get("note.txt");
  const content = result.ok ? await result.data.text() : result;
  ok(content.ok && content.data === `/tenants/${acme}`, "SDK selects the tenant's object");
  const created = expectJson(await http.post(`${base}/keys`, {
    name: "acme-files", scopes: ["files:read"], tenants: { mode: "selected", ids: [acme] },
  }, { token }), 201, "create restricted Files key");
  const restricted = { token: str(created["secret"], "Files key") };
  code(await http.get(`/tenants/${acme}${path}`, restricted), 200, "selected tenant download");
  code(await http.get(`/tenants/${beta}${path}`, restricted), 404, "other tenant hidden");

  const link = expectJson(await http.post(`/tenants/${acme}/buckets/shared/links`, { method: "GET", key: "note.txt" }, restricted), 201, "sign tenant download");
  const url = new URL(str(link["url"], "download URL"));
  equal(url.pathname, `${base}/tenants/${acme}${path}`, "signed path names the tenant");
  const download = await fetch(url);
  equal([download.status, await download.text()], [200, `/tenants/${acme}`], "signed tenant download");
  url.pathname = `${base}/tenants/${beta}${path}`;
  equal((await fetch(url)).status, 401, "signed download cannot move to another tenant");

  url.pathname = `${base}/tenants/${acme}${path}`;
  const restrictedId = str(obj(created["key"], "key")["id"], "key.id");
  expectJson(await http.delete(`${base}/keys/${restrictedId}`, { token }), 200, "revoke Files key");
  equal((await fetch(url)).status, 401, "revoking a selected key stops its signed download");

  const copy = { sourceBucket: `tenant:${acme}:shared`, sourceKey: "note.txt", key: "copy.txt" };
  equal(code(await http.post("/buckets/shared/copy", copy, { token: key }), 404, "physical copy source"), "bucket_not_found", "project cannot copy from a physical tenant bucket");

  const listPage = async (scope: string, query: string, label: string) => {
    const page = expectJson(await http.get(`${base}${scope}/buckets${query}`, { token }), 200, label);
    return {
      items: arr(page["items"], `${label}.items`).map((item) => str(obj(item, "bucket")["name"], "bucket.name")),
      nextCursor: page["nextCursor"],
    };
  };
  const pageAll = async (scope: string, expected: readonly string[], label: string): Promise<void> => {
    let cursor: string | undefined;
    for (let i = 0; i < expected.length; i++) {
      const query = cursor === undefined ? "?limit=1" : `?limit=1&cursor=${encodeURIComponent(cursor)}`;
      const page = await listPage(scope, query, `${label} page ${i + 1}`);
      equal(page.items, [expected[i]], `${label} page ${i + 1} returns next bucket in order`);
      if (i + 1 < expected.length) {
        cursor = str(page.nextCursor, `${label} page ${i + 1} nextCursor`);
      } else {
        equal(page.nextCursor, undefined, `${label} terminal page has no nextCursor`);
      }
    }
  };

  equal(expectJson(await http.post(`${base}/buckets`, { name: "zeta" }, { token }), 201, "create project bucket after tenant prefix")["name"], "zeta", "project bucket name after tenant prefix");
  equal(expectJson(await http.post(`${base}/tenants/${acme}/buckets`, { name: "alpha" }, { token }), 201, "create second tenant bucket")["name"], "alpha", "tenant bucket logical name");

  await pageAll("", ["shared", "zeta"], "project buckets");
  await pageAll(`/tenants/${acme}`, ["alpha", "shared"], "acme buckets");
  await pageAll(`/tenants/${beta}`, ["shared"], "beta buckets");
  equal(await listPage("", `?limit=1&cursor=${encodeURIComponent(b64("k:zeta"))}`, "project empty terminal"), { items: [], nextCursor: undefined }, "project empty terminal page after last bucket");
  equal(await listPage(`/tenants/${acme}`, `?limit=1&cursor=${encodeURIComponent(b64("k:shared"))}`, "acme empty terminal"), { items: [], nextCursor: undefined }, "acme empty terminal page after last bucket");
}

export async function tenantKeys(ctx: Context): Promise<void> {
  const { http } = ctx;
  const registered = expectJson(
    await http.post("/auth/register", { email: `tenant-keys-${randomUUID().slice(0, 8)}@example.com`, password: "correct-horse-battery-staple", name: "keys" }),
    201,
    "register tenant-keys owner",
  );
  const token = str(registered["token"], "owner token");
  const projectId = str(expectJson(await http.post("/projects", { name: "tenantkeys" }, { token }), 201, "POST project")["id"], "project.id");
  const base = `/projects/${projectId}`;
  expectJson(
    await http.send("PUT", `${base}/tenancy`, { token, json: { personalDatabases: false, types: [{ key: "organization", label: "Organization", databases: [{ name: "main" }] }] } }),
    200,
    "PUT tenancy",
  );
  expectJson(await http.post(`${base}/databases`, { name: "plain" }, { token }), 201, "ordinary database");
  const ensure = async (externalId: string, credential = token): Promise<TenantDb> => {
    const tenantId = str(expectJson(await http.post(`${base}/tenants`, { type: "organization", externalId, displayName: externalId }, { token: credential }), 200, `ensure ${externalId}`)["id"], "tenant.id");
    const items = arr(expectJson(await http.get(`${base}/database-directory?tenantId=${tenantId}`, { token }), 200, "directory")["items"], "directory.items");
    return { tenantId, name: str(obj(obj(items[0], "item")["database"], "database")["name"], "database.name") };
  };
  const [acme1, acme2, beta] = [await ensure("acme-1"), await ensure("acme-2"), await ensure("beta-1")];
  const docs = (db: TenantDb | string) => `${base}/databases/${typeof db === "string" ? db : db.name}/collections/notes`;
  for (const db of [acme1, acme2, beta, "plain"]) {
    expectJson(await http.post(`${base}/databases/${typeof db === "string" ? db : db.name}/collections`, { name: "notes", mode: "Schemaless" }, { token }), 201, "notes");
    expectJson(await http.post(`${docs(db)}/documents`, { id: "secret", owner: typeof db === "string" ? db : db.tenantId }, { token }), 201, "seed");
  }
  const read = (db: TenantDb | string, credential: string) => http.get(`${docs(db)}/documents/secret`, { token: credential });

  const dataOnly = await createKey(http, { userToken: token, projectId }, "legacy-data", ["db:read", "db:write"]);
  const legacyManage = await createKey(http, { userToken: token, projectId }, "legacy-manage", ["db:read", "db:write", "tenancy:manage"]);
  const fullKey = await createKey(http, { userToken: token, projectId }, "mixed-reads");
  await tenantFiles(http, base, token, fullKey.secret, acme1.tenantId, beta.tenantId);
  const sdk = createClient({ url: http.baseUrl, apiKey: fullKey.secret });
  const plain = await sdk.db("plain").collection("notes").get("secret");
  ok(plain.ok && plain.data.data["owner"] === "plain", "the project read primes the SDK read cache");
  for (const db of [sdk.db(projectId, acme1.name), sdk.db(beta.name)]) {
    const note = await db.collection("notes").get("secret");
    ok(note.ok && note.data.data["owner"] === (db.name === acme1.name ? acme1.tenantId : beta.tenantId), "tenant reads still use the key after a project read");
  }
  equal(code(await read(acme1, dataOnly.secret), 404, "legacy data key on tenant"), "database_not_found", "a data key without tenancy:manage still sees no tenant");
  for (const db of [acme1, beta]) {
    expectJson(await read(db, legacyManage.secret), 200, "legacy tenancy:manage key reaches every tenant");
  }
  const listed = arr(expectJson(await http.get(`${base}/keys`, { token }), 200, "list keys")["items"], "keys").map((item, i) => obj(item, `key ${i}`));
  const tenantsOf = (id: string): JsonObject => obj(listed.find((item) => item["id"] === id)?.["tenants"], `${id}.tenants`);
  equal([tenantsOf(dataOnly.id)["mode"], tenantsOf(dataOnly.id)["derived"]], ["none", true], "old data key derives no tenants");
  equal([tenantsOf(legacyManage.id)["mode"], tenantsOf(legacyManage.id)["derived"]], ["all", true], "old tenancy key derives all tenants");

  equal(obj(obj(expectJson(await http.get("/discovery"), 200, "discovery")["capabilities"], "capabilities")["keys"], "keys")["tenantLimits"], true, "a fully upgraded fleet offers tenant limits");
  const created = expectJson(
    await http.post(`${base}/keys`, { name: "runtime", scopes: ["db:read", "db:write", "live:subscribe"], tenants: { mode: "selected", externalIdPrefixes: ["acme-"] }, projectDatabases: false }, { token }),
    201,
    "runtime key",
  );
  const runtime = { id: str(obj(created["key"], "key")["id"], "runtime.id"), secret: str(created["secret"], "runtime.secret") };
  equal([obj(created["key"], "key")["projectDatabases"], obj(created["key"], "key")["tenantTokens"]], [false, true], "runtime key flags");
  expectJson(await read(acme1, runtime.secret), 200, "runtime key reads acme-1");
  expectJson(await read(acme2, runtime.secret), 200, "runtime key reads acme-2");
  equal(code(await read(beta, runtime.secret), 404, "runtime key on beta"), "database_not_found", "beta is hidden");
  equal(code(await read("plain", runtime.secret), 404, "runtime key on plain"), "database_not_found", "project database is hidden");
  equal(code(await http.get(`${base}/databases`, { token: runtime.secret }), 403, "runtime list"), "project_databases_denied", "listing project databases refused");
  equal(code(await http.post(`${base}/tenants`, { type: "organization", externalId: "acme-9", displayName: "x" }, { token: runtime.secret }), 403, "runtime ensure"), "insufficient_scope", "data key cannot create tenants");
  equal(code(await http.send("DELETE", `${base}/databases/${acme1.name}`, { token: runtime.secret }), 403, "runtime delete"), "insufficient_scope", "data key cannot delete a tenant database");
  equal(code(await http.post(`${base}/webhooks`, { url: "http://127.0.0.1:9/x", events: ["document.created"], enabled: false }, { token: runtime.secret }), 403, "runtime webhook"), "insufficient_scope", "no webhooks");
  const later = await ensure("acme-3");
  expectJson(await http.post(`${base}/databases/${later.name}/collections`, { name: "notes", mode: "Schemaless" }, { token }), 201, "notes on the later tenant");
  expectJson(await http.post(`${docs(later)}/documents`, { id: "later" }, { token: runtime.secret }), 201, "a tenant created later is reached by its prefix");

  const provisioner = expectJson(
    await http.post(`${base}/keys`, { name: "provisioner", scopes: ["db:read", "tenancy:manage", "db:admin"], tenants: { mode: "selected", externalIdPrefixes: ["acme-"] } }, { token }),
    201,
    "provisioner key",
  );
  const provisionerSecret = str(provisioner["secret"], "provisioner.secret");
  equal((await ensure("acme-1", provisionerSecret)).tenantId, acme1.tenantId, "limited provisioner ensures a tenant in its group");
  equal(code(await http.post(`${base}/tenants`, { type: "organization", externalId: "beta-2", displayName: "x" }, { token: provisionerSecret }), 403, "provisioner outside"), "tenant_access_limited", "limited provisioner cannot create outside its group");
  equal(code(await http.get(`${base}/tenants/${beta.tenantId}`, { token: provisionerSecret }), 404, "provisioner get beta"), "tenant_not_found", "limited provisioner cannot see beta");
  const seen = arr(expectJson(await http.get(`${base}/tenants`, { token: provisionerSecret }), 200, "provisioner list")["items"], "items").map((item, i) => obj(item, `t${i}`)["externalId"]).sort();
  equal(seen, ["acme-1", "acme-2", "acme-3"], "limited provisioner lists only its group");
  equal(code(await http.send("PUT", `${base}/tenancy`, { token: provisionerSecret, json: { personalDatabases: false, types: [] } }), 403, "provisioner tenancy"), "tenant_access_limited", "limited provisioner cannot change project-wide tenancy");
  equal(code(await http.post(`${docs(acme1)}/documents`, { id: "p" }, { token: provisionerSecret }), 403, "provisioner write"), "insufficient_scope", "management without data scopes cannot write tenant data");
  const directory = (query: string, credential: string) => http.get(`${base}/database-directory${query}`, { token: credential });
  equal(code(await directory("?acrossTenants=true", provisionerSecret), 403, "provisioner across tenants"), "tenant_access_limited", "a limited provisioner cannot list every tenant's databases");
  equal(code(await directory(`?tenantId=${beta.tenantId}`, provisionerSecret), 404, "provisioner directory beta"), "tenant_not_found", "the directory hides tenants outside the group");
  equal(code(await directory(`?search=${beta.name}`, provisionerSecret), 200, "provisioner handle search"), "", "an exact handle search runs as an ordinary search");
  ok(!(await directory(`?search=${beta.name}`, provisionerSecret)).text.includes(beta.name), "an exact handle search does not reveal beta");
  ok(arr(expectJson(await directory(`?tenantId=${acme1.tenantId}`, provisionerSecret), 200, "provisioner directory acme")["items"], "items").length > 0, "the directory lists a tenant inside the group");
  const revisionOf = async (): Promise<unknown> => {
    const items = arr(expectJson(await directory(`?tenantId=${acme1.tenantId}&onlyRevisions=true&limit=200`, provisionerSecret), 200, "revisions")["items"], "items").map((item, i) => obj(item, `r${i}`));
    ok(items.every((item) => item["storageState"] === undefined && item["requests"] === undefined), "only revisions leaves the statistics out");
    return items.find((item) => obj(item["database"], "database")["name"] === acme1.name)?.["revision"];
  };
  const revision = str(await revisionOf(), "revision");
  expectJson(await read(acme1, runtime.secret), 200, "read acme-1");
  equal(await revisionOf(), revision, "reading keeps the revision");
  expectJson(await http.post(`${docs(acme1)}/documents`, { id: "revised" }, { token: runtime.secret }), 201, "write acme-1");
  ok(await revisionOf() !== revision, "a write changes the revision");
  equal(code(await directory("?acrossTenants=true&onlyRevisions=true", provisionerSecret), 403, "revisions across tenants"), "tenant_access_limited", "revisions follow the same access rules");
  equal(code(await directory("", runtime.secret), 403, "runtime directory"), "project_databases_denied", "a key without project databases cannot list them in the directory");
  equal(code(await http.get(`${base}/tenancy`, { token: dataOnly.secret }), 403, "legacy key tenancy"), "insufficient_scope", "an old data key still gets insufficient_scope on tenancy routes");

  const issued = expectJson(await http.post(`${base}/tenant-tokens`, { tenantId: acme1.tenantId, scopes: ["db:read"], ttlSeconds: 120 }, { token: runtime.secret }), 200, "issue token");
  const tenantToken = str(issued["token"], "token");
  expectJson(await read(acme1, tenantToken), 200, "token reads its tenant");
  equal(code(await http.post(`${docs(acme1)}/documents`, { id: "ro" }, { token: tenantToken }), 403, "read token write"), "insufficient_scope", "read-only token cannot write");
  for (const db of [acme2, beta, "plain"] as const) {
    equal(code(await read(db, tenantToken), 404, "token elsewhere"), "database_not_found", "token is limited to one tenant");
  }
  const seenByToken = obj(expectJson(await http.get("/auth/key", { token: tenantToken }), 200, "token /auth/key")["tenants"], "token tenants");
  equal([seenByToken["mode"], seenByToken["ids"], seenByToken["externalIdPrefixes"] ?? []], ["selected", [acme1.tenantId], []], "a token shows only its own tenant, not the key's other tenants");
  ok(arr(expectJson(await http.get(`${base}/database-directory?tenantId=${acme1.tenantId}`, { token: tenantToken }), 200, "token directory")["items"], "items").length > 0, "a token finds its own tenant's databases");
  equal(code(await http.get(`${base}/database-directory?tenantId=${acme2.tenantId}`, { token: tenantToken }), 404, "token directory acme-2"), "tenant_not_found", "a token cannot list another tenant");
  equal(code(await http.get(`${base}/database-directory`, { token: tenantToken }), 403, "token project directory"), "project_databases_denied", "a token cannot list project databases");
  for (const [method, path, json] of [["GET", `${base}/tenants`, undefined], ["GET", `${base}/databases`, undefined], ["GET", `${base}/keys`, undefined], ["POST", `${base}/tenant-tokens`, { tenantId: acme1.tenantId }], ["POST", `${base}/webhooks`, { url: "http://127.0.0.1:9/x", events: ["document.created"] }], ["DELETE", `${base}/databases/${acme1.name}`, undefined], ["GET", `${base}/databases/${acme1.name}/backups`, undefined]] as const) {
    ok((await http.send(method, path, { token: tenantToken, json })).status === 403, `token refused on ${method} ${path}`);
  }
  equal(code(await http.post(`${base}/tenant-tokens`, { tenantId: acme1.tenantId, scopes: ["db:admin"] }, { token: runtime.secret }), 403, "token above key"), "insufficient_scope", "a token never exceeds its key");
  equal(code(await http.post(`${base}/tenant-tokens`, { tenantId: beta.tenantId }, { token: runtime.secret }), 404, "token outside key"), "tenant_not_found", "no token for a tenant the key cannot reach");
  expectJson(await http.post(`${base}/tenant-tokens`, { tenantId: beta.tenantId }, { token: legacyManage.secret }), 200, "a key with derived all-tenant access issues tokens for any tenant");

  const now = Math.floor(Date.now() / 1000);
  const claims = { k: runtime.id, p: projectId, t: acme2.tenantId, s: "db:read,db:write", iat: now, exp: now + 300 };
  const local = mintTenantToken(runtime.secret, claims);
  expectJson(await http.post(`${docs(acme2)}/bulk/insert`, { documents: [{ id: "bulk1" }] }, { token: local }), 201, "locally minted token bulk-writes its tenant");
  equal(code(await http.post(`${base}/databases/${beta.name}/transactions`, { operations: [{ op: "Delete", collection: "notes", id: "secret" }] }, { token: local }), 404, "token transaction on beta"), "database_not_found", "transaction on another tenant refused");
  expectJson(await http.get(`${docs(acme1)}/documents/secret`, { token: local, headers: { "X-TerraScale-Database": acme2.name } }), 404, "a header cannot redirect a token");
  const liveToken = mintTenantToken(runtime.secret, { ...claims, s: "db:read,live:subscribe" });
  equal(code(await http.get(`${base}/databases/${beta.name}/live?collection=notes`, { token: liveToken }), 404, "live on another tenant"), "database_not_found", "live connection on another tenant refused");
  equal(code(await http.get(`${base}/databases/${beta.name}/live?collection=notes`, { token: local }), 403, "live without live scope"), "insufficient_scope", "a token without live:subscribe opens no stream");
  for (const [label, forged] of [
    ["other tenant", mintTenantToken(runtime.secret, { ...claims, t: beta.tenantId })],
    ["expired", mintTenantToken(runtime.secret, { ...claims, iat: now - 600, exp: now - 1 })],
    ["too long", mintTenantToken(runtime.secret, { ...claims, exp: now + 7200 })],
    ["more scopes", mintTenantToken(runtime.secret, { ...claims, s: "db:read,db:admin" })],
    ["wrong secret", mintTenantToken(dataOnly.secret, claims)],
    ["tampered", local.replace(/^ts_tt_[^.]+/, `ts_tt_${b64(JSON.stringify({ v: 1, ...claims, t: beta.tenantId }))}`)],
  ] as const) {
    const refused = label === "other tenant" ? await read(beta, forged) : await read(acme2, forged);
    ok(refused.status === 401 || refused.status === 404, `${label} token refused (${refused.status})`);
  }

  const reach = arr(expectJson(await http.get(`${base}/keys/${runtime.id}/tenants`, { token }), 200, "reach")["items"], "reach.items").map((item, i) => obj(item, `r${i}`));
  ok(reach.some((r) => r["tenantId"] === acme1.tenantId && r["via"] === "token"), "audit shows the token reaching acme-1");
  ok(reach.some((r) => r["tenantId"] === acme2.tenantId && r["via"] === "key"), "audit shows the key reaching acme-2");
  ok(!reach.some((r) => r["tenantId"] === beta.tenantId), "audit never shows beta");
  const fragment = await http.get(`/app/_/keys/reach?projectId=${projectId}&keyId=${runtime.id}`, { headers: { origin: http.baseUrl, cookie: `ts_session=${token}`, "datastar-request": "true" } });
  equal(fragment.status, 200, "console reach fragment");
  ok(fragment.text.includes(`keys-reach-${runtime.id}`) && fragment.text.includes(acme1.tenantId) && !fragment.text.includes(beta.tenantId), "the console loads the key's reach when its panel opens");
  const spacedKey = expectJson(await http.post(`${base}/keys`, { name: "spaced", scopes: ["db:read"], tenants: { mode: "selected", externalIdPrefixes: ["acme-1 "] }, projectDatabases: false }, { token }), 201, "spaced prefix key");
  equal(obj(obj(spacedKey["key"], "key")["tenants"], "tenants")["externalIdPrefixes"], ["acme-1 "], "a prefix keeps its spaces");
  equal(code(await read(acme1, str(spacedKey["secret"], "spaced.secret")), 404, "spaced prefix on acme-1"), "database_not_found", "a prefix with a trailing space does not reach acme-1");

  expectJson(await http.send("PATCH", `${base}/keys/${legacyManage.id}`, { token, json: { scopes: ["db:read", "db:write"], tenants: { mode: "selected", ids: [beta.tenantId] } } }), 200, "narrow the old key in place");
  expectJson(await read(beta, legacyManage.secret), 200, "narrowed key keeps beta");
  equal(code(await read(acme1, legacyManage.secret), 404, "narrowed key acme"), "database_not_found", "narrowed key loses acme-1 at once");

  expectJson(await http.post(`${base}/keys/${runtime.id}/rotate`, {}, { token }), 200, "rotate runtime");
  ok((await read(acme2, local)).status === 401, "rotation ends tokens signed with the old secret");
  const replacement = await createKey(http, { userToken: token, projectId }, "short", ["db:read"]);
  const shortToken = mintTenantToken(replacement.secret, { ...claims, k: replacement.id, s: "db:read" });
  equal(code(await read(acme2, shortToken), 401, "derived none key token"), "unauthorized", "a key with no tenants mints useless tokens");
  const revoking = expectJson(await http.post(`${base}/keys`, { name: "revoked", scopes: ["db:read"], tenants: { mode: "all" } }, { token }), 201, "revocable key");
  const revokedId = str(obj(revoking["key"], "key")["id"], "revoked.id");
  const revokedToken = mintTenantToken(str(revoking["secret"], "secret"), { ...claims, k: revokedId, s: "db:read" });
  expectJson(await read(acme2, revokedToken), 200, "token works before revoke");
  expectJson(await http.send("DELETE", `${base}/keys/${revokedId}`, { token }), 200, "revoke");
  equal(code(await read(acme2, revokedToken), 401, "revoked token"), "key_revoked", "revoking the key ends its tokens on the next request");
  equal(code(await read(acme2, str(revoking["secret"], "secret")), 401, "revoked key"), "key_revoked", "a revoked key says so");
  for (const credential of [str(revoking["secret"], "secret"), revokedToken]) {
    equal(code(await http.get("/auth/key", { token: credential }), 401, "revoked /auth/key"), "key_revoked", "GET /auth/key says key_revoked too");
  }
  equal(code(await http.get("/projects", { token: str(revoking["secret"], "secret") }), 401, "revoked /projects"), "key_revoked", "account routes say key_revoked too");
  equal(code(await read(acme2, "ts_key_neverissued0000000000000000000000"), 401, "unknown key"), "unauthorized", "an unknown key stays a plain 401");
}

const untilStatus = async (label: string, probe: () => Promise<number>, status: number): Promise<void> => {
  const deadline = performance.now() + 5_000;
  let last = 0;
  while (performance.now() < deadline) {
    last = await probe();
    if (last === status) {
      return;
    }
    await new Promise((resolve) => setTimeout(resolve, 20));
  }
  throw new Error(`${label}: still ${last} after 5000ms, expected ${status}`);
};

export const keyChangeAcrossNodes = async (writer: HttpClient, reader: HttpClient, projectBase: string, token: string): Promise<{ narrowMs: number; revokeMs: number }> => {
  const created = expectJson(await writer.post(`${projectBase}/keys`, { name: "repl-key", scopes: ["read"] }, { token }), 201, "create key on gru-1");
  const keyId = str(obj(created["key"], "created.key")["id"], "key.id");
  const secret = str(created["secret"], "key secret");
  const probe = async (): Promise<number> => (await reader.get(`${projectBase}/databases`, { token: secret })).status;
  await untilStatus("fra-1 accepts the replicated key", probe, 200);
  const narrowedAt = performance.now();
  expectJson(await writer.send("PATCH", `${projectBase}/keys/${keyId}`, { token, json: { projectDatabases: false } }), 200, "narrow key on gru-1");
  await untilStatus("fra-1 applies the narrowed key", probe, 403);
  const narrowMs = performance.now() - narrowedAt;
  const revokedAt = performance.now();
  expectJson(await writer.delete(`${projectBase}/keys/${keyId}`, { token }), 200, "revoke key on gru-1");
  await untilStatus("fra-1 rejects the revoked key", probe, 401);
  equal(str(obj((await reader.get(`${projectBase}/databases`, { token: secret })).body, "revoked body")["code"], "code"), "key_revoked", "fra-1 answers key_revoked");
  return { narrowMs, revokeMs: performance.now() - revokedAt };
};
