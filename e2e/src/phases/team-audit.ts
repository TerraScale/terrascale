import { randomUUID } from "node:crypto";
import { createClient } from "../../../sdk/ts/dist/index.js";
import { arr, equal, field, isObject, num, obj, ok, str, type JsonObject } from "../assert.ts";
import type { Context } from "../context.ts";
import { expectJson, expectStatus, type HttpClient } from "../http.ts";
import { linkToken, waitForMail } from "../mail.ts";
import type { Step } from "../runner.ts";
import { assertDialogContract, assertDialogsNamed, assertSharedConfirm, dialogMarkup } from "../dialog-contract.ts";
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
    ok(page.text.includes(">Join team_owner</h1>") && page.text.includes(">Viewer</dd>") && page.text.includes("<time datetime="), "accept page shows project, role and expiry");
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

  await step("console: a viewer and a member open a database; only the member is offered New collection", async () => {
    if (owner === undefined || viewer === undefined) {
      throw new Error("team setup missing");
    }
    const page = `/app/databases?projectId=${owner.projectId}&db=teamdb`;
    const open = async (label: string): Promise<string> => {
      const res = await http.get(page, { headers: { cookie: `ts_session=${viewer?.token ?? ""}` } });
      expectStatus(res, 200, `${label} opens ${page}`);
      ok(res.text.includes('id="database-frame-header" data-database="teamdb"'), `${label} sees the teamdb database, not the list`);
      return res.text;
    };
    ok(!(await open("viewer")).includes('data-slideover-open="databases-create-collection-slideover"'), "viewer is not offered New collection");
    const asMember = await http.send("PATCH", `${base}/members/${viewer.userId}`, { token: owner.userToken, json: { role: "member" } });
    equal(expectJson(asMember, 200, "owner makes the viewer a member")["role"], "member", "member role");
    ok((await open("member")).includes('data-slideover-open="databases-create-collection-slideover"'), "member is offered New collection");
    const back = await http.send("PATCH", `${base}/members/${viewer.userId}`, { token: owner.userToken, json: { role: "viewer" } });
    equal(expectJson(back, 200, "owner makes the member a viewer again")["role"], "viewer", "viewer role again");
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
    const palette = await http.get(`/app/_/palette?projectId=${owner.projectId}`, { headers: { cookie: `ts_session=${viewer.token}` } });
    expectStatus(palette, 200, "member palette");
    ok(palette.text.includes('"teamdb"') && palette.text.includes('"probe"'), "command palette finds the databases and collections a member may see");
    const shell = await http.get(`/app/webhooks?projectId=${owner.projectId}`, { headers: { cookie: `ts_session=${viewer.token}` } });
    const links = [...shell.text.matchAll(/<a class="nav-item[^>]*>/g)].map(([link]) => link);
    const keyOf = (link: string): string => /data-tab="([^"]+)"/.exec(link)?.[1] ?? "";
    equal(["webhooks", "health", "account"].filter((key) => !links.some((link) => keyOf(link) === key)), [], "the side menu links to Webhooks, Service status and Account");
    equal(links.filter((link) => link.includes('aria-current="page"')).map(keyOf), ["webhooks"], "the Webhooks page marks Webhooks in the side menu");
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
    for (const action of ["api_key.created", "api_key.rotated", "api_key.revoked"]) {
      const row = auditTab.text.split("<li ").find((item) => item.includes(`data-action="${action}"`) && item.includes(keyId)) ?? "";
      ok(/data-audit-target="name"[^>]*>admin-key</.test(row), `audit tab names the revoked key on its ${action} line`);
    }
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
    assertDialogContract(database, "databases-create-slideover", { kind: "form", size: "compact", busyLabel: "Creating database…" });
    assertSharedConfirm(database);
    for (const path of ["/app/databases", "/app/webhooks", "/app/keys", "/app/projects", "/app/team", "/app/audit", "/app/files", "/app/auth"]) {
      assertDialogsNamed(path === "/app/databases" ? database : await page(path), path);
    }
  });

  await step("projects, team, audit and account dialogs name what they act on and refuse a wrong typed name", async () => {
    if (owner === undefined || viewer === undefined) {
      throw new Error("team setup missing");
    }
    const projectId = owner.projectId;
    const decode = (html: string): string => html.replaceAll("&quot;", "\"").replaceAll("&#x27;", "'").replaceAll("&amp;", "&");
    const consoleHeaders = (sessionToken: string) => ({ cookie: `ts_session=${sessionToken}`, "datastar-request": "true", origin: http.baseUrl });
    const headers = consoleHeaders(owner.userToken);
    const tab = async (name: string): Promise<string> => {
      const res = await http.get(`/app/_/tabs/${name}?projectId=${projectId}`, { headers });
      expectStatus(res, 200, `${name} tab`);
      return res.text;
    };

    const projects = await tab("projects");
    const deleteId = `project-delete-${projectId}`;
    assertDialogContract(projects, deleteId, { kind: "confirm", size: "compact", confirmText: "team_owner", busyLabel: "Deleting project…" });
    const deleteMarkup = dialogMarkup(projects, deleteId);
    ok(deleteMarkup.includes("ts-dialog-target-name\">team_owner<"), "delete project names the project on its own line");
    ok(!deleteMarkup.includes(`(${projectId})`), "delete project message shows no raw project id");
    assertDialogContract(projects, `project-rename-${projectId}`, { kind: "form", size: "compact", busyLabel: "Renaming project…" });
    const deleteUrl = `/app/_/projects/delete?projectId=${projectId}`;
    const mistyped = await http.form(deleteUrl, { target: projectId, confirmName: "team_ownr" }, { headers });
    expectStatus(mistyped, 200, "console delete with a wrong typed name");
    ok(decode(mistyped.text).includes("does not match 'team_owner'. Nothing was deleted."), `a wrong typed name is refused with the reason: ${mistyped.text.slice(0, 300)}`);
    const untyped = await http.form(deleteUrl, { target: projectId, confirmName: "" }, { headers });
    ok(decode(untyped.text).includes("Type the project name to confirm the deletion."), `an empty typed name is refused with the reason: ${untyped.text.slice(0, 300)}`);
    expectJson(await http.get(`/projects/${projectId}`, { token: owner.userToken }), 200, "the project survives both refused deletes");

    assertDialogContract(await tab("team"), "team-invite-drawer", { kind: "form", size: "panel", busyLabel: "Inviting member…" });
    const preview = await http.form(`/app/_/team/members/remove-preview?projectId=${projectId}`, { userId: viewer.userId, email: viewer.email }, { headers });
    expectStatus(preview, 200, "remove member preview");
    const removal = dialogMarkup(decode(preview.text), "team-remove-dialog");
    const removalOpening = removal.slice(0, removal.indexOf(">") + 1);
    ok(removalOpening.includes("ts-dialog-compact") && removalOpening.includes('role="alertdialog"') && removalOpening.includes("data-dialog-close-on-success") && removalOpening.includes("tsDialogs.open(el)"), `remove member is a compact confirmation that opens when patched in and closes after success: ${removalOpening}`);
    ok(removal.includes(`ts-dialog-target-name">${viewer.email}<`), "remove member names the member by email on its own line");
    ok(/data-busy-label="Removing member(…|&#x2026;)"/.test(removal), "remove member shows Removing member… while the request runs");
    ok(!removal.includes("allowDismiss") && !removal.includes(".remove(); $"), "remove member stays open until the removal finishes");

    const audit = await tab("audit");
    const inspector = dialogMarkup(audit, "audit-event-inspector");
    const opening = inspector.slice(0, inspector.indexOf(">") + 1);
    ok(opening.includes("ts-dialog ts-dialog-panel") && opening.includes("data-dialog") && opening.includes('data-preserve-attr="open"'), `audit inspector uses the shared panel dialog: ${opening}`);
    ok(!/style="[^"]*(width|inset)/.test(inspector), "audit inspector sets no fixed width or position, so it fits a phone screen");
    ok(inspector.includes("data-dialog-cancel") && inspector.includes("data-dialog-body"), "audit inspector focuses Close first and scrolls its body");
    ok(decode(audit).includes("window.tsDialogs.open(dlg)") && !decode(audit).includes("dlg.showModal(); dlg.querySelector"), "audit inspector opens through the shared dialog script");
    ok(decode(audit).includes('[data-tab="audit"][data-project]') && audit.includes(`data-project="${projectId}"`), "audit inspector payload reads the project id from the page");

    const person = await register(http, "mfa-dialog");
    const setup = await http.form("/app/_/account/mfa/setup", {}, { headers: consoleHeaders(person.token) });
    expectStatus(setup, 200, "console two-factor setup");
    const setupHtml = decode(setup.text);
    ok(setupHtml.includes('id="ts-mfa-setup"') && setupHtml.includes("guard: 'always'"), "two-factor setup asks before Escape, close or Cancel throws the key away");
    ok(setupHtml.includes('data-dialog-discard-label="Stop setup"') && setupHtml.includes("remove it from your authenticator app"), "two-factor setup explains what stopping loses");
    const codes = [...setupHtml.matchAll(/<li class="ts-recovery-code"><code class="mono">([^<]+)<\/code><\/li>/g)].map((match) => match[1] ?? "");
    equal(codes.length, 8, "two-factor setup shows 8 recovery codes");
    const secret = /data-copy-value="([A-Z2-7]{16,})"/.exec(setupHtml)?.[1] ?? "";
    ok(secret.length >= 16, "two-factor setup shows the setup key");
    const account = await http.get("/app/_/tabs/account", { headers: consoleHeaders(person.token) });
    expectStatus(account, 200, "account tab after setup");
    ok(!account.text.includes(secret) && codes.every((code) => !account.text.includes(code)), "the setup key and recovery codes are not shown again outside the setup dialog");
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

    expectJson(
      await http.post(`${base}/oauth/clients`, { name: "member-app", redirectUris: ["https://member.example.com/callback"] }, { token: viewer.token }),
      201,
      "the admin who is removed next creates an OAuth client",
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
    ok(arr(removed["revoked"], "removed.revoked").some((entry) => isObject(entry) && String(entry["kind"]).includes("oauth")), `removal revokes the OAuth client the member created: ${JSON.stringify(removed["revoked"])}`);
    expectJson(await http.get(`${base}/databases`, { token: viewer.token }), 403, "removed member denied");
    const palette = await http.get(`/app/_/palette?projectId=${owner.projectId}`, { headers: { cookie: `ts_session=${viewer.token}` } });
    ok(!palette.text.includes("teamdb") && !palette.text.includes("probe"), "command palette hides the databases from a removed member");
    expectStatus(await http.get(`/app/_/palette?projectId=${owner.projectId}`), 401, "command palette needs a session");
    expectStatus(await http.get(`${base}/databases`, { token: adminSecret }), 401, "removed admin's key revoked");

    const audit = actions(expectJson(await http.get(`${base}/audit?limit=200`, { token: owner.userToken }), 200, "owner GET audit after removal"), "audit");
    for (const action of ["collection.deleted", "bucket.deleted", "oauth_client.created", "member.removed", "api_key.revoked"]) {
      ok(audit.includes(action), `audit contains ${action}: ${audit.join(", ")}`);
    }
  });
}
