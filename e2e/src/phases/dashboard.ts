import { createHash, randomBytes, randomUUID } from "node:crypto";
import { arr, equal, obj, ok, str } from "../assert.ts";
import type { Context } from "../context.ts";
import { expectJson, expectStatus, type HttpResponse } from "../http.ts";
import type { Step } from "../runner.ts";
import { SseStream } from "../sse.ts";

const staticAssets = [
  ["/app.css", "text/css"],
  ["/site.css", "text/css"],
  ["/console.css", "text/css"],
  ["/components.css", "text/css"],
  ["/datastar.js", "javascript"],
  ["/assets/logo.svg", "image/svg+xml"],
] as const;

const sessionFrom = (res: HttpResponse): string => {
  const cookies = res.headers.getSetCookie();
  const session = cookies.map((c) => /^ts_session=([^;]+)/.exec(c)?.[1]).find((v) => v !== undefined);
  return str(session, `ts_session cookie in [${cookies.join(" | ")}]`);
};

const codeAfter = (html: string, label: string): string => {
  const match = new RegExp(`${label}</span>\\s*<code class="mono"[^>]*>([^<]+)</code>`).exec(html);
  return str(match?.[1], `revealed ${label}`);
};

const hiddenValue = (html: string, name: string): string => {
  const match = new RegExp(`<input type="hidden" name="${name}" value="([^"]*)"`).exec(html);
  return str(match?.[1], `hidden input ${name}`);
};

const datastarHtml = (text: string): string =>
  text
    .split(/\r?\n/)
    .map((line) => /^data: elements (.*)$/.exec(line)?.[1])
    .filter((line): line is string => line !== undefined)
    .join("\n");

const decodeEntities = (html: string): string =>
  html.replace(/&#x([0-9a-f]+);/gi, (_, hex: string) => String.fromCodePoint(Number.parseInt(hex, 16))).replace(/&amp;/g, "&");

export async function dashboardPhase(ctx: Context, step: Step): Promise<void> {
  const { http } = ctx;
  const origin = http.baseUrl;
  const email = `console-${randomUUID().slice(0, 8)}@example.com`;
  let session = "";
  let projectId = "";
  const cookie = (): Record<string, string> => ({ cookie: `ts_session=${session}` });
  const browser = (): Record<string, string> => ({ ...cookie(), origin });

  for (const [asset, type] of staticAssets) {
    await step(`GET ${asset} serves a wwwroot static asset`, async () => {
      const res = await http.get(asset);
      expectStatus(res, 200, `GET ${asset}`);
      ok((res.headers.get("content-type") ?? "").includes(type), `${asset} content-type must include ${type}, got ${res.headers.get("content-type")}`);
      ok(res.text.length > 0, `${asset} must not be empty`);
    });
  }

  await step("POST /login with a foreign Origin is rejected (403 login CSRF)", async () => {
    const res = await http.form("/login", { email: "victim@example.com", password: "irrelevant-password" }, {
      headers: { origin: "https://evil.example" },
      redirect: "manual",
    });
    expectStatus(res, 403, "POST /login evil Origin");
  });

  await step("POST /register signs up through the console and sets the session cookie", async () => {
    const res = await http.form("/register", { name: "Console Runner", email, password: "console-horse-battery-staple" }, {
      headers: { origin },
      redirect: "manual",
    });
    expectStatus(res, 303, "POST /register");
    equal(res.headers.get("location"), "/app", "register redirect");
    session = sessionFrom(res);
  });

  await step("GET /login?next=/%09/evil.com redirects a signed-in user to /app, never off-site", async () => {
    const res = await http.get("/login?next=/%09/evil.com", { headers: cookie(), redirect: "manual" });
    ok(res.status === 302 || res.status === 303, `GET /login with session must redirect, got ${res.status}`);
    equal(res.headers.get("location"), "/app", "login next redirect");
    const anonymous = await http.get("/login?next=/%09/evil.com");
    expectStatus(anonymous, 200, "anonymous GET /login");
    ok(!anonymous.text.includes("evil.com"), "anonymous login page must not echo the hostile next target");
  });

  await step("GET /app renders the console shell for the session", async () => {
    const res = await http.get("/app", { headers: cookie() });
    expectStatus(res, 200, "GET /app");
    ok(res.text.includes("/datastar.js"), "console shell must load datastar.js");
    ok(!res.text.includes("Sign in to TerraScale"), "console shell must not render the sign-in form");
  });

  await step("POST /app/_/projects/create creates a project through the SDK", async () => {
    const res = await http.form("/app/_/projects/create", { name: "console_demo" }, { headers: browser() });
    expectStatus(res, 200, "POST projects/create");
    ok(res.text.includes("datastar-patch-elements"), "projects/create must stream Datastar patches");
    const listed = arr(expectJson(await http.get("/projects", { token: session }), 200, "GET /projects")["items"] ?? [], "projects");
    const project = listed.map((p, i) => obj(p, `projects[${i}]`)).find((p) => p["name"] === "console_demo");
    projectId = str(project?.["id"], "console_demo project id");
  });

  await step("POST /app/_/projects/seed-starter seeds schema-full, hybrid + Ref and schemaless collections via the SDK", async () => {
    const res = await http.form(`/app/_/projects/seed-starter?projectId=${projectId}`, { target: projectId }, { headers: browser() });
    expectStatus(res, 200, "POST seed-starter");
    ok(res.text.includes("Starter demo seeded"), `seed-starter must report success: ${res.text.slice(0, 400)}`);
    const base = `/projects/${projectId}/databases/starter/collections`;
    const customers = expectJson(await http.get(`${base}/customers`, { token: session }), 200, "GET customers");
    equal(customers["mode"], "Schema", "customers.mode");
    const orders = expectJson(await http.get(`${base}/orders`, { token: session }), 200, "GET orders");
    equal(orders["mode"], "Hybrid", "orders.mode");
    const refs = arr(orders["fields"], "orders.fields").map((f, i) => obj(f, `orders.fields[${i}]`)).filter((f) => f["type"] === "Ref");
    equal(refs.map((f) => [f["name"], f["refCollection"]]), [["customer_id", "customers"]], "orders Ref field");
    const relations = arr(orders["relations"], "orders.relations").map((r, i) => obj(r, `orders.relations[${i}]`)["name"]);
    ok(relations.includes("customer"), `orders must expose the customer relation, got ${relations.join(", ")}`);
    const events = expectJson(await http.get(`${base}/events`, { token: session }), 200, "GET events");
    equal(events["mode"], "Schemaless", "events.mode");
  });

  await step("GET /app/_/tabs/explorer with include=customer renders related customer data", async () => {
    const res = await http.get(`/app/_/tabs/explorer?projectId=${projectId}&db=starter&col=orders&include=customer`, { headers: cookie() });
    expectStatus(res, 200, "GET tabs/explorer");
    const text = decodeEntities(datastarHtml(res.text));
    ok(text.includes("SO-1001"), "explorer must list order SO-1001");
    ok(text.includes("Ada Lovelace") && text.includes("ada@starter.terrascale.dev"), "explorer must include the related customer data");
  });

  await step("POST /app/_/keys/oauth/create reveals ts_cs_ uncached and it completes a real OAuth code flow", async () => {
    const redirectUri = "https://console-e2e.example/callback";
    const res = await http.form(`/app/_/keys/oauth/create?projectId=${projectId}`, {
      name: "Console E2E App",
      redirectUris: redirectUri,
      clientType: "confidential",
      scopes: "openid",
    }, { headers: browser() });
    expectStatus(res, 200, "POST keys/oauth/create");
    equal(res.headers.get("cache-control"), "no-cache, no-store", "oauth create Cache-Control");
    const html = decodeEntities(datastarHtml(res.text));
    const secret = codeAfter(html, "Client secret");
    ok(secret.startsWith("ts_cs_"), `client secret must start with ts_cs_, got ${secret.slice(0, 8)}`);
    const clientId = codeAfter(html, "Client ID");
    const verifier = randomBytes(32).toString("base64url");
    const challenge = createHash("sha256").update(verifier).digest("base64url");
    const authorize = `/oauth/authorize?${new URLSearchParams({
      client_id: clientId,
      redirect_uri: redirectUri,
      response_type: "code",
      scope: "openid",
      state: "console-state",
      code_challenge: challenge,
      code_challenge_method: "S256",
    }).toString()}`;
    const started = await http.get(authorize, { headers: cookie(), redirect: "manual" });
    expectStatus(started, 302, "GET /oauth/authorize");
    const consentUrl = str(started.headers.get("location"), "authorize location");
    ok(consentUrl.startsWith("/oauth/consent?request="), `authorize must redirect to consent, got ${consentUrl}`);
    const page = await http.get(consentUrl, { headers: cookie() });
    expectStatus(page, 200, "GET /oauth/consent");
    const approved = await http.form("/oauth/consent", {
      request: hiddenValue(page.text, "request"),
      csrf_token: hiddenValue(page.text, "csrf_token"),
      decision: "approve",
    }, { headers: browser(), redirect: "manual" });
    expectStatus(approved, 302, "POST /oauth/consent");
    const code = str(new URL(str(approved.headers.get("location"), "consent location")).searchParams.get("code"), "authorization code");
    const token = await http.form("/oauth/token", {
      grant_type: "authorization_code",
      code,
      redirect_uri: redirectUri,
      code_verifier: verifier,
      client_id: clientId,
      client_secret: secret,
    });
    const issued = expectJson(token, 200, "POST /oauth/token with the revealed secret");
    str(issued["access_token"], "access_token");
  });

  await step("GET /app/_/tabs/billing shows the $0, $29/mo and $99/mo plans", async () => {
    const res = await http.get(`/app/_/tabs/billing?projectId=${projectId}`, { headers: cookie() });
    expectStatus(res, 200, "GET tabs/billing");
    for (const price of ["$0", "$29/mo", "$99/mo"]) {
      ok(res.text.includes(price), `billing tab must show ${price}`);
    }
  });

  await step("GET /app/_/tabs/analytics renders an SVG chart", async () => {
    const res = await http.get(`/app/_/tabs/analytics?projectId=${projectId}`, { headers: cookie() });
    expectStatus(res, 200, "GET tabs/analytics");
    ok(res.text.includes("<svg"), "analytics tab must render <svg");
  });

  await step("GET /app/_/tabs/webhooks and /app/_/tabs/health render, health links /api/docs with no dead /docs", async () => {
    const hooks = await http.get(`/app/_/tabs/webhooks?projectId=${projectId}`, { headers: cookie() });
    expectStatus(hooks, 200, "GET tabs/webhooks");
    ok(hooks.text.includes("datastar-patch-elements"), "webhooks tab must stream Datastar patches");
    const health = await http.get(`/app/_/tabs/health?projectId=${projectId}`, { headers: cookie() });
    expectStatus(health, 200, "GET tabs/health");
    ok(health.text.includes("/api/docs"), "health tab must link /api/docs");
    ok(!/["'(]\/docs\b/.test(health.text), "health tab must not link the dead /docs route");
    expectStatus(await http.get("/api/docs"), 200, "GET /api/docs");
  });

  await step("SSE /app/_/stream/projects emits datastar-patch-elements with Cache-Control no-cache, no-store", async () => {
    const stream = await SseStream.open(`${http.baseUrl}/app/_/stream/projects?projectId=${projectId}`, cookie());
    try {
      equal(stream.status, 200, `stream/projects status (${stream.failure ?? ""})`);
      equal(stream.headers.get("cache-control"), "no-cache, no-store", "stream Cache-Control");
      await stream.until(() => stream.events.some((e) => e.event === "datastar-patch-elements"), 10_000, "datastar-patch-elements");
    } finally {
      stream.close();
    }
  });
}
