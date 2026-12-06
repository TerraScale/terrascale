import { arr, equal, ok, str } from "../assert.ts";
import type { Context } from "../context.ts";
import { expectJson, expectStatus } from "../http.ts";
import type { Step } from "../runner.ts";
import { serverIdentity } from "../server.ts";

export async function authPhase(ctx: Context, step: Step): Promise<void> {
  const { http, account } = ctx;
  let firstToken = "";
  let userId = "";

  await step("health, ready, X-Request-ID and UI static assets", async () => {
    const health = await http.get("/health");
    const hb = expectJson(health, 200, "GET /health");
    equal(hb["status"], "ok", "health.status");
    equal(hb["region"], serverIdentity.region, "health.region");
    str(health.headers.get("x-request-id"), "X-Request-ID");
    equal(expectJson(await http.get("/ready"), 200, "GET /ready")["status"], "ready", "ready.status");
    for (const route of ["/", "/login", "/docs", "/docs/quickstart", "/app.css", "/docs.css"]) {
      const res = await http.get(route);
      expectStatus(res, 200, `GET ${route}`);
      ok(res.text.length > 0, `${route} body`);
      if (route === "/" || route === "/docs") {
        ok(res.text.includes("https://cdn.jsdelivr.net/gh/starfederation/datastar@v1.0.5/bundles/datastar.js"), `${route} datastar cdn`);
        ok(res.text.includes('integrity="sha384-'), `${route} datastar sri`);
      }
      if (route === "/") {
        ok(res.text.includes('href="/docs"'), "landing links to /docs");
      }
    }
    expectStatus(await http.get("/docs/does-not-exist"), 404, "GET /docs/does-not-exist");
    const docsNav = await http.get("/_/docs/navigate?to=/docs/querying");
    expectStatus(docsNav, 200, "GET /_/docs/navigate");
    ok(docsNav.text.includes("data: selector #docs-article"), "docs nav patches article");
    ok(docsNav.text.includes("data: selector #docs-toc"), "docs nav patches toc");
    const docsSearch = await http.get("/_/docs/search?q=fts5");
    expectStatus(docsSearch, 200, "GET /_/docs/search");
    ok(docsSearch.text.includes("data: selector #docs-search-results"), "docs search patches results");
    ok(docsSearch.text.includes("/docs/querying"), "docs search matches querying");
    const ds = await http.get("/_/landing/health", { headers: { "accept-encoding": "br" } });
    expectStatus(ds, 200, "GET /_/landing/health");
    ok((ds.headers.get("content-type") ?? "").startsWith("text/event-stream"), "datastar sse content-type");
    equal(ds.headers.get("content-encoding"), "br", "datastar sse brotli");
    equal(ds.headers.get("x-accel-buffering"), "no", "datastar sse no proxy buffering");
    ok(ds.text.includes("event: datastar-patch-elements"), "datastar patch elements event");
    ok(ds.text.includes("data: selector #landing-health"), "datastar patch selector");
  });

  await step("register, duplicate 409, logout revoke and login", async () => {
    const reg = await http.post("/auth/register", account);
    expectJson(reg, 201, "POST /auth/register");
    const first = ctx.readSession(reg.body, "register");
    firstToken = first.token;
    userId = first.userId;
    expectJson(await http.post("/auth/register", account), 409, "duplicate register");
    equal(expectJson(await http.get("/auth/me", { token: firstToken }), 200, "GET /auth/me")["id"], userId, "me.id");
    equal(expectJson(await http.send("POST", "/auth/logout", { token: firstToken }), 200, "POST /auth/logout")["signedOut"], true, "logout.signedOut");
    expectStatus(await http.get("/auth/me", { token: firstToken }), 401, "GET /auth/me after logout");
    const login = await http.post("/auth/login", { email: account.email, password: account.password });
    expectJson(login, 200, "POST /auth/login");
    const next = ctx.readSession(login.body, "login");
    equal(next.userId, userId, "login.user.id");
    ok(next.token !== firstToken, "login must issue a fresh token");
    ctx.session = next;
  });

  await step("projects, API key and cross-project isolation (403)", async () => {
    const { a, b } = await ctx.ensureProjects();
    const key = await ctx.ensureApiKey();
    const token = (await ctx.ensureSession()).token;
    const keys = expectJson(await http.get(`/projects/${a.id}/keys`, { token }), 200, "GET keys");
    ok(!JSON.stringify(keys["items"]).includes(key.secret), "key listing must not leak secret");
    arr(expectJson(await http.get(`/projects/${a.id}/databases`, { token: key.secret }), 200, "own project DBs")["items"], "own DBs");
    expectJson(await http.get(`/projects/${b.id}/databases`, { token: key.secret }), 403, "cross-project API key");
  });

  await step("cross-origin cookie CSRF blocked (403) while bearer allowed", async () => {
    const token = (await ctx.ensureSession()).token;
    const blocked = await http.post("/projects", { name: "csrf_evil" }, { headers: { cookie: `ts_session=${token}`, origin: "https://evil.example" } });
    equal(expectJson(blocked, 403, "cross-origin cookie POST")["code"], "csrf_blocked", "csrf code");
    const allowed = await http.post("/projects", { name: "csrf_ok" }, { token, headers: { origin: "https://evil.example" } });
    const project = expectJson(allowed, 201, "bearer POST ignores Origin");
    expectJson(await http.delete(`/projects/${str(project["id"], "csrf_ok.id")}`, { token }), 200, "cleanup csrf_ok");
  });
}
