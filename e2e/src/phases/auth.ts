import { randomUUID } from "node:crypto";
import { arr, equal, field, obj, ok, str } from "../assert.ts";
import type { Context } from "../context.ts";
import { expectJson, expectStatus } from "../http.ts";
import { assertNotStored, linkToken, waitForMail } from "../mail.ts";
import type { Step } from "../runner.ts";

const ForgotAccepted = "If an account exists for that email, a password reset link has been sent.";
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
      if (route === "/" || route === "/login" || route === "/docs") {
        const script = /<script type="module" src="(\/vendor\/datastar\/datastar[^"]*\.js)"><\/script>/.exec(res.text);
        ok(script !== null && !res.text.includes("cdn.jsdelivr.net"), `${route} loads datastar from the application only`);
        const bundle = await http.get(script?.[1] ?? "");
        expectStatus(bundle, 200, `${route} vendored datastar`);
        ok(bundle.text.startsWith("// Datastar v1.0.5"), `${route} datastar 1.0.5`);
      }
      if (route === "/") {
        ok(res.text.includes('href="/docs"'), "landing links to /docs");
      }
    }
    expectStatus(await http.get("/docs/does-not-exist"), 404, "GET /docs/does-not-exist");
    const canon = await http.get("/docs/QuickStart", { redirect: "manual" });
    expectStatus(canon, 301, "GET /docs/QuickStart canonical redirect");
    equal(canon.headers.get("location"), "/docs/quickstart", "canonical docs redirect location");
    const docsNav = await http.get("/_/docs/navigate?to=/docs/querying");
    expectStatus(docsNav, 200, "GET /_/docs/navigate");
    ok(docsNav.text.includes("data: selector #docs-article"), "docs nav patches article");
    ok(docsNav.text.includes("data: selector #docs-toc"), "docs nav patches toc");
    const docsSearch = await http.get("/_/docs/search?q=PatchSignalsAsync");
    expectStatus(docsSearch, 200, "GET /_/docs/search");
    ok(docsSearch.text.includes("data: selector #docs-search-results"), "docs search patches results");
    ok(docsSearch.text.includes("/docs/realtime"), "docs search indexes code snippets");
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

  await step("unknown email answers and locks exactly like an account", async () => {
    const ghost = `ghost-${randomUUID().slice(0, 8)}@example.com`;
    const guesses = await Promise.all(Array.from({ length: 10 }, (_, attempt) => http.post("/auth/login", { email: ghost, password: `wrong-${attempt}` })));
    equal(guesses.map((res) => res.status).sort(), [...Array<number>(9).fill(401), 429], "ten parallel wrong guesses on an unknown email");
    const locked = await http.post("/auth/login", { email: ghost, password: "wrong-10" });
    const body = expectJson(locked, 429, "wrong guess after the lock on an unknown email");
    equal(body["code"], "account_locked", "unknown email lock code");
    const retryAfter = Number(locked.headers.get("retry-after"));
    ok(retryAfter >= 890 && retryAfter <= 900, `unknown email Retry-After ${String(retryAfter)} within 890..900`);
    equal(body["message"], `Too many failed sign-in attempts for this account. Retry after ${String(retryAfter)} seconds.`, "unknown email lock message");
  });

  await step("email verification, forgot and reset password via captured mail", async () => {
    const seen = new Set<string>();
    const email = `mail-${randomUUID().slice(0, 8)}@example.com`;
    const firstPassword = "first-password-1234";
    const nextPassword = "second-password-5678";
    equal(field(expectJson(await http.get("/discovery"), 200, "GET /discovery"), "capabilities.email", "discovery"), true, "capabilities.email");
    const reg = expectJson(await http.post("/auth/register", { email, password: firstPassword, name: "Mail Runner" }), 201, "register mail account");
    const session = str(reg["token"], "mail register token");
    equal(field(reg, "user.emailVerified", "mail register"), false, "register emailVerified");
    const preVerification = str(expectJson(await http.post("/auth/login", { email, password: firstPassword }), 200, "second session before verification")["token"], "pre-verification session token");
    const verifyMail = await waitForMail(ctx.mailDir, email, "Verify", seen);
    ok(verifyMail.html.includes("Verify email address"), `${verifyMail.subject}: html includes Verify email address CTA`);
    const verifyToken = linkToken(verifyMail, "/verify-email");
    const confirmPage = await http.get(`/verify-email?token=${verifyToken}`);
    expectStatus(confirmPage, 200, "GET /verify-email?token");
    ok(confirmPage.text.includes(`value="${verifyToken}"`), "verify page posts the token on confirm");
    equal(expectJson(await http.post("/auth/verify-email", { token: verifyToken }, { token: session }), 200, "POST /auth/verify-email")["verified"], true, "verified");
    equal(expectJson(await http.post("/auth/verify-email", { token: verifyToken }), 400, "verify token replay")["code"], "invalid_token", "replay code");
    expectStatus(await http.get("/auth/me", { token: preVerification }), 401, "other pre-verification session revoked on first verification");
    equal(expectJson(await http.get("/auth/me", { token: session }), 200, "GET /auth/me verified")["emailVerified"], true, "me.emailVerified");
    equal(expectJson(await http.send("POST", "/auth/resend-verification", { token: session }), 200, "resend when verified")["alreadyVerified"], true, "alreadyVerified");
    const accepted = expectJson(await http.post("/auth/forgot-password", { email }), 202, "POST /auth/forgot-password");
    const unknown = expectJson(await http.post("/auth/forgot-password", { email: `nobody-${randomUUID().slice(0, 8)}@example.com` }), 202, "forgot unknown email");
    equal(unknown, accepted, "forgot-password response must not reveal whether the account exists");
    equal(accepted["message"], ForgotAccepted, "forgot-password message");
    const resetMail = await waitForMail(ctx.mailDir, email, "Reset", seen);
    ok(resetMail.html.includes("Reset password"), `${resetMail.subject}: html includes Reset password CTA`);
    const resetToken = linkToken(resetMail, "/reset-password");
    assertNotStored(ctx.dataDir, [verifyToken, resetToken]);
    expectStatus(await http.get(`/reset-password?token=${resetToken}`), 200, "GET /reset-password?token");
    equal(expectJson(await http.post("/auth/reset-password", { token: resetToken, newPassword: "short" }), 400, "reset weak password")["code"], "validation_error", "weak password code");
    equal(expectJson(await http.post("/auth/reset-password", { token: resetToken, newPassword: nextPassword }), 200, "POST /auth/reset-password")["reset"], true, "reset");
    expectStatus(await http.get("/auth/me", { token: session }), 401, "old session after reset");
    equal(expectJson(await http.post("/auth/reset-password", { token: resetToken, newPassword: nextPassword }), 400, "reset token replay")["code"], "invalid_token", "reset replay code");
    expectJson(await http.post("/auth/login", { email, password: firstPassword }), 401, "login with old password");
    const login = expectJson(await http.post("/auth/login", { email, password: nextPassword }), 200, "login with new password");
    equal(field(login, "user.emailVerified", "login"), true, "login emailVerified");
    const formPost = await http.send("POST", "/forgot-password", {
      body: `email=${encodeURIComponent(`nobody-${randomUUID().slice(0, 8)}@example.com`)}`,
      contentType: "application/x-www-form-urlencoded",
      headers: { origin: http.baseUrl },
    });
    expectStatus(formPost, 200, "browser POST /forgot-password");
    ok(formPost.text.includes(ForgotAccepted), "forgot-password page confirms the request");
    const paths = obj(expectJson(await http.get("/openapi/terrascale.json"), 200, "GET openapi")["paths"], "openapi paths");
    for (const route of ["/forgot-password", "/reset-password", "/verify-email"]) {
      const page = await http.get(route);
      expectStatus(page, 200, `GET ${route}`);
      ok((page.headers.get("content-type") ?? "").startsWith("text/html"), `${route} is html`);
      equal(page.headers.get("x-frame-options"), "DENY", `${route} frame protection`);
      equal(page.headers.get("referrer-policy"), "same-origin", `${route} keeps tokens out of cross-origin referrers`);
      ok(!(route in paths), `${route} must be excluded from OpenAPI`);
      ok(`/auth${route}` in paths, `/auth${route} must be documented in OpenAPI`);
    }
  });

  await step("account summary and connected social accounts", async () => {
    const token = (await ctx.ensureSession()).token;
    const summary = expectJson(await http.get("/auth/me/summary", { token }), 200, "GET /auth/me/summary");
    equal(field(summary, "user.id", "summary"), userId, "summary.user.id");
    equal([summary["mfaEnabled"], summary["planSlug"], summary["subscriptionStatus"], summary["linkedProviders"]], [false, "free", "active", []], "summary defaults");
    ok(typeof summary["ownedProjects"] === "number" && summary["sharedProjects"] === 0, "summary project counts");
    const social = expectJson(await http.get("/auth/social", { token }), 200, "GET /auth/social");
    equal(social["items"], [], "no linked social accounts");
    arr(social["availableProviders"], "availableProviders");
    equal(expectJson(await http.delete("/auth/social/google", { token }), 404, "DELETE /auth/social/google")["code"], "social_identity_not_found", "unlink code");
    expectStatus(await http.get("/auth/me/summary"), 401, "anonymous summary");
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
