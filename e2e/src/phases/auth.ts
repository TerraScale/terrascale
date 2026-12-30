import { createHash, createHmac, generateKeyPairSync, randomBytes, randomUUID, sign as cryptoSign } from "node:crypto";
import { arr, equal, field, obj, ok, str } from "../assert.ts";
import type { Context } from "../context.ts";
import { assertDialogContract } from "../dialog-contract.ts";
import { expectJson, expectStatus, type HttpResponse } from "../http.ts";
import { assertNotStored, linkToken, waitForMail } from "../mail.ts";
import type { Step } from "../runner.ts";
import { serverIdentity, serverLimits } from "../server.ts";

const ForgotAccepted = "If an account exists for that email, a password reset link has been sent.";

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
        const head = await http.send("HEAD", route);
        expectStatus(head, 200, `HEAD ${route}`);
        equal(head.text, "", `HEAD ${route} omits the body`);
        const script = /<script type="module" src="(\/vendor\/datastar\/datastar[^"]*\.js)"><\/script>/.exec(res.text);
        ok(script !== null && !res.text.includes("cdn.jsdelivr.net"), `${route} loads datastar from the application only`);
        const bundle = await http.get(script?.[1] ?? "");
        expectStatus(bundle, 200, `${route} vendored datastar`);
        ok(bundle.text.startsWith("// Datastar v1.0.5"), `${route} datastar 1.0.5`);
      }
      if (route === "/") {
        ok(res.text.includes('href="/docs"'), "landing links to /docs");
        const cards = [...res.text.matchAll(/<article[^>]+data-plan="([^"]+)"[^>]*>([\s\S]*?)<\/article>/g)];
        equal(cards.filter(card => card[2]?.includes('href="/docs/free-reads"')).map(card => card[1]),
          ["free", "hobby", "pro", "enterprise"], "all pricing plans include the Free Read CDN guide");
        ok(res.text.includes('id="read-calculator"') && res.text.includes('data-result="hits"'), "pricing includes the free read calculator");
        const fills = str(/<input\b[^>]*\bname="fills"[^>]*>/.exec(res.text)?.[0], "cache fills input");
        ok(/\bmin="0"/.test(fills) && /\bvalue="1"/.test(fills), "calculator accepts a warm cache and defaults to one fill");
        const calculator = /<script[^>]+src="(\/read-calculator[^"]*\.js)"/.exec(res.text);
        const asset = await http.get(str(calculator?.[1], "read calculator script URL"));
        expectStatus(asset, 200, "read calculator module");
        ok(asset.headers.get("content-type")?.includes("javascript"), "calculator is a JavaScript asset");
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
    for (const [query, expected] of [["price limits", "/docs/auth-and-billing"], ["forgot password", "/docs/auth-and-billing"], ["delete database", "/docs/data-model"], ["webhok", "/docs/webhooks"]] as const) {
      const first = /<a id="docs-hit-0"[\s\S]*?href="([^"]+)"/.exec((await http.get(`/_/docs/search?q=${encodeURIComponent(query)}`)).text)?.[1] ?? "";
      ok(first.split("#")[0] === expected, `docs search for "${query}" starts with ${expected}, not ${first}`);
    }
    const docs = await http.get("/docs");
    const articles = Array.from(docs.text.matchAll(/href="(\/docs\/[a-z-]+)"/g), match => match[1]!);
    ok(articles.includes("/docs/auth-and-billing"), "public docs navigation includes billing");
    ok(articles.includes("/docs/free-reads"), "public docs navigation includes free repeat reads");
    for (const path of new Set(["/health", "/ready", "/regions", "/discovery", "/", "/login", "/terms", "/privacy", "/security", "/docs", "/_/landing/health", ...articles])) {
      const page = await http.get(path);
      expectStatus(page, 200, path);
      if (path === "/docs/free-reads") {
        ok(page.text.includes("CF-Cache-Status") && page.text.includes("X-TerraScale-Bookmark")
          && page.text.includes('href="/#read-calculator"'), "free reads guide explains hits, bypasses and links to the calculator");
      }
      ok(![serverIdentity.node, "/internal/", "terrascale/system/", "TS_REPLICATION_", "TS_S3_", "TS_ENGINE_"].some(value => page.text.includes(value)), `${path} omits infrastructure details`);
    }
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

  await step("a session names its browser, system and country, and nothing else about the person", async () => {
    const person = { email: `client-${randomUUID().slice(0, 8)}@example.com`, password: account.password };
    const registered = str(expectJson(await http.post("/auth/register", { ...person, name: "Client Names" }, { headers: { "user-agent": "curl/8.7.1", "cf-ipcountry": "XX" } }), 201, "register from a tool")["token"], "tool session");
    const agent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:146.0) Gecko/20100101 Firefox/146.0";
    const signedIn = await http.form("/login", person, { redirect: "manual", headers: { origin: http.baseUrl, "user-agent": agent, "cf-ipcountry": "BR" } });
    ok([302, 303].includes(signedIn.status), `console sign-in redirects (got ${signedIn.status})`);
    const listed = await http.get("/auth/sessions", { token: registered });
    const items = arr(expectJson(listed, 200, "GET /auth/sessions")["items"], "sessions").map((item) => obj(item, "session"));
    const shown = items.map((item) => [item["browser"], item["system"], item["country"] ?? null]).sort();
    equal(shown, [["Firefox", "Windows", "BR"], ["Other", "Other", null]], "browser and system come from fixed lists and an unknown country stays empty");
    ok(!listed.text.includes("146.0") && !listed.text.includes("curl"), "the browser text itself is not kept");
    const page = await http.get("/app/account", { headers: { cookie: `ts_session=${registered}` } });
    ok(page.text.includes("Firefox on Windows") && page.text.includes("Country: BR"), "Account names the browser, system and country");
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
      redirect: "manual",
    });
    expectStatus(formPost, 303, "browser POST /forgot-password");
    const location = formPost.headers.get("location") ?? "";
    ok(location.startsWith("/forgot-password?result="), "forgot-password redirects without email");
    const cookie = formPost.headers.get("set-cookie")?.split(";")[0] ?? "";
    const sentPage = await http.get(location, { headers: { cookie } });
    ok(sentPage.text.includes('id="forgot-password-sent"'), "forgot-password page confirms the request");
    const paths = obj(expectJson(await http.get("/openapi/terrascale.json"), 200, "GET openapi")["paths"], "openapi paths");
    const options = obj(field(paths, "/auth/passkeys/register/options.post.requestBody.content", "passkey options"), "passkey request formats");
    equal(Object.keys(options), ["application/json"], "passkey step-up advertises JSON only");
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

  await step("after too many attempts the button that sends the mail again unlocks when the server allows it, not after a full minute", async () => {
    const headers = { origin: http.baseUrl, "x-forwarded-for": "203.0.113.50" };
    const email = `nobody-${randomUUID().slice(0, 8)}@example.com`;
    const attempt = (): Promise<HttpResponse> => http.post("/auth/forgot-password", { email }, { headers });
    let refused = await attempt();
    for (let sent = 0; refused.status !== 429 && sent <= 2 * serverLimits.authRateLimitPerMinute; sent += 20) {
      refused = (await Promise.all(Array.from({ length: 20 }, attempt))).find((answer) => answer.status === 429) ?? refused;
    }
    for (let i = 0; i < 60 && Number(refused.headers.get("retry-after")) > 50; i++) {
      await new Promise((resolve) => setTimeout(resolve, 500));
      refused = await attempt();
    }
    equal(refused.status, 429, "the limit is reached");
    const again = await http.form("/forgot-password", { step: "resend", email }, { headers, redirect: "manual" });
    expectStatus(again, 303, "send it again");
    const page = await http.get(again.headers.get("location") ?? "", { headers: { ...headers, cookie: again.headers.get("set-cookie")?.split(";")[0] ?? "" } });
    const told = Number(/Try again in (\d+) seconds/.exec(page.text)?.[1]);
    const locked = Number(/data-resend-wait="(\d+)"/.exec(page.text)?.[1]);
    ok(told > 0 && told <= 50, `the page names the wait of the server: ${told}`);
    ok(locked <= told && locked >= told - 5, `the button is locked for ${locked} seconds and the page says ${told}`);
  });

  await step("console first steps: sign up, find the way back, create the first project and database, verify the email address", async () => {
    const email = `first-${randomUUID().slice(0, 8)}@example.com`;
    const wrong = await http.form("/register", { name: "", email: "no-at-sign", password: "short" }, { headers: { origin: http.baseUrl } });
    ok(["auth-name-error", "auth-email-error", "auth-password-error"].every((id) => wrong.text.includes(`id="${id}"`)), "sign-up names every wrong field at once");
    const signUp = await http.form("/register", { name: "First Steps", email, password: "first-steps-password-1234" }, { headers: { origin: http.baseUrl }, redirect: "manual" });
    expectStatus(signUp, 303, "sign up on the page");
    const token = /ts_session=([^;]+)/.exec(signUp.headers.get("set-cookie") ?? "")?.[1] ?? "";
    ok(token.length > 0, "sign-up signs the new customer in");
    const headers = { cookie: `ts_session=${token}`, origin: http.baseUrl };
    const open = async (path: string): Promise<string> => {
      const page = await http.get(path, { headers });
      expectStatus(page, 200, `GET ${path}`);
      return page.text;
    };
    const setupOpen = (html: string): boolean => !/<a [^>]*id="nav-setup"[^>]*display: none/.test(html);
    const act = async (action: string, fields: Readonly<Record<string, string>>): Promise<string> => {
      const answer = await http.form(`/app/_/${action}`, fields, { headers: { ...headers, "datastar-request": "true" } });
      expectStatus(answer, 200, action);
      return answer.text;
    };
    const start = await open("/app");
    ok(start.includes('id="setup-plan"') && setupOpen(start), "a new customer starts with the first steps");
    ok(start.includes('id="verify-email-resend"') && !start.includes("stop working when you verify"), "a new customer is not warned about keys they do not have");
    ok((await open("/app/files")).includes('id="setup-start"'), "a page without a project leads back to the first steps");
    await act("setup/project", { name: "first_project", plan: "free" });
    const projects = arr(expectJson(await http.get("/projects", { token }), 200, "own projects")["items"], "own projects");
    const projectId = str(obj(projects[0], "first project")["id"], "first project id");
    ok(setupOpen(await open(`/app/keys?projectId=${projectId}`)), "the first steps stay in the menu until there is a database");
    const regions = /name="regions"[^>]*value="([^"]+)"/.exec(await open(`/app/setup?projectId=${projectId}&step=database&plan=free`))?.[1] ?? "";
    ok(regions.length > 0, "the database step offers a region");
    await act(`setup/database?projectId=${projectId}`, { name: "main", plan: "free", regions });
    const keys = await open(`/app/keys?projectId=${projectId}`);
    ok(!setupOpen(keys) && keys.includes('id="keys-api-unverified"'), "the menu entry goes, and the key dialog says what verifying does to a key");
    const overview = await http.get(`/app/_/tabs/overview?projectId=${projectId}`, { headers });
    ok(/id="overview-start-key" aria-current="step"/.test(overview.text) && !overview.text.includes('id="overview-metrics"'), "an empty project shows one next step");
    const verify = linkToken(await waitForMail(ctx.mailDir, email, "Verify", new Set<string>()), "/verify-email");
    expectStatus(await http.form("/verify-email", { token: verify }, { headers }), 200, "verify on the page");
    const verified = await open(`/app/keys?projectId=${projectId}`);
    ok(!verified.includes('id="verify-email"') && !verified.includes('id="keys-api-unverified"'), "nothing asks a verified customer to verify");
  });

  await step("keys that end when the address is verified: a line before, a notice after, the reason on the pages", async () => {
    const seen = new Set<string>();
    const origin = http.baseUrl;
    const password = "ended-keys-password-1234";
    const signUp = async (label: string): Promise<{ readonly email: string; readonly token: string }> => {
      const email = `${label}-${randomUUID().slice(0, 8)}@example.com`;
      return { email, token: str(expectJson(await http.post("/auth/register", { email, password, name: "Ended Keys" }), 201, `register ${label}`)["token"], "session") };
    };
    const open = async (path: string, session: string, cookies = ""): Promise<HttpResponse> => {
      const page = await http.get(path, { headers: { cookie: `ts_session=${session}${cookies}`, origin } });
      expectStatus(page, 200, `GET ${path}`);
      return page;
    };
    const act = async (action: string, fields: Readonly<Record<string, string>>, session: string): Promise<HttpResponse> => {
      const answer = await http.form(`/app/_/${action}`, fields, { headers: { cookie: `ts_session=${session}`, origin, "datastar-request": "true" } });
      expectStatus(answer, 200, action);
      return answer;
    };
    const createProject = async (session: string): Promise<string> =>
      str(expectJson(await http.post("/projects", { name: "ended_keys" }, { token: session }), 201, "project")["id"], "project id");
    const requestAll = async (email: string): Promise<{ readonly code: string; readonly codeMail: string; readonly link: string; readonly reset: string }> => {
      expectStatus(await http.post("/auth/login/code", { email }), 202, "request code");
      expectStatus(await http.post("/auth/login/magic", { email }), 202, "request link");
      expectStatus(await http.post("/auth/forgot-password", { email }), 202, "request reset");
      const codeMail = await waitForMail(ctx.mailDir, email, "sign-in code", seen);
      const link = await waitForMail(ctx.mailDir, email, "Sign in to TerraScale", seen);
      const reset = await waitForMail(ctx.mailDir, email, "Reset your TerraScale password", seen);
      const path = (text: string, route: string): string => str(new RegExp(`${route}\\?token=\\S+`).exec(text)?.[0], `${route} link`);
      return { code: /Sign-in code:\s*([0-9]{6})/.exec(codeMail.text)?.[1] ?? "", codeMail: codeMail.text, link: path(link.text, "/login/magic"), reset: path(reset.text, "/reset-password") };
    };
    const line = "API keys you already made stop working";
    const notice = 'id="keys-ended-notice"';

    const plain = await signUp("no-keys");
    const plainMails = await requestAll(plain.email);
    ok(!plainMails.codeMail.includes(line), "an account without keys gets the usual code mail");
    for (const path of [plainMails.link, plainMails.reset]) {
      ok(!(await http.get(path)).text.includes(line), `${path.split("?")[0]} says nothing without keys`);
    }

    const owner = await signUp("ended");
    const project = await createProject(owner.token);
    const first = str(expectJson(await http.post(`/projects/${project}/keys`, { name: "build-server" }, { token: owner.token }), 201, "first key")["secret"], "first secret");
    const made = await act(`keys/api-keys/create?projectId=${project}`, { name: "nightly-job", scopes: "read", tenantMode: "none" }, owner.token);
    ok(made.text.includes("nightly-job") && !/ts_ended_keys=/.test(made.headers.get("set-cookie") ?? ""), "a key made before the address is verified does not close the later notice");
    const mails = await requestAll(owner.email);
    ok(mails.codeMail.includes(line) && mails.codeMail.indexOf(line) < mails.codeMail.indexOf("Sign-in code:"), "the code mail says it in one line above the code");
    for (const path of [mails.link, mails.reset]) {
      ok((await http.get(path)).text.includes(line), `${path.split("?")[0]} says it before the button`);
    }
    for (const route of ["/login/code", "/login/magic", "/forgot-password"]) {
      ok(!(await http.get(`${route}?email=${encodeURIComponent(owner.email)}`)).text.includes(line), `${route} tells a stranger nothing about the account`);
    }

    const session = str(expectJson(await http.post("/auth/login/code/verify", { email: owner.email, code: mails.code }), 200, "sign in with the code")["token"], "code session");
    const refused = expectJson(await http.get("/auth/key", { token: first }), 401, "ended key");
    equal(refused["code"], "key_revoked", "ended key code");
    const message = str(refused["message"], "ended key message");
    ok(message.includes("audit log") && !/verif|e-?mail/i.test(message), "the answer leads the owner to the reason and tells a stranger nothing");
    const keysPath = `/app/keys?projectId=${project}`;
    const page = (await open(keysPath, session)).text;
    ok(page.includes(notice) && page.includes("2 API keys stopped working") && page.includes("build-server") && page.includes("nightly-job"), "the notice counts and names the keys");
    const tab = (await open(`/app/_/tabs/keys?projectId=${project}`, session)).text;
    equal((tab.match(/data-ended-key=/g) ?? []).length, 2, "the keys page lists the ended keys");
    ok(tab.includes("Made before the email address was verified") && tab.includes("action=api_key.revoked"), "the keys page says why and leads to the audit log");
    const log = (await open(`/app/_/tabs/audit?projectId=${project}&action=api_key.revoked`, session)).text;
    ok(/ts-audit-reason">Made before the email address was verified/.test(log), "the audit log says why in words");

    ok((await open("/app", session)).text.includes(notice), "the notice stays on the next page");
    const closed = await act(`keys/ended/close?projectId=${project}`, {}, session);
    const cookie = /ts_ended_keys=[^;]+/.exec(closed.headers.get("set-cookie") ?? "")?.[0] ?? "";
    ok(cookie.length > 0 && !(await open(keysPath, session, `; ${cookie}`)).text.includes(notice), "closing it keeps it closed");
    ok((await open(keysPath, session)).text.includes(notice), "another browser still shows it");
    await act(`keys/api-keys/create?projectId=${project}`, { name: "build-server-2", scopes: "read", tenantMode: "none" }, session);
    ok(!(await open(keysPath, session)).text.includes(notice), "a new key ends the notice in every browser");
  });

  await step("asking for a sign-in link, a code or a reset takes the same time for an unknown address and for an unverified account with a key", async () => {
    const accounts = 72;
    const known = Array.from({ length: accounts }, () => `timed-${randomUUID()}@example.com`);
    const unknown = Array.from({ length: accounts }, () => `nobody-${randomUUID()}@example.com`);
    for (let i = 0; i < accounts; i += 4) {
      await Promise.all(known.slice(i, i + 4).map(async (email, j) => {
        const token = str(expectJson(await http.post("/auth/register", { email, password: "timed-password-1234", name: "Timed" }, { headers: { "x-forwarded-for": `198.51.100.${i + j + 1}` } }), 201, "register timed")["token"], "token");
        const project = str(expectJson(await http.post("/projects", { name: "timed" }, { token }), 201, "timed project")["id"], "project id");
        expectStatus(await http.post(`/projects/${project}/keys`, { name: "timed" }, { token }), 201, "timed key");
      }));
    }
    const median = (times: readonly number[]): number => [...times].sort((a, b) => a - b)[Math.floor(times.length / 2)] ?? 0;
    for (const route of ["/auth/login/magic", "/auth/login/code", "/auth/forgot-password"]) {
      const ratios: number[] = [];
      for (let i = 0; i < accounts; i++) {
        const pair = [["known", known[i] ?? ""], ["unknown", unknown[i] ?? ""]] as const;
        const taken = { known: 0, unknown: 0 };
        for (const [kind, email] of i % 2 === 0 ? pair : pair.toReversed()) {
          const started = performance.now();
          const answer = await http.post(route, { email }, { headers: { "x-forwarded-for": `198.51.100.${i + 101}` } });
          taken[kind] = performance.now() - started;
          expectStatus(answer, 202, `${route} ${kind}`);
        }
        ratios.push(taken.known / taken.unknown);
      }
      const middle = median(ratios);
      ok(middle < 1.8, `${route}: in the middle of ${accounts} pairs an unverified account takes ${middle.toFixed(2)} times as long as an unknown address`);
    }
  });

  await step("email sign-in code, magic link, verified email change, MFA recovery rotation and passkeys", async () => {
    const seen = new Set<string>();
    const email = `pwless-${randomUUID().slice(0, 8)}@example.com`;
    const nextEmail = `changed-${randomUUID().slice(0, 8)}@example.com`;
    const password = "passwordless-test-1234";
    const reg = expectJson(await http.post("/auth/register", { email, password, name: "Passwordless User" }), 201, "register pwless");
    let token = str(reg["token"], "pwless token");

    const codeReq = expectJson(await http.post("/auth/login/code", { email }), 202, "POST /auth/login/code");
    const codeUnknown = expectJson(await http.post("/auth/login/code", { email: `nobody-${randomUUID().slice(0, 8)}@example.com` }), 202, "POST /auth/login/code unknown");
    equal(codeUnknown, codeReq, "login code must not reveal account existence");
    const codeMail = await waitForMail(ctx.mailDir, email, "sign-in code", seen);
    const codeMatch = /Sign-in code:\s*([0-9]{6})/.exec(codeMail.text);
    ok(codeMatch?.[1] !== undefined, `sign-in code mail must contain 6-digit code: ${codeMail.text}`);
    const loginCode = codeMatch?.[1] ?? "";
    equal(expectJson(await http.post("/auth/login/code/verify", { email, code: "000000" }), 400, "wrong login code")["code"], "invalid_code", "wrong login code");
    const codeSession = expectJson(await http.post("/auth/login/code/verify", { email, code: loginCode }), 200, "POST /auth/login/code/verify");
    equal(field(codeSession, "user.emailVerified", "code login"), true, "code login verifies email");
    equal(expectJson(await http.post("/auth/login/code/verify", { email, code: loginCode }), 400, "replay login code")["code"], "invalid_code", "replay login code");
    token = str(codeSession["token"], "codeSession.token");

    const magicReq = expectJson(await http.post("/auth/login/magic", { email }), 202, "POST /auth/login/magic");
    const magicUnknown = expectJson(await http.post("/auth/login/magic", { email: `nobody-${randomUUID().slice(0, 8)}@example.com` }), 202, "POST /auth/login/magic unknown");
    equal(magicUnknown, magicReq, "magic link must not reveal account existence");
    const magicMail = await waitForMail(ctx.mailDir, email, "Sign in to TerraScale", seen);
    const magicToken = linkToken(magicMail, "/login/magic");
    const magicConfirm = await http.get(`/login/magic?token=${magicToken}`);
    expectStatus(magicConfirm, 200, "GET /login/magic?token");
    ok(magicConfirm.text.includes(`value="${magicToken}"`), "magic link page renders confirmation form");
    const magicSession = expectJson(await http.post("/auth/login/magic/verify", { token: magicToken }), 200, "POST /auth/login/magic/verify");
    equal(field(magicSession, "user.email", "magic login"), email, "magic login email");
    equal(expectJson(await http.post("/auth/login/magic/verify", { token: magicToken }), 400, "replay magic link")["code"], "invalid_token", "replay magic link");
    const otherSession = token;
    token = str(magicSession["token"], "magicSession.token");

    const changeReq = expectJson(await http.post("/auth/email-change", { newEmail: nextEmail, password }, { token }), 202, "POST /auth/email-change");
    equal(changeReq["pending"], true, "email change pending");
    const changeMail = await waitForMail(ctx.mailDir, nextEmail, "Confirm your new TerraScale email", seen);
    await waitForMail(ctx.mailDir, email, "Email change requested", seen);
    const changeCode = /Confirmation code:\s*([0-9]{6})/.exec(changeMail.text)?.[1] ?? "";
    ok(changeCode.length === 6, `email change mail must contain 6-digit code: ${changeMail.text}`);
    const changed = expectJson(await http.post("/auth/email-change/confirm", { code: changeCode }, { token }), 200, "POST /auth/email-change/confirm");
    equal(changed["email"], nextEmail, "changed email");
    expectStatus(await http.get("/auth/me", { token: otherSession }), 401, "other sessions revoked after email change");
    expectJson(await http.post("/auth/login", { email, password }), 401, "old email login rejected");
    expectJson(await http.post("/auth/login", { email: nextEmail, password }), 200, "new email login works");

    const mfaSetup = expectJson(await http.send("POST", "/auth/mfa/setup", { token }), 200, "mfa setup for rotation");
    const base32 = str(mfaSetup["secret"], "mfaSetup.secret");
    const oldCodes = arr(mfaSetup["recoveryCodes"], "oldCodes").map((c, i) => str(c, `oldCodes[${i}]`));
    const decodeBase32 = (input: string): Buffer => {
      const alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
      let bits = 0;
      let value = 0;
      const out: number[] = [];
      for (const ch of input.toUpperCase()) {
        const idx = alphabet.indexOf(ch);
        if (idx < 0) continue;
        value = (value << 5) | idx;
        bits += 5;
        if (bits >= 8) {
          bits -= 8;
          out.push((value >>> bits) & 0xff);
        }
      }
      return Buffer.from(out);
    };
    const genTotp = (key: Buffer, stepNum: number): string => {
      const counter = Buffer.alloc(8);
      counter.writeBigUInt64BE(BigInt(stepNum));
      const digest = createHmac("sha1", key).update(counter).digest();
      const offset = (digest[digest.length - 1] ?? 0) & 0x0f;
      const num = (((digest[offset] ?? 0) & 0x7f) << 24) | (((digest[offset + 1] ?? 0) & 0xff) << 16) | (((digest[offset + 2] ?? 0) & 0xff) << 8) | ((digest[offset + 3] ?? 0) & 0xff);
      return String(num % 1_000_000).padStart(6, "0");
    };
    const mfaKey = decodeBase32(base32);
    const stepNow = Math.floor(Date.now() / 30_000);
    expectJson(await http.post("/auth/mfa/confirm", { code: genTotp(mfaKey, stepNow) }, { token }), 200, "confirm mfa");
    const rotated = expectJson(await http.post("/auth/mfa/recovery-codes", { password, code: genTotp(mfaKey, stepNow + 1) }, { token }), 200, "POST /auth/mfa/recovery-codes");
    const newCodes = arr(rotated["recoveryCodes"], "newCodes").map((c, i) => str(c, `newCodes[${i}]`));
    equal(newCodes.length, 8, "regenerated recovery codes count");
    ok(newCodes.every((c) => !oldCodes.includes(c)), "regenerated codes differ from old codes");
    const mfaLogin = expectJson(await http.post("/auth/login", { email: nextEmail, password }), 200, "login mfa challenge");
    const chall = str(mfaLogin["challengeToken"], "chall");
    expectStatus(await http.post("/auth/mfa/challenge", { challengeToken: chall, code: oldCodes[0] ?? "" }), 401, "old recovery code rejected");
    expectJson(await http.post("/auth/mfa/challenge", { challengeToken: chall, code: newCodes[0] ?? "" }), 200, "new recovery code works");

    const registerOptions = "/auth/passkeys/register/options";
    equal(expectJson(await http.send("POST", registerOptions, { token }), 403, "passkey without step-up")["code"], "password_required", "passkey enrollment requires the current password");
    equal(expectJson(await http.post(registerOptions, { password }, { token }), 403, "passkey without second factor")["code"], "mfa_code_required", "passkey enrollment requires MFA when enabled");
    const regOpts = expectJson(await http.post(registerOptions, { password, code: newCodes[1] }, { token }), 200, "POST /auth/passkeys/register/options");
    const rpId = str(obj(regOpts["rp"], "rp")["id"], "rp.id");
    const origin = new URL(http.baseUrl).origin;
    const { publicKey, privateKey } = generateKeyPairSync("ec", { namedCurve: "prime256v1" });
    const jwk = publicKey.export({ format: "jwk" });
    const xBytes = Buffer.from(str(jwk["x"], "jwk.x"), "base64url");
    const yBytes = Buffer.from(str(jwk["y"], "jwk.y"), "base64url");
    const credId = randomBytes(16);
    const credIdB64 = credId.toString("base64url");
    const cborBytes = (buf: Buffer): Buffer => buf.length < 24 ? Buffer.concat([Buffer.from([0x40 | buf.length]), buf]) : Buffer.concat([Buffer.from([0x58, buf.length]), buf]);
    const cborText = (txt: string): Buffer => {
      const b = Buffer.from(txt, "utf8");
      return Buffer.concat([Buffer.from([0x60 | b.length]), b]);
    };
    const coseKey = Buffer.concat([
      Buffer.from([0xa5]),
      Buffer.from([0x01, 0x02]),
      Buffer.from([0x03, 0x26]),
      Buffer.from([0x20, 0x01]),
      Buffer.from([0x21]), cborBytes(xBytes),
      Buffer.from([0x22]), cborBytes(yBytes),
    ]);
    const rpHash = createHash("sha256").update(rpId).digest();
    const credLen = Buffer.alloc(2);
    credLen.writeUInt16BE(credId.length);
    const authDataCreate = Buffer.concat([rpHash, Buffer.from([0x45]), Buffer.alloc(4), Buffer.alloc(16), credLen, credId, coseKey]);
    const attObj = Buffer.concat([
      Buffer.from([0xa2]),
      cborText("fmt"), cborText("none"),
      cborText("authData"), Buffer.concat([Buffer.from([0x58, authDataCreate.length]), authDataCreate]),
    ]);
    const regClientData = Buffer.from(JSON.stringify({ type: "webauthn.create", challenge: str(regOpts["challenge"], "reg.challenge"), origin }));
    const createdKey = expectJson(await http.post("/auth/passkeys/register/verify", {
      challengeId: str(regOpts["challengeId"], "reg.challengeId"),
      name: "Test Key",
      credentialId: credIdB64,
      clientDataJson: regClientData.toString("base64url"),
      attestationObject: attObj.toString("base64url"),
    }, { token }), 201, "POST /auth/passkeys/register/verify");
    const passkeyId = str(createdKey["id"], "passkey.id");
    equal(arr(expectJson(await http.get("/auth/passkeys", { token }), 200, "GET /auth/passkeys")["items"], "passkeys").length, 1, "passkey count");
    equal(expectJson(await http.send("PATCH", `/auth/passkeys/${passkeyId}`, { token, json: { name: "Renamed Key" } }), 200, "PATCH passkey")["name"], "Renamed Key", "renamed passkey");

    const loginOpts = expectJson(await http.post("/auth/passkeys/login/options", { email: nextEmail }), 200, "POST /auth/passkeys/login/options");
    equal(loginOpts["allowCredentials"], [], "login options keep registered passkey IDs private");
    const loginClientData = Buffer.from(JSON.stringify({ type: "webauthn.get", challenge: str(loginOpts["challenge"], "login.challenge"), origin }));
    const signCountBuf = Buffer.alloc(4);
    signCountBuf.writeUInt32BE(1);
    const authDataGet = Buffer.concat([rpHash, Buffer.from([0x05]), signCountBuf]);
    const sigPayload = Buffer.concat([authDataGet, createHash("sha256").update(loginClientData).digest()]);
    const signature = cryptoSign("sha256", sigPayload, privateKey);
    const passkeyLogin = expectJson(await http.post("/auth/passkeys/login/verify", {
      challengeId: str(loginOpts["challengeId"], "login.challengeId"),
      credentialId: credIdB64,
      clientDataJson: loginClientData.toString("base64url"),
      authenticatorData: authDataGet.toString("base64url"),
      signature: signature.toString("base64url"),
    }), 200, "POST /auth/passkeys/login/verify");
    equal(field(passkeyLogin, "user.email", "passkey login"), nextEmail, "passkey login email");
    expectStatus(await http.post("/auth/passkeys/login/verify", {
      challengeId: str(loginOpts["challengeId"], "login.challengeId"),
      credentialId: credIdB64,
      clientDataJson: loginClientData.toString("base64url"),
      authenticatorData: authDataGet.toString("base64url"),
      signature: signature.toString("base64url"),
    }), 401, "replayed passkey challenge rejected");
    equal(expectJson(await http.delete(`/auth/passkeys/${passkeyId}`, { token }), 200, "DELETE passkey")["deleted"], true, "passkey deleted");

    for (const route of ["/login/code", "/login/magic"]) {
      const page = await http.get(route);
      expectStatus(page, 200, `GET ${route}`);
      equal(page.headers.get("x-frame-options"), "DENY", `${route} frame protection`);
      equal(page.headers.get("referrer-policy"), "same-origin", `${route} referrer policy`);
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

  await step("console API key dialogs: create shows the secret once, rotate stops the old secret, revoke stops the key", async () => {
    const { a } = await ctx.ensureProjects();
    const token = (await ctx.ensureSession()).token;
    const cookie = `ts_session=${token}`;
    const headers = { cookie, origin: http.baseUrl, "datastar-request": "true" };
    const post = (action: string, fields: ReadonlyArray<readonly [string, string]>) =>
      http.send("POST", `/app/_/keys/api-keys/${action}?projectId=${a.id}`, { headers, body: new URLSearchParams(fields.map(([k, v]): [string, string] => [k, v])).toString(), contentType: "application/x-www-form-urlencoded" });
    const page = await http.get(`/app/keys?projectId=${a.id}`, { headers: { cookie } });
    expectStatus(page, 200, "GET /app/keys");
    assertDialogContract(page.text, "keys-api-form", { kind: "form", size: "panel", busyLabel: "Creating API key…" });
    const chosen = [...page.text.matchAll(/<input type="checkbox"[^>]*name="scopes"[^>]*>/g)].map((match) => match[0]).filter((box) => / checked[ =>]/.test(box)).map((box) => /value="([^"]+)"/.exec(box)?.[1]);
    equal(chosen, ["db:read", "fn:read", "files:read", "live:subscribe", "metrics:read"], "a new API key starts with read permissions only");
    const oauth = await http.get(`/app/auth?projectId=${a.id}&section=oauth`, { headers: { cookie } });
    expectStatus(oauth, 200, "GET /app/auth oauth");
    assertDialogContract(oauth.text, "keys-oauth-form", { kind: "form", size: "panel", busyLabel: "Registering OAuth app…" });
    const reveal = (text: string, label: string): string => {
      ok(text.includes('id="ts-secret-reveal"') && text.includes('data-dialog-guard="always"'), `${label} opens the guarded secret reveal`);
      ok(text.includes("This API key is shown only once"), `${label} says the key is shown only once`);
      const secret = /data-secret="([^"]+)"/.exec(text)?.[1] ?? "";
      ok(secret.startsWith("ts_"), `${label} carries the secret for copying`);
      ok(!new RegExp(`<code[^>]*>${secret}</code>`).test(text), `${label} masks the secret until Show`);
      return secret;
    };
    const missing = await post("create", [["name", "console-dialog"], ["expiresInDays", "90"]]);
    ok(missing.text.includes("Choose at least one permission before creating the key.") && !missing.text.includes('id="ts-secret-reveal"'), `create without scopes is refused with a reason: ${missing.text.slice(0, 200)}`);
    const created = await post("create", [["name", "console-dialog"], ["expiresInDays", "90"], ["scopes", "db:read"], ["scopes", "db:write"], ["scopes", "db:admin"]]);
    expectStatus(created, 200, "console create key");
    const first = reveal(created.text, "create");
    ok(!/>Prefix</.test(created.text), "the new key dialog names no key prefix");
    expectStatus(await http.get(`/projects/${a.id}/databases`, { token: first }), 200, "the created key works");
    const listed = arr(expectJson(await http.get(`/projects/${a.id}/keys`, { token }), 200, "GET keys")["items"], "keys");
    const item = obj(listed.find(entry => obj(entry, "key item")["name"] === "console-dialog"), "console-dialog key");
    const id = str(item["id"], "console-dialog id");
    const prefix = str(item["prefix"], "the API still answers the key prefix");
    const keysPage = await http.get(`/app/keys?projectId=${a.id}`, { headers: { cookie } });
    ok(keysPage.text.includes("console-dialog") && !keysPage.text.includes(prefix), "the API keys page names the key and shows no prefix");
    expectJson(await http.post(`/projects/${a.id}/databases`, { name: "keyactor" }, { token: first }), 201, "the key creates a database");
    const audited = arr(expectJson(await http.get(`/projects/${a.id}/audit`, { token }), 200, "GET audit")["items"], "audit entries")
      .map((entry) => obj(entry, "audit entry")).find((entry) => entry["action"] === "database.created" && entry["actorId"] === id);
    equal(audited?.["actorLabel"], "console-dialog", "the audit log names the key that acted by its name");
    const auditPage = await http.get(`/app/audit?projectId=${a.id}`, { headers: { cookie } });
    ok(auditPage.text.includes("API key console-dialog") && !auditPage.text.includes(prefix), "the console audit log names the key and shows no prefix");
    expectJson(await http.delete(`/projects/${a.id}/databases/keyactor`, { token }), 200, "cleanup keyactor");
    const rotated = await post("rotate", [["keyId", id]]);
    expectStatus(rotated, 200, "console rotate key");
    const second = reveal(rotated.text, "rotate");
    ok(second !== first, "rotation issues a new secret");
    expectStatus(await http.get(`/projects/${a.id}/databases`, { token: first }), 401, "the old secret is refused after rotation");
    expectStatus(await http.get(`/projects/${a.id}/databases`, { token: second }), 200, "the new secret works");
    expectStatus(await post("revoke", [["keyId", id]]), 200, "console revoke key");
    expectStatus(await http.get(`/projects/${a.id}/databases`, { token: second }), 401, "a revoked key is refused");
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
