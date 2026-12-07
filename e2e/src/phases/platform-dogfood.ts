import { randomUUID } from "node:crypto";
import { arr, equal, fail, isObject, obj, ok, str, type JsonObject } from "../assert.ts";
import type { Context } from "../context.ts";
import { expectJson, expectStatus } from "../http.ts";
import { linkToken, waitForMail } from "../mail.ts";
import type { Step } from "../runner.ts";
import { PLATFORM_OWNER_EMAIL } from "../server.ts";

const projectId = "00000000000000000000000001";
const databaseId = "00000000000000000000000002";
const project = `/projects/${projectId}`;
const system = `${project}/databases/system`;
const coreCollections = ["users", "sessions", "projects", "databases", "api_keys", "api_key_ledger", "mail_outbox", "audit_logs", "plans"];

const delay = (ms: number): Promise<void> => new Promise((resolve) => setTimeout(resolve, ms));

const items = (body: JsonObject, label: string): JsonObject[] =>
  arr(body["items"], `${label}.items`).map((item, i) => obj(item, `${label}.items[${i}]`));

const eq = (field: string, value: string): JsonObject => ({ where: { op: "Eq", field, value } });

export async function platformDogfoodPhase(ctx: Context, step: Step): Promise<void> {
  const { http } = ctx;
  const password = "platform-owner-password-1234";
  let token = "";
  let ownerUserId = "";
  let initialSystemCollections: string[] = [];
  let verifyToken = "";

  const projectIds = async (label: string): Promise<string[]> =>
    items(expectJson(await http.get("/projects", { token }), 200, label), label).map((p) => str(p["id"], `${label}.id`));

  await step("unverified owner cannot claim the platform project", async () => {
    const reg = expectJson(await http.post("/auth/register", { email: PLATFORM_OWNER_EMAIL, password, name: "Platform Owner" }), 201, "register platform owner");
    token = str(reg["token"], "platform owner token");
    ownerUserId = str(obj(reg["user"], "platform owner user")["id"], "platform owner id");
    ok(!(await projectIds("GET /projects unverified")).includes(projectId), "unverified owner must not see the platform project");
  });

  await step("email verification provisions terrascale/system", async () => {
    verifyToken = linkToken(await waitForMail(ctx.mailDir, PLATFORM_OWNER_EMAIL, "Verify", new Set<string>()), "/verify-email");
    equal(expectJson(await http.post("/auth/verify-email", { token: verifyToken }, { token }), 200, "verify platform owner")["verified"], true, "verified");
    const listed = items(expectJson(await http.get("/projects", { token }), 200, "GET /projects verified"), "projects");
    const platform = obj(listed.find((p) => p["id"] === projectId), "platform project entry");
    equal([platform["name"], platform["isPlatform"]], ["terrascale", true], "platform project name and flag");
    const dbs = items(expectJson(await http.get(`${project}/databases`, { token }), 200, "GET platform databases"), "databases");
    const db = obj(dbs.find((d) => d["id"] === databaseId), "system database entry");
    equal([db["name"], db["isPlatform"]], ["system", true], "system database name and flag");
    const names = items(expectJson(await http.get(`${system}/collections`, { token }), 200, "GET system collections"), "collections").map((c) => str(c["name"], "collection.name"));
    initialSystemCollections = names;
    for (const name of coreCollections) {
      ok(names.includes(name), `terrascale/system must expose ${name}`);
    }
  });

  await step("mail_outbox records delivered mail in terrascale/system", async () => {
    const deadline = Date.now() + 3_000;
    let record: JsonObject | undefined;
    while (record === undefined) {
      const res = expectJson(await http.post(`${system}/collections/mail_outbox/query`, eq("recipient", PLATFORM_OWNER_EMAIL), { token }), 200, "query mail_outbox");
      const found = items(res, "mail_outbox").find((d) => isObject(d["data"]) && d["data"]["status"] === "sent");
      if (found !== undefined) {
        record = found;
      } else if (Date.now() > deadline) {
        fail(`no sent mail_outbox record for ${PLATFORM_OWNER_EMAIL}: ${JSON.stringify(res).slice(0, 400)}`);
      } else {
        await delay(50);
      }
    }
    const data = obj(record["data"], "mail_outbox record data");
    equal(data["recipient"], PLATFORM_OWNER_EMAIL, "mail_outbox recipient");
    equal(data["status"], "sent", "mail_outbox status");
  });

  await step("full read, write and schema lifecycle on terrascale/system", async () => {
    const users = items(expectJson(await http.post(`${system}/collections/users/query`, eq("email", PLATFORM_OWNER_EMAIL), { token }), 200, "query users"), "users");
    equal(users.length, 1, "platform owner present in users");
    const col = `${system}/collections/dogfood_notes`;
    expectJson(await http.post(`${system}/collections`, { name: "dogfood_notes", mode: "Schemaless" }, { token }), 201, "create dogfood_notes");
    expectJson(await http.post(`${col}/documents`, { id: "n1", title: "dogfood", rank: 1 }, { token }), 201, "insert n1");
    equal(obj(expectJson(await http.get(`${col}/documents/n1`, { token }), 200, "read n1")["data"], "n1.data")["title"], "dogfood", "n1.title");
    equal(obj(expectJson(await http.send("PATCH", `${col}/documents/n1`, { token, json: { rank: 2 } }), 200, "patch n1")["data"], "n1 patched")["rank"], 2, "n1.rank");
    expectJson(await http.delete(`${col}/documents/n1`, { token }), 200, "delete n1");
    expectStatus(await http.get(`${col}/documents/n1`, { token }), 404, "n1 deleted");
    expectStatus(await http.delete(col, { token }), 200, "drop dogfood_notes");
    expectStatus(await http.get(col, { token }), 404, "dogfood_notes dropped");
  });

  await step("dashboard renders the platform workspace", async () => {
    const headers = { cookie: `ts_session=${token}`, "datastar-request": "true" };
    const dbsTab = await http.get(`/app/_/tabs/databases?projectId=${projectId}`, { headers });
    expectStatus(dbsTab, 200, "dashboard databases tab");
    ok(dbsTab.text.includes("Platform"), "databases tab shows the Platform badge");
    const explorer = await http.get(`/app/_/tabs/explorer?projectId=${projectId}&db=system&col=mail_outbox`, { headers });
    expectStatus(explorer, 200, "dashboard explorer tab");
    ok(explorer.text.includes("mail_outbox"), "explorer shows mail_outbox");
    ok(explorer.text.includes(PLATFORM_OWNER_EMAIL), "explorer shows the owner mail record");
  });

  await step("outsiders, keys and non-owner members are denied and platform resources are protected", async () => {
    const outsiderEmail = `outsider-${randomUUID().slice(0, 8)}@example.com`;
    const outsider = expectJson(await http.post("/auth/register", { email: outsiderEmail, password, name: "Outsider" }), 201, "register outsider");
    const outsiderToken = str(outsider["token"], "outsider token");
    const denied = await http.get(`${system}/collections`, { token: outsiderToken });
    ok(denied.status === 404 || denied.status === 403, `outsider system collections: expected 404 or 403 but got ${denied.status}`);

    const key = expectJson(await http.post(`${project}/keys`, { name: "dogfood-admin-key", scopes: ["read", "write", "admin"] }, { token }), 201, "create platform api key");
    const keyDenied = expectJson(await http.get(`${system}/collections`, { token: str(key["secret"], "api key secret") }), 403, "api key denied on system db");
    equal(keyDenied["code"], "platform_owner_only", "api key error code");

    const invite = expectJson(await http.post(`${project}/members/invite`, { email: outsiderEmail, role: "admin" }, { token }), 201, "invite non-owner admin");
    expectJson(await http.post("/projects/invites/accept", { token: str(invite["token"], "invite token") }, { token: outsiderToken }), 200, "accept platform invite");
    const memberDbs = items(expectJson(await http.get(`${project}/databases`, { token: outsiderToken }), 200, "member list databases"), "member databases");
    ok(!memberDbs.some((d) => d["name"] === "system"), "non-owner member must not see system in database list");
    const memberDenied = expectJson(await http.get(`${system}/collections`, { token: outsiderToken }), 403, "non-owner member denied on system db");
    equal(memberDenied["code"], "platform_owner_only", "member error code");

    const backupList = expectJson(await http.get(`${system}/backups`, { token }), 200, "list system backups");
    equal(obj(backupList["schedule"], "system backup schedule")["enabled"], false, "system backup schedule disabled");

    for (const colName of initialSystemCollections) {
      expectStatus(await http.delete(`${system}/collections/${colName}`, { token }), 409, `drop core collection ${colName}`);
    }

    expectStatus(await http.delete(project, { token }), 409, "DELETE platform project");
    expectStatus(await http.send("PATCH", project, { token, json: { name: "renamed" } }), 409, "PATCH platform project");
    expectStatus(await http.delete(system, { token }), 409, "DELETE system database");
    expectStatus(await http.send("POST", `${system}/evict`, { token }), 409, "evict system database");
    expectStatus(await http.post(`${system}/backups`, { label: "blocked" }, { token }), 409, "backup system database");
    expectStatus(await http.post(`${system}/collections/users/fields`, { field: { name: "extra_col", type: "Text" } }, { token }), 409, "add field on core system collection");
    expectStatus(await http.delete(`${system}/collections/users/fields/email`, { token }), 409, "drop field on core system collection");
    expectStatus(await http.post(`${system}/collections/users/indexes`, { name: "bad_idx", fields: ["name"] }, { token }), 409, "create index on core system collection");
    expectStatus(await http.delete(`${system}/collections/users/indexes/users_email`, { token }), 409, "drop index on core system collection");
    expectStatus(await http.delete(`${system}/collections/projects/documents/${projectId}`, { token }), 409, "delete platform project document");
    expectStatus(await http.send("PATCH", `${system}/collections/projects/documents/${projectId}`, { token, json: { owner_id: "hijacked" } }), 409, "patch platform project owner_id");
    expectStatus(await http.send("PATCH", `${system}/collections/projects/documents/${projectId}`, { token, json: { name: "renamed" } }), 409, "patch platform project name");
    expectStatus(await http.send("PUT", `${system}/collections/projects/documents/${projectId}`, { token, json: { name: "terrascale" } }), 409, "upsert platform project missing owner_id");
    expectStatus(await http.delete(`${system}/collections/databases/documents/${databaseId}`, { token }), 409, "delete system database document");
    expectStatus(await http.delete(`${system}/collections/users/documents/${ownerUserId}`, { token }), 409, "delete platform owner user document");
    expectStatus(await http.send("DELETE", "/auth/me", { token, json: { password } }), 409, "DELETE /auth/me for platform owner");
    expectStatus(await http.post(`${system}/collections/projects/bulk/delete`, eq("name", "terrascale"), { token }), 409, "bulk delete system projects");
    expectStatus(await http.post(`${system}/collections/projects/bulk/update`, { where: { op: "Eq", field: "name", value: "terrascale" }, set: { name: "renamed" } }, { token }), 409, "bulk update system projects");
    ok((await projectIds("GET /projects after guards")).includes(projectId), "platform project survives guarded mutations");
  });
}
