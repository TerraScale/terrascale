import { createHash, randomBytes } from "node:crypto";
import { arr, equal, isObject, num, obj, ok, str } from "../assert.ts";
import { expectJson, expectStatus, type HttpClient, type HttpResponse } from "../http.ts";
import type { Step } from "../runner.ts";
import { createKey, createProject, expectClientError, expectError, freshUser, itemIds, pageThrough, type FreshUser } from "./support.ts";

const redirectUri = "http://127.0.0.1:9/callback";

const login = (http: HttpClient, user: FreshUser, password: string): Promise<HttpResponse> =>
  http.post("/auth/login", { email: user.email, password }, { headers: { "x-forwarded-for": user.address } });

async function loginToken(http: HttpClient, user: FreshUser, password: string, label: string): Promise<string> {
  return str(expectJson(await login(http, user, password), 200, label)["token"], `${label} token`);
}

async function refreshTokenFor(http: HttpClient, user: FreshUser, sessionToken: string, clientId: string): Promise<string> {
  const verifier = randomBytes(32).toString("base64url");
  const challenge = createHash("sha256").update(verifier).digest("base64url");
  const query = new URLSearchParams({
    client_id: clientId,
    redirect_uri: redirectUri,
    response_type: "code",
    scope: "openid offline_access",
    state: "revoke-state",
    code_challenge: challenge,
    code_challenge_method: "S256",
  });
  const cookie = { cookie: `ts_session=${sessionToken}` };
  const authorize = await http.get(`/oauth/authorize?${query.toString()}`, { headers: cookie, redirect: "manual" });
  expectStatus(authorize, 302, "GET /oauth/authorize");
  const page = await http.get(str(authorize.headers.get("location"), "authorize location"), { headers: cookie });
  expectStatus(page, 200, "GET /oauth/consent");
  const hidden = (name: string): string => str(new RegExp(`<input type="hidden" name="${name}" value="([^"]*)"`).exec(page.text)?.[1], `consent ${name}`);
  const approved = await http.form(
    "/oauth/consent",
    { request: hidden("request"), csrf_token: hidden("csrf_token"), decision: "approve" },
    { headers: { ...cookie, origin: http.baseUrl, "x-forwarded-for": user.address }, redirect: "manual" },
  );
  expectStatus(approved, 302, "POST /oauth/consent approve");
  const code = str(new URL(str(approved.headers.get("location"), "consent location")).searchParams.get("code"), "authorization code");
  const token = await http.form(
    "/oauth/token",
    { grant_type: "authorization_code", code, redirect_uri: redirectUri, client_id: clientId, code_verifier: verifier },
    { headers: { "x-forwarded-for": user.address } },
  );
  return str(expectJson(token, 200, "POST /oauth/token code")["refresh_token"], "refresh_token");
}

export async function accountLifecycleSteps(http: HttpClient, step: Step): Promise<void> {
  let user: FreshUser | undefined;
  const me = (): FreshUser => {
    ok(user !== undefined, "account lifecycle user bootstrap did not complete");
    return user;
  };
  let primary = "";
  let password = "";
  let oauthClientId = "";
  const newPassword = "even-better-horse-battery-staple";

  await step("account: PATCH /auth/me renames the user and rejects an empty name", async () => {
    user = await freshUser(http, "lifecycle");
    primary = user.token;
    password = user.password;
    const renamed = expectJson(await http.send("PATCH", "/auth/me", { token: primary, json: { name: "Renamed Runner" } }), 200, "PATCH /auth/me");
    equal(renamed["name"], "Renamed Runner", "renamed name");
    equal(expectJson(await http.get("/auth/me", { token: primary }), 200, "GET /auth/me")["name"], "Renamed Runner", "GET /auth/me name");
    expectError(await http.send("PATCH", "/auth/me", { token: primary, json: { name: "" } }), 400, "validation_error", "PATCH /auth/me empty name");
    expectClientError(await http.send("PATCH", "/auth/me", { token: primary, json: {} }), "PATCH /auth/me {}");
  });

  await step("account: GET /auth/sessions lists sessions without leaking tokens and DELETE /auth/sessions/{id} revokes one", async () => {
    const second = await loginToken(http, me(), password, "second login");
    const listed = expectJson(await http.get("/auth/sessions", { token: primary }), 200, "GET /auth/sessions");
    const items = arr(listed["items"], "sessions.items").map((s, i) => obj(s, `session ${i}`));
    ok(items.length >= 2, `expected at least 2 sessions, got ${items.length}`);
    equal(items.filter((s) => s["current"] === true).length, 1, "exactly one current session");
    ok(!JSON.stringify(listed).includes(second) && !JSON.stringify(listed).includes(primary), "session listing must not leak tokens");
    const fromSecond = expectJson(await http.get("/auth/sessions", { token: second }), 200, "GET /auth/sessions as second");
    const secondId = str(arr(fromSecond["items"], "second sessions").map((s, i) => obj(s, `second session ${i}`)).find((s) => s["current"] === true)?.["id"], "second session id");
    equal(expectJson(await http.delete(`/auth/sessions/${secondId}`, { token: primary }), 200, "DELETE /auth/sessions/{id}")["deleted"], true, "session deleted");
    expectStatus(await http.get("/auth/me", { token: second }), 401, "GET /auth/me with revoked session");
    expectError(await http.delete(`/auth/sessions/${secondId}`, { token: primary }), 404, "session_not_found", "DELETE revoked session again");
    expectStatus(await http.get("/auth/me", { token: primary }), 200, "primary session survives");
  });

  await step("account: POST /oauth/revoke revokes a real refresh token (RFC 7009) and validates input", async () => {
    const projectId = await createProject(http, primary, "revoke_proj");
    const client = expectJson(await http.post(`/projects/${projectId}/oauth/clients`, { name: "Revoke App", redirectUris: [redirectUri] }, { token: primary }), 201, "POST oauth client");
    const clientId = str(obj(client["client"], "client")["clientId"], "clientId");
    oauthClientId = clientId;
    const refresh = await refreshTokenFor(http, me(), primary, clientId);
    const xff = { headers: { "x-forwarded-for": me().address } };
    const revoked = expectJson(await http.form("/oauth/revoke", { token: refresh, token_type_hint: "refresh_token", client_id: clientId }, xff), 200, "POST /oauth/revoke");
    equal(revoked["revoked"], true, "revoke response");
    const reuse = await http.form("/oauth/token", { grant_type: "refresh_token", refresh_token: refresh, client_id: clientId }, xff);
    equal(expectJson(reuse, 400, "refresh after revoke")["error"], "invalid_grant", "refresh after revoke error");
    equal(expectJson(await http.form("/oauth/revoke", { token: refresh, client_id: clientId }, xff), 200, "revoke again")["revoked"], true, "revoke is idempotent");
    equal(expectJson(await http.form("/oauth/revoke", { client_id: clientId }, xff), 400, "revoke without token")["error"], "invalid_request", "missing token error");
    equal(expectJson(await http.form("/oauth/revoke", { token: refresh, token_type_hint: "id_token", client_id: clientId }, xff), 400, "revoke bad hint")["error"], "unsupported_token_type", "bad hint error");
  });

  await step("account: POST /auth/password rejects a wrong current password, revokes other sessions and refresh tokens, and swaps credentials", async () => {
    expectError(
      await http.post("/auth/password", { currentPassword: "wrong-password-entirely", newPassword }, { token: primary, headers: { "x-forwarded-for": me().address } }),
      403,
      "invalid_credentials",
      "POST /auth/password wrong current",
    );
    const other = await loginToken(http, me(), password, "pre-change login");
    const stolenRefresh = await refreshTokenFor(http, me(), primary, oauthClientId);
    const changed = expectJson(
      await http.post("/auth/password", { currentPassword: password, newPassword }, { token: primary, headers: { "x-forwarded-for": me().address } }),
      200,
      "POST /auth/password",
    );
    equal(changed["changed"], true, "password changed");
    ok(num(changed["revokedSessions"], "revokedSessions") >= 1, "password change must revoke other sessions");
    expectStatus(await http.get("/auth/me", { token: other }), 401, "old session after password change");
    const replay = await http.form("/oauth/token", { grant_type: "refresh_token", refresh_token: stolenRefresh, client_id: oauthClientId }, { headers: { "x-forwarded-for": me().address } });
    equal(expectJson(replay, 400, "refresh after password change")["error"], "invalid_grant", "refresh token revoked by password change");
    expectError(await login(http, me(), password), 401, "invalid_credentials", "login with old password");
    primary = await loginToken(http, me(), newPassword, "login with new password");
    password = newPassword;
  });

  await step("account: POST /auth/logout-all revokes every session", async () => {
    const extra = await loginToken(http, me(), password, "extra login");
    const res = expectJson(await http.send("POST", "/auth/logout-all", { token: primary }), 200, "POST /auth/logout-all");
    ok(num(res["revoked"], "revoked") >= 2, `logout-all must revoke >= 2 sessions, got ${String(res["revoked"])}`);
    expectStatus(await http.get("/auth/me", { token: primary }), 401, "primary after logout-all");
    expectStatus(await http.get("/auth/me", { token: extra }), 401, "extra after logout-all");
  });

  await step("account: DELETE /auth/me cascades projects, databases, buckets and API keys", async () => {
    const token = await loginToken(http, me(), password, "login before delete");
    const projectId = await createProject(http, token, "doomed");
    expectJson(await http.post(`/projects/${projectId}/databases`, { name: "doomeddb" }, { token }), 201, "POST doomed database");
    expectJson(await http.post(`/projects/${projectId}/buckets`, { name: "doomedbucket" }, { token }), 201, "POST doomed bucket");
    const key = await createKey(http, token, projectId, "doomed-key");
    expectStatus(await http.get(`/projects/${projectId}/databases`, { token: key.secret }), 200, "key works before delete");
    const deleted = expectJson(await http.delete("/auth/me", { token }), 200, "DELETE /auth/me");
    equal(deleted["deleted"], true, "account deleted");
    equal(deleted["id"], me().id, "deleted account id");
    ok(num(deleted["deletedProjects"], "deletedProjects") >= 2, `deletedProjects must cover both projects, got ${String(deleted["deletedProjects"])}`);
    expectStatus(await http.get("/auth/me", { token }), 401, "session after account delete");
    expectStatus(await http.get(`/projects/${projectId}/databases`, { token: key.secret }), 401, "API key after account delete");
    expectError(await login(http, me(), password), 401, "invalid_credentials", "login after account delete");
  });
}

export async function projectKeySteps(http: HttpClient, step: Step): Promise<void> {
  let owner: FreshUser | undefined;
  let projectId = "";
  const token = (): string => {
    ok(owner !== undefined, "project owner bootstrap did not complete");
    return owner.token;
  };
  const base = (): string => `/projects/${projectId}/databases/keysdb`;

  await step("projects: GET /projects/{id} and PATCH /projects/{id} rename, with validation and isolation", async () => {
    owner = await freshUser(http, "keys");
    projectId = await createProject(http, owner.token, "keys_project");
    const got = expectJson(await http.get(`/projects/${projectId}`, { token: token() }), 200, "GET /projects/{id}");
    equal(got["name"], "keys_project", "project name");
    equal(got["ownerId"], owner.id, "project owner");
    equal(expectJson(await http.send("PATCH", `/projects/${projectId}`, { token: token(), json: { name: "keys_renamed" } }), 200, "PATCH /projects/{id}")["name"], "keys_renamed", "renamed project");
    equal(expectJson(await http.get(`/projects/${projectId}`, { token: token() }), 200, "GET renamed")["name"], "keys_renamed", "GET after rename");
    expectClientError(await http.send("PATCH", `/projects/${projectId}`, { token: token(), json: {} }), "PATCH /projects {}");
    const stranger = await freshUser(http, "stranger");
    const denied = await http.get(`/projects/${projectId}`, { token: stranger.token });
    ok(denied.status === 403 || denied.status === 404, `foreign GET /projects/{id} must be 403/404, got ${denied.status}`);
    const renameDenied = await http.send("PATCH", `/projects/${projectId}`, { token: stranger.token, json: { name: "hijack" } });
    ok(renameDenied.status === 403 || renameDenied.status === 404, `foreign PATCH must be 403/404, got ${renameDenied.status}`);
    expectJson(await http.post(`/projects/${projectId}/databases`, { name: "keysdb" }, { token: token() }), 201, "POST keysdb");
    expectJson(await http.post(`${base()}/collections`, { name: "notes", mode: "Schemaless" }, { token: token() }), 201, "POST keysdb notes");
    expectJson(await http.post(`${base()}/collections/notes/documents`, { id: "n1", text: "seed" }, { token: token() }), 201, "POST seed note");
  });

  await step("scoped keys: a read key can GET and query but inserts return 403 insufficient_scope", async () => {
    const read = await createKey(http, token(), projectId, "reader", ["read"]);
    expectStatus(await http.get(`${base()}/collections/notes/documents/n1`, { token: read.secret }), 200, "read key GET document");
    equal(expectJson(await http.post(`${base()}/collections/notes/query`, {}, { token: read.secret }), 200, "read key query")["total"], 1, "read key query total");
    expectError(await http.post(`${base()}/collections/notes/documents`, { id: "n2", text: "nope" }, { token: read.secret }), 403, "insufficient_scope", "read key insert");
    expectError(await http.delete(`${base()}/collections/notes/documents/n1`, { token: read.secret }), 403, "insufficient_scope", "read key delete");
    expectError(await http.post(`/projects/${projectId}/databases`, { name: "readerdb" }, { token: read.secret }), 403, "insufficient_scope", "read key create database");
  });

  await step("scoped keys: a write key can insert but webhook create and database delete return 403 insufficient_scope", async () => {
    const write = await createKey(http, token(), projectId, "writer", ["write"]);
    expectJson(await http.post(`${base()}/collections/notes/documents`, { id: "n2", text: "written" }, { token: write.secret }), 201, "write key insert");
    expectJson(await http.send("PATCH", `${base()}/collections/notes/documents/n2`, { token: write.secret, json: { text: "edited" } }), 200, "write key patch");
    expectError(await http.post(`/projects/${projectId}/webhooks`, { url: "https://example.com/hook", events: ["document.created"] }, { token: write.secret }), 403, "insufficient_scope", "write key webhook create");
    expectError(await http.delete(base(), { token: write.secret }), 403, "insufficient_scope", "write key database delete");
    expectError(await http.post(`${base()}/collections`, { name: "denied", mode: "Schemaless" }, { token: write.secret }), 403, "insufficient_scope", "write key create collection");
    expectStatus(await http.get(base(), { token: token() }), 200, "keysdb still exists");
  });

  await step("scoped keys: invalid scopes are rejected and an all-scope key can administer", async () => {
    expectError(await http.post(`/projects/${projectId}/keys`, { name: "bad", scopes: ["root"] }, { token: token() }), 400, "validation_error", "unknown scope");
    expectError(await http.post(`/projects/${projectId}/keys`, { name: "empty", scopes: [] }, { token: token() }), 400, "validation_error", "empty scopes");
    const admin = await createKey(http, token(), projectId, "admin", ["read", "write", "admin"]);
    expectJson(await http.post(`${base()}/collections`, { name: "admin_made", mode: "Schemaless" }, { token: admin.secret }), 201, "admin key create collection");
  });

  await step("rotation: POST /keys/{keyId}/rotate invalidates the old secret (401) and issues a working new one", async () => {
    const key = await createKey(http, token(), projectId, "rotating", ["read"]);
    expectStatus(await http.get(`${base()}/collections`, { token: key.secret }), 200, "pre-rotation secret");
    const rotated = expectJson(await http.post(`/projects/${projectId}/keys/${key.id}/rotate`, {}, { token: token() }), 200, "POST rotate");
    const secret = str(rotated["secret"], "rotated secret");
    ok(secret !== key.secret, "rotation must issue a new secret");
    equal(obj(rotated["key"], "rotated key")["id"], key.id, "rotated key keeps its id");
    equal(obj(rotated["key"], "rotated key")["scopes"], ["read"], "rotated key keeps its scopes");
    expectStatus(await http.get(`${base()}/collections`, { token: key.secret }), 401, "old secret after rotation");
    expectStatus(await http.get(`${base()}/collections`, { token: secret }), 200, "new secret after rotation");
    expectError(await http.post(`/projects/${projectId}/keys/key_missing/rotate`, {}, { token: token() }), 404, "key_not_found", "rotate unknown key");
  });

  await step("oauth clients: PATCH updates name/redirects and rotate-secret replaces the confidential secret", async () => {
    const created = expectJson(
      await http.post(`/projects/${projectId}/oauth/clients`, { name: "Backend", redirectUris: [redirectUri], isPublic: false }, { token: token() }),
      201,
      "POST confidential client",
    );
    const client = obj(created["client"], "client");
    const clientId = str(client["clientId"], "client.clientId");
    const oldSecret = str(created["clientSecret"], "clientSecret");
    const updated = expectJson(
      await http.send("PATCH", `/projects/${projectId}/oauth/clients/${clientId}`, { token: token(), json: { name: "Backend v2", redirectUris: [redirectUri, "http://127.0.0.1:9/alt"] } }),
      200,
      "PATCH oauth client",
    );
    equal(updated["name"], "Backend v2", "client renamed");
    equal(updated["redirectUris"], [redirectUri, "http://127.0.0.1:9/alt"], "client redirect uris");
    expectError(await http.send("PATCH", `/projects/${projectId}/oauth/clients/${clientId}`, { token: token(), json: { redirectUris: ["javascript:alert(1)"] } }), 400, "validation_error", "PATCH bad redirect");
    const xff = { headers: { "x-forwarded-for": "203.0.113.249" } };
    const probe = (secret: string): Promise<HttpResponse> => http.form("/oauth/revoke", { token: "ts_rt_probe", client_id: clientId, client_secret: secret }, xff);
    expectStatus(await probe(oldSecret), 200, "old secret authenticates before rotation");
    const rotated = expectJson(await http.post(`/projects/${projectId}/oauth/clients/${clientId}/rotate-secret`, {}, { token: token() }), 200, "POST rotate-secret");
    const newSecret = str(rotated["clientSecret"], "rotated clientSecret");
    ok(newSecret !== oldSecret, "rotate-secret must issue a new secret");
    equal(obj(rotated["client"], "rotated client")["clientId"], clientId, "rotation keeps the client id");
    equal(expectJson(await probe(oldSecret), 401, "old secret after rotation")["error"], "invalid_client", "old secret error");
    expectStatus(await probe(newSecret), 200, "new secret after rotation");
    const listed = expectJson(await http.get(`/projects/${projectId}/oauth/clients`, { token: token() }), 200, "GET oauth clients");
    ok(!JSON.stringify(listed).includes(newSecret), "client listing must not leak the secret");
    const pub = expectJson(await http.post(`/projects/${projectId}/oauth/clients`, { name: "Spa", redirectUris: [redirectUri] }, { token: token() }), 201, "POST public client");
    expectError(await http.post(`/projects/${projectId}/oauth/clients/${str(obj(pub["client"], "pub")["clientId"], "pub.clientId")}/rotate-secret`, {}, { token: token() }), 400, "public_client", "rotate public client");
  });
}

export async function paginationBillingSteps(http: HttpClient, step: Step): Promise<void> {
  await step("cursor pagination: ?limit=1&cursor walks projects, keys, databases, buckets and objects", async () => {
    const user = await freshUser(http, "pages");
    const projects = [await createProject(http, user.token, "page_a"), await createProject(http, user.token, "page_b"), await createProject(http, user.token, "page_c")];
    const projectId = projects[0] ?? "";
    for (const name of ["k1", "k2", "k3"]) {
      await createKey(http, user.token, projectId, name);
    }
    for (const name of ["pdb1", "pdb2", "pdb3"]) {
      expectJson(await http.post(`/projects/${projectId}/databases`, { name }, { token: user.token }), 201, `POST ${name}`);
    }
    for (const name of ["pbk1", "pbk2", "pbk3"]) {
      expectJson(await http.post(`/projects/${projectId}/buckets`, { name }, { token: user.token }), 201, `POST ${name}`);
    }
    for (const key of ["a.txt", "b.txt", "c.txt"]) {
      expectJson(await http.send("PUT", `/projects/${projectId}/buckets/pbk1/objects/${key}`, { token: user.token, body: key, contentType: "text/plain" }), 200, `PUT ${key}`);
    }
    const check = async (path: string, idKey: string, expected: number, label: string): Promise<void> => {
      const full = expectJson(await http.get(path, { token: user.token }), 200, `${label} full`);
      const all = arr(full["items"], `${label} items`).map((item, i) => str(obj(item, `${label}[${i}]`)[idKey], `${label}[${i}].${idKey}`));
      equal(all.length, expected, `${label} full count`);
      equal(full["nextCursor"] ?? null, null, `${label} full listing has no nextCursor`);
      const paged = await pageThrough(http, path, user.token, idKey, label);
      equal(paged, all, `${label} paged order`);
    };
    await check("/projects", "id", 3, "projects");
    await check(`/projects/${projectId}/keys`, "id", 3, "keys");
    await check(`/projects/${projectId}/databases`, "name", 3, "databases");
    await check(`/projects/${projectId}/buckets`, "name", 3, "buckets");
    await check(`/projects/${projectId}/buckets/pbk1/objects`, "key", 3, "objects");
    expectError(await http.get("/projects?cursor=not-a-cursor", { token: user.token }), 400, "validation_error", "invalid cursor");
    expectError(await http.get("/projects?limit=0", { token: user.token }), 400, "validation_error", "limit 0");
    expectError(await http.get("/projects?limit=5000", { token: user.token }), 400, "validation_error", "limit too large");
    ok(itemIds(expectJson(await http.get("/projects?limit=2", { token: user.token }), 200, "limit 2"), "items", "limit 2").length === 2, "limit=2 returns two projects");
  });

  await step("billing: GET /billing/usage reports account counts and Free plan limits", async () => {
    const user = await freshUser(http, "usage");
    const projectId = await createProject(http, user.token, "usage_proj");
    expectJson(await http.post(`/projects/${projectId}/databases`, { name: "usagedb" }, { token: user.token }), 201, "POST usagedb");
    expectJson(await http.post(`/projects/${projectId}/buckets`, { name: "usagebk" }, { token: user.token }), 201, "POST usagebk");
    await createKey(http, user.token, projectId, "usage-key");
    const usage = expectJson(await http.get("/billing/usage", { token: user.token }), 200, "GET /billing/usage");
    equal(usage["userId"], user.id, "usage.userId");
    equal(usage["planSlug"], "free", "usage.planSlug");
    equal(usage["projectsCount"], 1, "usage.projectsCount");
    equal(usage["databasesCount"], 1, "usage.databasesCount");
    equal(usage["bucketsCount"], 1, "usage.bucketsCount");
    equal(usage["apiKeysCount"], 1, "usage.apiKeysCount");
    const limits = obj(usage["limits"], "usage.limits");
    equal(limits["maxProjects"], 3, "free maxProjects");
    const items = arr(usage["items"], "usage.items");
    ok(items.some((item) => isObject(item) && item["projectId"] === projectId), "usage.items must include the project");
    expectStatus(await http.get("/billing/usage"), 401, "GET /billing/usage anonymous");
    const key = await createKey(http, user.token, projectId, "portal-key");
    expectError(await http.post("/billing/portal", {}, { token: key.secret }), 403, "forbidden", "POST /billing/portal with API key");
    const portal = await http.post("/billing/portal", {}, { token: user.token });
    ok(portal.status >= 400 && portal.status < 600 && portal.status !== 500, `portal without Stripe customer must be a non-500 error, got ${portal.status} ${portal.text.slice(0, 200)}`);
    str(obj(portal.body, "portal body")["code"], "portal code");
  });

  await step("billing: 8 concurrent POST /projects on the Free plan create exactly 3 (no race bypass)", async () => {
    const user = await freshUser(http, "race");
    const results = await Promise.all(Array.from({ length: 8 }, (_, i) => http.post("/projects", { name: `race_${i}` }, { token: user.token })));
    const statuses = results.map((r) => r.status);
    equal(statuses.filter((s) => s === 201).length, 3, `created projects (statuses ${statuses.join(",")})`);
    equal(statuses.filter((s) => s === 402).length, 5, `rejected projects (statuses ${statuses.join(",")})`);
    for (const res of results.filter((r) => r.status === 402)) {
      expectError(res, 402, "plan_limit_exceeded", "raced project");
    }
    const listed = expectJson(await http.get("/projects", { token: user.token }), 200, "GET /projects after race");
    equal(arr(listed["items"], "projects").length, 3, "projects after race");
    const usage = expectJson(await http.get("/billing/usage", { token: user.token }), 200, "usage after race");
    equal(usage["projectsCount"], 3, "usage.projectsCount after race");
  });
}
