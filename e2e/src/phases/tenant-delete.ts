import { randomUUID } from "node:crypto";
import { arr, equal, obj, ok, str, type JsonObject } from "../assert.ts";
import type { Context } from "../context.ts";
import { expectJson, type HttpClient, type HttpResponse } from "../http.ts";
import { mintTenantToken } from "./tenant-keys.ts";

export type LimitedKey = { readonly id: string; readonly secret: string };

export const codeOf = (response: HttpResponse, status: number, label: string): string => {
  equal(response.status, status, `${label} (${response.text.slice(0, 300)})`);
  return str(obj(response.body, label)["code"], `${label}.code`);
};

export class TenantProject {
  readonly base: string;
  readonly projectId: string;
  readonly token: string;

  constructor(projectId: string, token: string) {
    this.projectId = projectId;
    this.token = token;
    this.base = `/projects/${projectId}`;
  }

  async enable(http: HttpClient): Promise<void> {
    const types = [{ key: "organization", label: "Organization", databases: [] }];
    expectJson(await http.send("PUT", `${this.base}/tenancy`, { token: this.token, json: { personalDatabases: false, types } }), 200, "PUT tenancy");
  }

  ensure(http: HttpClient, externalId: string, displayName = externalId, credential = this.token): Promise<HttpResponse> {
    return http.post(`${this.base}/tenants`, { type: "organization", externalId, displayName }, { token: credential });
  }

  async create(http: HttpClient, externalId: string): Promise<string> {
    return str(expectJson(await this.ensure(http, externalId), 200, `create ${externalId}`)["id"], "tenant.id");
  }

  addDatabase(http: HttpClient, tenantId: string, name = "main"): Promise<HttpResponse> {
    return http.post(`${this.base}/tenants/${tenantId}/databases`, { name }, { token: this.token });
  }

  async database(http: HttpClient, tenantId: string, name = "main"): Promise<string> {
    return str(expectJson(await this.addDatabase(http, tenantId, name), 200, `database of ${tenantId}`)["name"], "database.name");
  }

  removeDatabase(http: HttpClient, name: string): Promise<HttpResponse> {
    return http.delete(`${this.base}/databases/${name}`, { token: this.token });
  }

  remove(http: HttpClient, tenantId: string, credential = this.token): Promise<HttpResponse> {
    return http.delete(`${this.base}/tenants/${tenantId}`, { token: credential });
  }

  read(http: HttpClient, tenantId: string, credential = this.token): Promise<HttpResponse> {
    return http.get(`${this.base}/tenants/${tenantId}`, { token: credential });
  }

  async key(http: HttpClient, name: string, tenants: JsonObject, extra: JsonObject = {}): Promise<LimitedKey> {
    const body = { name, scopes: ["db:read", "db:write", "tenancy:manage"], tenants, projectDatabases: false, ...extra };
    const created = expectJson(await http.post(`${this.base}/keys`, body, { token: this.token }), 201, `key ${name}`);
    return { id: str(obj(created["key"], "key")["id"], "key.id"), secret: str(created["secret"], "key.secret") };
  }

  async named(http: HttpClient, externalId: string): Promise<JsonObject[]> {
    const listed = expectJson(await http.get(`${this.base}/tenants?search=${encodeURIComponent(externalId)}`, { token: this.token }), 200, "search tenants");
    return arr(listed["items"], "tenants").map((item) => obj(item, "tenant")).filter((tenant) => tenant["externalId"] === externalId);
  }

  async tenantDatabases(http: HttpClient): Promise<{ readonly name: string; readonly tenantId: string }[]> {
    const listed = expectJson(await http.get(`${this.base}/database-directory?acrossTenants=true&limit=100`, { token: this.token }), 200, "directory");
    return arr(listed["items"], "directory").map((item) => {
      const database = obj(obj(item, "item")["database"], "database");
      return { name: str(database["name"], "name"), tenantId: str(obj(database["tenant"], "tenant")["tenantId"], "tenantId") };
    });
  }
}

export async function tenantDelete(ctx: Context): Promise<void> {
  const { http } = ctx;
  const register = async (name: string): Promise<string> =>
    str(expectJson(await http.post("/auth/register", { email: `${name}-${randomUUID().slice(0, 8)}@example.com`, password: "correct-horse-battery-staple", name }), 201, `register ${name}`)["token"], "token");
  const token = await register("tenant-delete");
  const projectId = str(expectJson(await http.post("/projects", { name: "tenant_delete" }, { token }), 201, "project")["id"], "project.id");
  const project = new TenantProject(projectId, token);
  await project.enable(http);
  const [acme, other] = [await project.create(http, "acme"), await project.create(http, "other")];
  const [first, second, kept] = [await project.database(http, acme), await project.database(http, acme, "files"), await project.database(http, other)];
  expectJson(await http.post(`${project.base}/databases/${kept}/collections`, { name: "notes", mode: "Schemaless" }, { token }), 201, "notes of the other tenant");

  const only = await project.key(http, "only-acme", { mode: "selected", ids: [acme] });
  const both = await project.key(http, "both", { mode: "selected", ids: [acme, other] });
  const wide = await project.key(http, "acme-and-project", { mode: "selected", ids: [acme] }, { projectDatabases: true });
  const typed = await project.key(http, "by-type", { mode: "selected", types: ["organization"] });
  const all = await project.key(http, "all", { mode: "all" }, { scopes: ["db:read", "db:write", "db:admin", "tenancy:manage"] });
  const data = await project.key(http, "data", { mode: "all" }, { scopes: ["db:read", "db:write", "db:admin"] });
  const seconds = Math.floor(Date.now() / 1000);
  const tenantToken = mintTenantToken(all.secret, { k: all.id, p: projectId, t: acme, s: "db:read,db:admin", iat: seconds, exp: seconds + 600 });
  expectJson(await http.get(`${project.base}/databases/${first}`, { token: tenantToken }), 200, "the tenant token works before the delete");

  const refused = await project.remove(http, acme);
  equal(codeOf(refused, 409, "delete with databases"), "tenant_has_databases", "a tenant with databases stays");
  const body = obj(refused.body, "409 body");
  equal([...arr(body["databases"], "databases")].sort(), [first, second].sort(), "the answer names the databases");
  ok(str(body["message"], "message").includes(first), "the message names them too");
  expectJson(await http.get(`${project.base}/databases/${first}`, { token: only.secret }), 200, "a refused delete revokes nothing");
  expectJson(await http.get(`${project.base}/databases/${first}`, { token: tenantToken }), 200, "a refused delete ends no token");

  const stranger = await register("tenant-stranger");
  ok([403, 404].includes((await project.remove(http, acme, stranger)).status), "another account cannot delete");
  for (const [credential, label] of [[only, "its own key"], [both, "a key for two tenants"], [typed, "a key limited by type"]] as const) {
    equal(codeOf(await project.remove(http, acme, credential.secret), 403, label), "tenant_access_limited", `${label} cannot delete`);
  }
  equal(codeOf(await project.remove(http, acme, data.secret), 403, "a data key"), "insufficient_scope", "a key that cannot create tenants cannot delete");
  equal((await project.remove(http, acme, tenantToken)).status, 403, "a tenant token cannot delete");

  for (const name of [first, second]) {
    expectJson(await project.removeDatabase(http, name), 200, `delete ${name}`);
  }
  const buckets = `${project.base}/tenants/${acme}/buckets`;
  expectJson(await http.post(buckets, { name: "docs" }, { token }), 201, "create last tenant bucket");
  equal(codeOf(await project.remove(http, acme), 409, "delete with bucket"), "tenant_has_buckets", "a tenant with a bucket stays");
  expectJson(await http.delete(`${buckets}/docs`, { token }), 200, "remove last bucket");
  equal(expectJson(await project.remove(http, acme, all.secret), 200, "a key for all tenants deletes"), { id: acme, deleted: true }, "the answer");
  equal(codeOf(await project.remove(http, acme), 404, "the second call"), "tenant_not_found", "a repeat is safe");
  equal(codeOf(await project.read(http, acme), 404, "read the deleted tenant"), "tenant_not_found", "the tenant is gone");
  equal(codeOf(await project.addDatabase(http, acme), 404, "a database in the deleted tenant"), "tenant_not_found", "no database can be added");
  equal(await project.named(http, "acme"), [], "it is not listed");
  equal(codeOf(await http.get("/auth/key", { token: only.secret }), 401, "its own key"), "key_revoked", "its own key is revoked");
  const tenantsOf = async (key: LimitedKey): Promise<unknown> => {
    const seen = obj(expectJson(await http.get("/auth/key", { token: key.secret }), 200, "key")["tenants"], "tenants");
    return [seen["mode"], seen["ids"]];
  };
  equal(await tenantsOf(both), ["selected", [other]], "a key for two tenants keeps the other");
  equal(await tenantsOf(wide), ["none", []], "a key that also reaches project databases keeps only those");
  expectJson(await http.get(`${project.base}/databases/${kept}`, { token: both.secret }), 200, "the other tenant still works");
  equal(codeOf(await http.get(`${project.base}/databases/${kept}`, { token: tenantToken }), 401, "the tenant token"), "key_revoked", "the tenant token has ended");

  const seen = new Set([acme]);
  for (let round = 0; round < 3; round++) {
    const again = await project.create(http, "acme");
    ok(!seen.has(again), "the same name gets an ID that was never used");
    seen.add(again);
    equal(await project.create(http, "acme"), again, "ensuring it once more returns the same tenant");
    const database = await project.database(http, again);
    ok(![first, second].includes(database), "its database has a new name");
    equal((await http.get(`${project.base}/databases/${database}`, { token: both.secret })).status, 404, "an old key does not open the new tenant");
    equal((await http.get(`${project.base}/databases/${database}`, { token: tenantToken })).status, 401, "an old token does not open the new tenant");
    const own = await project.key(http, `own-${round}`, { mode: "selected", ids: [again] });
    equal(expectJson(await project.ensure(http, "acme", `Acme ${round}`, own.secret), 200, "its own key renames it")["id"], again, "a key by ID follows the new ID");
    expectJson(await project.removeDatabase(http, database), 200, "delete the new database");
    expectJson(await project.remove(http, again), 200, "delete the new tenant");
    equal(codeOf(await project.ensure(http, "acme", "Acme", own.secret), 401, "the key of the deleted tenant"), "key_revoked", "it cannot create the tenant again");
  }

  const entries = arr(expectJson(await http.get(`${project.base}/audit?limit=100`, { token }), 200, "audit")["items"], "audit").map((item) => obj(item, "entry")).filter((entry) => entry["action"] === "tenant.deleted");
  equal(entries.map((entry) => entry["targetId"]).sort(), [...seen].sort(), "the audit log shows each delete once");
}
