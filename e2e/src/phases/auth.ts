import { arr, equal, isObject, obj, ok, str } from "../assert.ts";
import type { Context } from "../context.ts";
import { expectJson, expectStatus } from "../http.ts";
import type { Step } from "../runner.ts";

const ids = (body: unknown, label: string): string[] =>
  arr(obj(body, label)["items"], `${label}.items`).map((item, i) => str(obj(item, `${label}.items[${i}]`)["id"], `${label}.items[${i}].id`));

export async function authPhase(ctx: Context, step: Step): Promise<void> {
  const { http, account } = ctx;
  let firstToken = "";
  let userId = "";

  await step("POST /auth/register creates the account (201)", async () => {
    const res = await http.post("/auth/register", account);
    expectJson(res, 201, "POST /auth/register");
    const session = ctx.readSession(res.body, "register");
    firstToken = session.token;
    userId = session.userId;
  });

  await step("POST /auth/register rejects a duplicate email (409)", async () => {
    expectJson(await http.post("/auth/register", account), 409, "duplicate POST /auth/register");
  });

  await step("GET /auth/me returns the bearer user", async () => {
    const body = expectJson(await http.get("/auth/me", { token: firstToken }), 200, "GET /auth/me");
    equal(body["id"], userId, "me.id");
    equal(body["email"], account.email, "me.email");
    equal(body["name"], account.name, "me.name");
  });

  await step("POST /auth/logout revokes the session token", async () => {
    const body = expectJson(await http.send("POST", "/auth/logout", { token: firstToken }), 200, "POST /auth/logout");
    equal(body["signedOut"], true, "logout.signedOut");
    expectStatus(await http.get("/auth/me", { token: firstToken }), 401, "GET /auth/me with revoked token");
  });

  await step("POST /auth/login issues a fresh session", async () => {
    const res = await http.post("/auth/login", { email: account.email, password: account.password });
    expectJson(res, 200, "POST /auth/login");
    const session = ctx.readSession(res.body, "login");
    equal(session.userId, userId, "login.user.id");
    ok(session.token !== firstToken, "login must issue a new token");
    expectJson(await http.get("/auth/me", { token: session.token }), 200, "GET /auth/me after login");
    ctx.session = session;
  });

  await step("GET /.well-known/openid-configuration publishes OIDC metadata", async () => {
    const body = expectJson(await http.get("/.well-known/openid-configuration"), 200, "GET openid-configuration");
    for (const key of ["issuer", "authorization_endpoint", "token_endpoint", "jwks_uri"]) {
      str(body[key], `openid-configuration.${key}`);
    }
  });

  await step("GET /.well-known/jwks.json publishes signing keys", async () => {
    const body = expectJson(await http.get("/.well-known/jwks.json"), 200, "GET jwks.json");
    const keys = arr(body["keys"], "jwks.keys");
    for (const [i, key] of keys.entries()) {
      str(obj(key, `jwks.keys[${i}]`)["kty"], `jwks.keys[${i}].kty`);
    }
  });

  let tempId = "";

  await step("POST /projects creates project_a, project_b and project_temp", async () => {
    ctx.projectA = await ctx.createProject("project_a");
    ctx.projectB = await ctx.createProject("project_b");
    tempId = (await ctx.createProject("project_temp")).id;
  });

  await step("GET /projects lists all three projects", async () => {
    const token = (await ctx.ensureSession()).token;
    const listed = ids(expectJson(await http.get("/projects", { token }), 200, "GET /projects"), "projects");
    for (const id of [ctx.projectA?.id, ctx.projectB?.id, tempId]) {
      ok(id !== undefined && listed.includes(id), `GET /projects must include ${id}`);
    }
  });

  await step("DELETE /projects/{projectTemp} removes the project", async () => {
    const token = (await ctx.ensureSession()).token;
    const body = expectJson(await http.delete(`/projects/${tempId}`, { token }), 200, "DELETE /projects/{projectTemp}");
    equal(body["id"], tempId, "deleted.id");
    equal(body["deleted"], true, "deleted.deleted");
    const listed = ids(expectJson(await http.get("/projects", { token }), 200, "GET /projects after delete"), "projects");
    ok(!listed.includes(tempId), "deleted project must not be listed");
  });

  await step("POST /projects/{projectA}/keys creates an API key (201)", async () => {
    const { a } = await ctx.ensureProjects();
    ctx.apiKey = await ctx.createApiKey(a.id);
  });

  await step("GET /projects/{projectA}/keys lists the API key", async () => {
    const { a } = await ctx.ensureProjects();
    const key = await ctx.ensureApiKey();
    const token = (await ctx.ensureSession()).token;
    const body = expectJson(await http.get(`/projects/${a.id}/keys`, { token }), 200, "GET /projects/{projectA}/keys");
    const items = arr(body["items"], "keys.items");
    const listed = items.find((item) => isObject(item) && item["id"] === key.id);
    ok(listed !== undefined, "API key must be listed");
    ok(!JSON.stringify(items).includes(key.secret), "API key listing must not leak the secret");
  });

  await step("API key reaches its own project databases (200)", async () => {
    const { a } = await ctx.ensureProjects();
    const key = await ctx.ensureApiKey();
    const body = expectJson(await http.get(`/projects/${a.id}/databases`, { token: key.secret }), 200, "GET /projects/{projectA}/databases");
    arr(body["items"], "databases.items");
  });

  await step("API key is isolated from another project (403)", async () => {
    const { b } = await ctx.ensureProjects();
    const key = await ctx.ensureApiKey();
    expectJson(await http.get(`/projects/${b.id}/databases`, { token: key.secret }), 403, "GET /projects/{projectB}/databases with projectA key");
  });
}
