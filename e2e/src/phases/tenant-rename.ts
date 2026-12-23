import { randomUUID } from "node:crypto";
import { arr, equal, obj, ok, str, type JsonObject } from "../assert.ts";
import type { Context } from "../context.ts";
import { expectJson, type HttpClient } from "../http.ts";
import { createKey } from "../tenant.ts";

const renames = async (http: HttpClient, base: string, token: string): Promise<JsonObject[]> =>
  arr(expectJson(await http.get(`${base}/audit`, { token }), 200, "audit log")["items"], "audit.items").map((item, i) => obj(item, `audit[${i}]`)).filter((entry) => entry["action"] === "tenant.renamed");

export async function tenantRename(ctx: Context): Promise<void> {
  const { http } = ctx;
  const registered = expectJson(
    await http.post("/auth/register", { email: `tenant-rename-${randomUUID().slice(0, 8)}@example.com`, password: "correct-horse-battery-staple", name: "tenant rename" }),
    201,
    "register tenant rename owner",
  );
  const token = str(registered["token"], "tenant rename token");
  const projectId = str(expectJson(await http.post("/projects", { name: "tenant_rename" }, { token }), 201, "POST tenant rename project")["id"], "project.id");
  const base = `/projects/${projectId}`;
  const type = { key: "organization", label: "Organization", databases: [{ name: "main" }] };
  expectJson(await http.send("PUT", `${base}/tenancy`, { token, json: { personalDatabases: false, types: [type] } }), 200, "PUT tenancy");
  const ensure = (body: JsonObject, credential = token) => http.post(`${base}/tenants`, { type: "organization", externalId: "acme", ...body }, { token: credential });
  const search = async (text: string): Promise<unknown[]> =>
    arr(expectJson(await http.get(`${base}/tenants?search=${encodeURIComponent(text)}`, { token }), 200, `search ${text}`)["items"], "tenants.items").map((item, i) => obj(item, `tenants[${i}]`)["displayName"]);

  expectJson(await ensure({}), 400, "a new tenant needs a name");
  const id = str(expectJson(await ensure({ displayName: "Acme" }), 200, "create Acme")["id"], "tenant.id");
  for (const [body, label] of [[{}, "no name"], [{ displayName: "Acme" }, "the same name"], [{ displayName: " Acme " }, "the same name with spaces"]] as const) {
    const same = expectJson(await ensure(body), 200, label);
    equal([same["id"], same["displayName"]], [id, "Acme"], `${label} keeps the tenant and its name`);
  }
  expectJson(await ensure({ displayName: " " }), 400, "an empty name is refused");
  equal((await renames(http, base, token)).length, 0, "calls that change nothing leave no audit entry");

  const reader = await createKey(http, { userToken: token, projectId }, "rename-reader", ["read"]);
  expectJson(await ensure({ displayName: "Hijacked" }, reader.secret), 403, "a read key cannot rename");
  const spaced = expectJson(await http.post(`${base}/keys`, { name: "spaced", scopes: ["tenancy:manage"], tenants: { mode: "selected", externalIdPrefixes: ["acme "] }, projectDatabases: false }, { token }), 201, "key for another prefix");
  const outside = expectJson(await ensure({ externalId: "acme ", displayName: "Hijacked" }, str(spaced["secret"], "spaced.secret")), 403, "a key cannot rename a tenant outside its prefix");
  equal(outside["code"], "tenant_access_limited", "the refusal names the tenant limit");
  const padded = expectJson(await ensure({ type: " organization ", externalId: " acme " }), 200, "spaces around the external ID");
  equal([padded["id"], padded["displayName"]], [id, "Acme"], "the refused rename changed nothing");
  const renamed = expectJson(await ensure({ displayName: "Zenith" }), 200, "rename to Zenith");
  equal([renamed["id"], renamed["displayName"], renamed["externalId"]], [id, "Zenith", "acme"], "the answer holds the new name");
  equal(expectJson(await http.get(`${base}/tenants/${id}`, { token }), 200, "read Zenith")["displayName"], "Zenith", "the new name is stored");
  equal([await search("zen"), await search("Acm")], [["Zenith"], []], "search follows the new name");
  const entries = await renames(http, base, token);
  equal(entries.map((entry) => [entry["targetId"], entry["metadata"]]), [[id, { from: "Acme", to: "Zenith" }]], "the audit log shows the change once");
  const directory = arr(expectJson(await http.get(`${base}/database-directory?tenantId=${id}`, { token }), 200, "databases after the rename")["items"], "directory.items");
  equal(directory.length, 1, "a rename reserves no second database");
}

export async function renamedInEveryRegion(regions: readonly HttpClient[], base: string, token: string, externalId: string, tenantId: string): Promise<void> {
  const rename = async (http: HttpClient, displayName: string): Promise<void> => {
    equal(expectJson(await http.post(`${base}/tenants`, { type: "organization", externalId, displayName }, { token }), 200, `rename to ${displayName}`)["displayName"], displayName, "renamed");
  };
  const settles = async (label: string, done: (names: unknown[]) => boolean): Promise<void> => {
    const deadline = Date.now() + 10_000;
    for (;;) {
      const names = await Promise.all(regions.map(async (http) => expectJson(await http.get(`${base}/tenants/${tenantId}`, { token }), 200, "tenant name")["displayName"]));
      if (done(names)) {
        return;
      }
      ok(Date.now() < deadline, `${label}: ${names.join(", ")}`);
      await new Promise((resolve) => setTimeout(resolve, 100));
    }
  };
  for (const [i, http] of regions.entries()) {
    await rename(http, `Split name ${i}`);
    await settles("a rename reaches every region", (names) => names.every((name) => name === `Split name ${i}`));
  }
  await Promise.all(regions.map((http, i) => rename(http, `Together ${i}`)));
  await settles("simultaneous renames end the same in every region", (names) => new Set(names).size === 1 && String(names[0]).startsWith("Together "));
  await rename(regions[0] as HttpClient, "Split Club");
  await settles("the last rename stays", (names) => names.every((name) => name === "Split Club"));
}
