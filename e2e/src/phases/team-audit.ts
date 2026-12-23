import { randomUUID } from "node:crypto";
import { createClient } from "../../../sdk/ts/dist/index.js";
import { arr, equal, field, isObject, num, obj, ok, str, type JsonObject } from "../assert.ts";
import type { Context } from "../context.ts";
import { expectJson, expectStatus, type HttpClient } from "../http.ts";
import { linkToken, waitForMail } from "../mail.ts";
import type { Step } from "../runner.ts";
import { assertDialogContract, assertSharedConfirm } from "../dialog-contract.ts";
import { createKey, createTenant, type Tenant } from "../tenant.ts";

type Person = {
  readonly email: string;
  readonly token: string;
  readonly userId: string;
};

async function register(http: HttpClient, prefix: string): Promise<Person> {
  const email = `${prefix}-${randomUUID().slice(0, 8)}@example.com`;
  const body = expectJson(await http.post("/auth/register", { email, password: "correct-horse-battery-staple", name: prefix }), 201, `register ${prefix}`);
  return { email, token: str(body["token"], `${prefix}.token`), userId: str(field(body, "user.id", prefix), `${prefix}.id`) };
}

const actions = (body: JsonObject, label: string): string[] =>
  arr(body["items"], `${label}.items`).map((item, i) => str(obj(item, `${label}[${i}]`)["action"], `${label}[${i}].action`));

const errorCode = (body: JsonObject): unknown => body["code"];

export async function teamAuditPhase(ctx: Context, step: Step): Promise<void> {
  const { http } = ctx;
  let owner: Tenant | undefined;
  let viewer: Person | undefined;
  let base = "";

  await step("preview and accept a project invite with the invited account", async () => {
    const seen = new Set<string>();
    owner = await createTenant(http, "team_owner", "teamdb", true);
    const verifyToken = linkToken(await waitForMail(ctx.mailDir, owner.email, "Verify", seen), "/verify-email");
    expectJson(await http.post("/auth/verify-email", { token: verifyToken }, { token: owner.userToken }), 200, "verify team owner email");
    const verifiedKey = await createKey(http, owner, "team_owner-verified-key");
    owner = { ...owner, key: verifiedKey.secret };
    viewer = await register(http, "team-viewer");
    const intruder = await register(http, "team-intruder");
    base = `/projects/${owner.projectId}`;
    const invite = expectJson(await http.post(`${base}/members/invite`, { email: viewer.email.toUpperCase(), role: "viewer" }, { token: owner.userToken }), 201, "invite viewer");
    equal(field(invite, "invite.email", "invite"), viewer.email, "invite email normalized");
    equal(field(invite, "invite.role", "invite"), "viewer", "invite role");
    const token = str(invite["token"], "invite.token");
    ok(str(invite["acceptUrl"], "invite.acceptUrl").includes(`/invites/accept?token=${encodeURIComponent(token)}`), "acceptUrl carries token");
    const acceptPath = `/invites/accept?token=${encodeURIComponent(token)}`;
    const previewPath = "/projects/invites/preview";
    const expiresAt = str(field(invite, "invite.expiresAt", "invite"), "invite expiry");
    const anonymous = await http.get(acceptPath, { redirect: "manual" });
    expectStatus(anonymous, 302, "anonymous accept page");
    ok((anonymous.headers.get("location") ?? "").startsWith("/login?next="), "accept page redirects to login");
    expectJson(await http.post(previewPath, { token }), 401, "anonymous API preview");
    expectJson(await http.post(previewPath, { token }, { token: owner.key }), 403, "project key cannot preview");
    const preview = await http.post(previewPath, { token }, { token: viewer.token });
    equal(expectJson(preview, 200, "preview"), { projectName: "team_owner", role: "viewer", expiresAt }, "invitation details");
    equal(preview.headers.get("cache-control"), "no-store", "invitation details are not cached");
    const page = await http.get(acceptPath, { headers: { cookie: `ts_session=${viewer.token}` } });
    expectStatus(page, 200, "accept page");
    equal(page.headers.get("x-frame-options"), "DENY", "accept page frame protection");
    ok(page.text.includes('action="/invites/accept"'), "accept page posts back");
    ok(page.text.includes(">team_owner</strong>") && page.text.includes(">Viewer</dd>") && page.text.includes("<time datetime="), "accept page shows project, role and expiry");
    const before = expectJson(await http.get(`${base}/members`, { token: owner.userToken }), 200, "team after preview");
    equal(arr(before["members"], "members after preview").length, 1, "preview leaves membership unchanged");
    equal(arr(before["invites"], "invites after preview").length, 1, "preview leaves invitation pending");
    const deniedPreview = expectJson(await http.post(previewPath, { token }, { token: intruder.token }), 403, "wrong account preview");
    equal(errorCode(deniedPreview), "invite_email_mismatch", "wrong account preview code");
    const deniedPage = await http.get(acceptPath, { headers: { cookie: `ts_session=${intruder.token}` } });
    expectStatus(deniedPage, 403, "wrong account accept page");
    const switchAccount = deniedPage.text.match(/<form [^>]*action="\/logout"[^>]*>[^]*?<\/form>/)?.[0] ?? "";
    ok(switchAccount.includes(`name="next" value="${acceptPath}"`), "switching accounts returns to the invitation");
    ok(!deniedPage.text.includes('action="/invites/accept"') && !deniedPage.text.includes("team_owner") && !deniedPage.text.replace(switchAccount, "").includes(token), "wrong account only gets the invite link for switching accounts");
    const hijack = expectJson(await http.post("/projects/invites/accept", { token }, { token: intruder.token }), 403, "wrong account accept");
    equal(errorCode(hijack), "invite_email_mismatch", "hijack code");
    const joined = expectJson(await http.post("/projects/invites/accept", { token }, { token: viewer.token }), 200, "viewer accepts");
    equal(joined, { projectId: owner.projectId, role: "viewer" }, "accept response");
    expectJson(await http.post("/projects/invites/accept", { token }, { token: viewer.token }), 404, "invite is single use");
    expectJson(await http.post(previewPath, { token }, { token: viewer.token }), 404, "accepted invite cannot be previewed");
    const listed = arr(expectJson(await http.get("/projects", { token: viewer.token }), 200, "viewer GET /projects")["items"], "viewer projects");
    const shared = listed.map((item, i) => obj(item, `projects[${i}]`)).find((item) => item["id"] === owner?.projectId);
    equal(shared?.["role"], "viewer", "shared project role");
  });

  await step("viewer reads but cannot write or delete; owner promotes to admin", async () => {
    if (owner === undefined || viewer === undefined) {
      throw new Error("team setup missing");
    }
    arr(expectJson(await http.get(`${base}/databases`, { token: viewer.token }), 200, "viewer lists databases")["items"], "viewer dbs");
    expectJson(await http.get(`${base}/databases/teamdb`, { token: viewer.token }), 200, "viewer reads database");
    equal(errorCode(expectJson(await http.post(`${base}/databases`, { name: "viewer_db" }, { token: viewer.token }), 403, "viewer write")), "insufficient_role", "viewer write code");
    expectJson(await http.delete(base, { token: viewer.token }), 403, "viewer delete project");
    expectJson(await http.post(`${base}/keys`, { name: "viewer-key" }, { token: viewer.token }), 403, "viewer create key");
    expectJson(await http.post(`${base}/databases/teamdb/collections`, { name: "probe", mode: "Schemaless" }, { token: owner.key }), 201, "owner creates probe collection");
    expectJson(await http.post(`${base}/databases/teamdb/collections/probe/documents`, { id: "p1" }, { token: owner.key }), 201, "owner inserts probe row");
    const [hook, fileHook, backup, readKey] = await Promise.all([
      http.post(`${base}/webhooks`, { url: "http://127.0.0.1:9/team", events: ["document.created"], enabled: false, database: "teamdb" }, { token: owner.key }),
      http.post(`${base}/webhooks`, { url: "http://127.0.0.1:9/team", events: ["file.uploaded"], enabled: false, database: "teamdb" }, { token: owner.key }),
      http.post(`${base}/databases/teamdb/backups`, { label: "team" }, { token: owner.key }),
      createKey(http, owner, "team-read", ["read"]),
    ]);
    const scopedHook = expectJson(hook, 201, "owner creates database webhook");
    equal(scopedHook["database"], "teamdb", "database webhook scope");
    equal(errorCode(expectJson(fileHook, 400, "database webhook rejects file events")), "validation_error", "database webhook event code");
    const hookId = str(scopedHook["id"], "webhook id");
    const backupId = str(expectJson(backup, 201, "owner creates backup")["id"], "backup id");
    const adminReads = [`${base}/databases/teamdb/backups/${backupId}/download`, `${base}/databases/teamdb/backups`, `${base}/webhooks/${hookId}`, `${base}/webhooks`, `${base}/webhooks/${hookId}/deliveries`, `${base}/audit`];
    const lowered = [...adminReads.map((path) => ({ path, token: viewer?.token ?? "", code: "insufficient_role" })), ...adminReads.map((path) => ({ path, token: readKey.secret, code: "insufficient_scope" }))];
    const refusals = await Promise.all(lowered.map(({ path, token }) => http.get(path, { token })));
    lowered.forEach(({ path, code }, i) => {
      const res = refusals[i];
      ok(res?.status === 403 && isObject(res.body) && errorCode(res.body) === code, `${code === "insufficient_role" ? "viewer" : "read key"} reads admin-only ${path}: ${res?.status} ${res?.text.slice(0, 160)}`);
    });
    const members = expectJson(await http.get(`${base}/members`, { token: viewer.token }), 200, "viewer lists members");
    const roles = arr(members["members"], "members").map((m, i) => obj(m, `members[${i}]`)["role"]);
    equal(roles, ["owner", "viewer"], "member roles");
    equal(members["invites"], [], "viewer sees no invites");
    const promoted = expectJson(
      await http.send("PATCH", `${base}/members/${viewer.userId}`, { token: owner.userToken, json: { role: "admin" } }),
      200,
      "owner promotes viewer",
    );
    equal(promoted["role"], "admin", "promoted role");
  });

  await step("admin manages keys, owner rotates; audit log via session and API key; removal revokes access", async () => {
    if (owner === undefined || viewer === undefined) {
      throw new Error("team setup missing");
    }
    const created = expectJson(await http.post(`${base}/keys`, { name: "admin-key", scopes: ["read"] }, { token: viewer.token }), 201, "admin creates key");
    const keyId = str(field(created, "key.id", "admin key"), "admin key id");
    const firstSecret = str(created["secret"], "admin key secret");
    expectJson(await http.get(`${base}/databases`, { token: firstSecret }), 200, "new key reads");
    const rotated = expectJson(await http.post(`${base}/keys/${keyId}/rotate`, {}, { token: owner.userToken }), 200, "owner rotates key");
    const rotatedSecret = str(rotated["secret"], "rotated key secret");
    expectStatus(await http.get(`${base}/databases`, { token: firstSecret }), 401, "rotated-out secret rejected");
    expectJson(await http.get(`${base}/databases`, { token: rotatedSecret }), 200, "rotated secret reads");
    expectJson(await http.delete(`${base}/keys/${keyId}`, { token: viewer.token }), 200, "admin revokes key");
    expectStatus(await http.get(`${base}/databases`, { token: rotatedSecret }), 401, "revoked key rejected");
    const expected = ["member.invited", "member.joined", "member.role_updated", "api_key.created", "api_key.revoked"];
    const viaSession = expectJson(await http.get(`${base}/audit`, { token: owner.userToken }), 200, "owner GET audit");
    const sessionActions = actions(viaSession, "audit");
    for (const action of expected) {
      ok(sessionActions.includes(action), `session audit contains ${action}: ${sessionActions.join(", ")}`);
    }
    const keyCreated = arr(viaSession["items"], "audit").map((item, i) => obj(item, `audit[${i}]`)).find((item) => item["action"] === "api_key.created");
    equal(keyCreated?.["actorLabel"], viewer.email, "api_key.created actor");
    const viaKey = expectJson(await http.get("/audit?limit=200", { token: owner.key }), 200, "API key GET /audit");
    const keyActions = actions(viaKey, "inferred audit");
    for (const action of expected) {
      ok(keyActions.includes(action), `API key audit contains ${action}`);
    }
    equal(actions(expectJson(await http.get(`/audit?action=member.joined`, { token: owner.key }), 200, "filtered audit"), "filtered"), ["member.joined"], "action filter");
    const tab = await http.get(`/app/_/tabs/team?projectId=${owner.projectId}`, { headers: { cookie: `ts_session=${owner.userToken}` } });
    expectStatus(tab, 200, "team tab");
    ok(tab.text.includes("team-members-table") && tab.text.includes("/app/audit"), "team tab renders members table and links to the audit log");
    const auditTab = await http.get(`/app/_/tabs/audit?projectId=${owner.projectId}`, { headers: { cookie: `ts_session=${owner.userToken}` } });
    expectStatus(auditTab, 200, "audit tab");
    ok(auditTab.text.includes("api_key.created"), "audit tab renders key creation");
  });

  await step("console dialogs keep the shared dialog contract", async () => {
    if (owner === undefined) {
      throw new Error("team setup missing");
    }
    const cookie = { headers: { cookie: `ts_session=${owner.userToken}` } };
    const page = async (path: string): Promise<string> => {
      const res = await http.get(`${path}?projectId=${owner?.projectId}&db=teamdb`, cookie);
      expectStatus(res, 200, `GET ${path}`);
      return res.text;
    };
    const database = await page("/app/databases");
    assertDialogContract(database, "ts-delete-db-teamdb", { kind: "confirm", size: "compact", confirmText: "teamdb", busyLabel: "Deleting database…" });
    assertDialogContract(await page("/app/webhooks"), "webhooks-create", { kind: "form", size: "panel", busyLabel: "Creating webhook…" });
    assertDialogContract(await page("/app/keys"), "keys-api-form", { kind: "form", size: "panel" });
    assertDialogContract(database, "databases-create-slideover", { kind: "form", size: "panel" });
    assertSharedConfirm(database);
  });

  await step("member export lists memberships; removal revokes their keys by default and lists them; governance audit", async () => {
    if (owner === undefined || viewer === undefined) {
      throw new Error("team setup missing");
    }
    const adminKey = expectJson(await http.post(`${base}/keys`, { name: "admin-key-2", scopes: ["read"] }, { token: viewer.token }), 201, "admin creates second key");
    const adminSecret = str(adminKey["secret"], "admin key secret");
    expectJson(await http.get(`${base}/databases`, { token: adminSecret }), 200, "admin key works before removal");

    const exportRes = await http.post("/auth/me/export", { password: "correct-horse-battery-staple" }, { token: viewer.token });
    const exported = expectJson(exportRes, 200, "member POST /auth/me/export");
    const memberships = arr(exported["memberships"], "export.memberships").map((m, i) => obj(m, `memberships[${i}]`));
    const membership = memberships.find((m) => m["projectId"] === owner?.projectId);
    equal(membership?.["projectName"], "team_owner", "membership project name");
    equal(membership?.["role"], "admin", "membership role");
    equal(Object.keys(membership ?? {}).sort(), ["joinedAt", "projectId", "projectName", "role"], "membership fields");
    ok(!arr(exported["projects"], "export.projects").some((p) => isObject(p) && p["id"] === owner?.projectId), "shared project not exported as owned");
    ok(!exportRes.text.includes(owner.key) && !exportRes.text.includes(adminSecret) && !exportRes.text.includes("ts_cs_"), "member export leaks no secrets");

    const dbBase = `${base}/databases/teamdb`;
    expectJson(await http.post(`${dbBase}/collections`, { name: "scratch", mode: "Schemaless" }, { token: owner.key }), 201, "create scratch collection");
    expectJson(await http.delete(`${dbBase}/collections/scratch`, { token: owner.key }), 200, "drop scratch collection");
    expectJson(await http.post(`${base}/buckets`, { name: "scratch" }, { token: owner.key }), 201, "create scratch bucket");
    expectJson(await http.delete(`${base}/buckets/scratch`, { token: owner.key }), 200, "delete scratch bucket");
    expectJson(
      await http.post(`${base}/oauth/clients`, { name: "team-app", redirectUris: ["https://app.example.com/callback"] }, { token: owner.userToken }),
      201,
      "owner creates OAuth client",
    );

    const preview = await createClient({ url: http.baseUrl }).withToken(owner.userToken).projects.previewRemoveMember(owner.projectId, viewer.userId);
    ok(preview.ok && !preview.data.removed, "preview leaves admin in place");
    const removed = expectJson(
      await http.delete(`${base}/members/${viewer.userId}`, { token: owner.userToken }),
      200,
      "owner removes admin",
    );
    equal(removed["revoked"], preview.data.revoked, "removal matches preview");
    equal(removed["removed"], true, "removed flag");
    equal(removed["userId"], viewer.userId, "removed userId");
    ok(num(field(removed, "createdCredentials.apiKeys", "removed"), "created apiKeys") >= 1, "created api keys counted");
    ok(num(field(removed, "revokedCredentials.apiKeys", "removed"), "revoked apiKeys") >= 1, "created api keys revoked");
    const adminKeyId = str(field(adminKey, "key.id", "admin key"), "admin key id");
    ok(arr(removed["revoked"], "removed.revoked").some((entry) => isObject(entry) && entry["kind"] === "api_key" && entry["id"] === adminKeyId), "revoked list names the admin's key");
    equal(removed["kept"], [], "nothing kept unless listed");
    expectJson(await http.get(`${base}/databases`, { token: viewer.token }), 403, "removed member denied");
    expectStatus(await http.get(`${base}/databases`, { token: adminSecret }), 401, "removed admin's key revoked");

    const audit = actions(expectJson(await http.get(`${base}/audit?limit=200`, { token: owner.userToken }), 200, "owner GET audit after removal"), "audit");
    for (const action of ["collection.deleted", "bucket.deleted", "oauth_client.created", "member.removed", "api_key.revoked"]) {
      ok(audit.includes(action), `audit contains ${action}: ${audit.join(", ")}`);
    }
  });
}
