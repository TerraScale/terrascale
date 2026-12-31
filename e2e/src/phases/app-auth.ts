import { createHash, randomBytes, webcrypto } from "node:crypto";
import { createServer, request, type IncomingMessage } from "node:http";
import type { AddressInfo } from "node:net";
import { text } from "node:stream/consumers";
import { arr, equal, num, obj, ok, str, type JsonObject } from "../assert.ts";
import type { Context } from "../context.ts";
import { expectJson, expectStatus, type HttpClient } from "../http.ts";
import { deployWasmRelease } from "../wasm-fixtures.ts";

type Reply = { status: number; headers: IncomingMessage["headers"]; body: string };

const callback = "http://127.0.0.1:9/callback";
const password = "correct-horse-battery-staple";

const b64url = (bytes: Buffer): string => bytes.toString("base64url");

function hit(http: HttpClient, origin: URL, method: "GET" | "POST", route: string, headers: Record<string, string> = {}, body?: string): Promise<Reply> {
  return new Promise((resolve, reject) => {
    const all: Record<string, string> = { Host: origin.host, ...headers };
    if (body !== undefined) all["Content-Length"] = String(Buffer.byteLength(body));
    const req = request(http.baseUrl + route, { method, headers: all, signal: AbortSignal.timeout(15_000) }, async (res) => {
      try {
        resolve({ status: res.statusCode ?? 0, headers: res.headers, body: await text(res) });
      } catch (error) {
        reject(error);
      }
    });
    req.on("error", reject);
    req.end(body);
  });
}

const json = (reply: Reply, status: number, label: string): JsonObject => {
  equal(reply.status, status, `${label}: ${reply.body.slice(0, 300)}`);
  return obj(JSON.parse(reply.body), label);
};

const cookieOf = (reply: Reply): string => (reply.headers["set-cookie"] ?? []).map((value) => value.split(";")[0]).join("; ");

function claimsOf(token: string): { header: JsonObject; payload: JsonObject } {
  const [head, body] = token.split(".");
  return {
    header: obj(JSON.parse(Buffer.from(str(head, "jwt header"), "base64url").toString()), "jwt header"),
    payload: obj(JSON.parse(Buffer.from(str(body, "jwt payload"), "base64url").toString()), "jwt payload"),
  };
}

async function verifySignature(token: string, jwk: JsonObject): Promise<boolean> {
  const [head, body, sig] = token.split(".");
  const key = await webcrypto.subtle.importKey("jwk", { kty: "EC", crv: "P-256", x: str(jwk["x"], "x"), y: str(jwk["y"], "y") }, { name: "ECDSA", namedCurve: "P-256" }, false, ["verify"]);
  return webcrypto.subtle.verify({ name: "ECDSA", hash: "SHA-256" }, key, Buffer.from(str(sig, "sig"), "base64url"), Buffer.from(`${head}.${body}`));
}

class Directory {
  readonly http: HttpClient;
  readonly origin: URL;

  constructor(http: HttpClient, origin: URL) {
    this.http = http;
    this.origin = origin;
  }

  get issuer(): string {
    return `${this.origin.origin}/_auth`;
  }

  send(method: "GET" | "POST", route: string, headers: Record<string, string> = {}, body?: string): Promise<Reply> {
    return hit(this.http, this.origin, method, route, headers, body);
  }

  form(route: string, fields: Record<string, string>, headers: Record<string, string> = {}): Promise<Reply> {
    return this.send("POST", route, { "Content-Type": "application/x-www-form-urlencoded", ...headers }, new URLSearchParams(fields).toString());
  }

  async account(mode: "register" | "login", email: string, page?: string): Promise<{ cookie: string; location: string }> {
    const route = page === undefined ? `/_auth/${mode}` : `/_auth/${mode}?page=${encodeURIComponent(page)}`;
    const reply = await this.form(route, { email, password }, { Origin: this.origin.origin });
    ok(reply.status === 303, `app ${mode}: ${reply.status} ${reply.body.slice(0, 200)}`);
    return { cookie: cookieOf(reply), location: str(reply.headers["location"], `${mode} location`) };
  }
}

async function platformSignIn(app: Directory, projectId: string, token: string): Promise<void> {
  const http = app.http;
  const headers = { "x-forwarded-proto": "https" };
  const redirect = `https://${app.origin.host}/_auth/terrascale/callback`;
  const created = expectJson(await http.post(`/projects/${projectId}/oauth/clients`, { name: "Hosted sign-in", redirectUris: [redirect], scopes: "openid", isPublic: true }, { token }), 201, "register platform client");
  const client = str(obj(created["client"], "public client")["clientId"], "public client id");
  const start = await app.send("GET", `/_auth/terrascale?client_id=${client}&page=%2Finbox`, headers);
  equal(start.status, 302, "host begins TerraScale sign-in");
  const authorize = new URL(str(start.headers.location, "authorize URL"));
  equal(authorize.searchParams.get("redirect_uri"), redirect, "exact callback");
  const session = { headers: { cookie: `ts_session=${token}` }, redirect: "manual" as const };
  const consent = await http.get(authorize.pathname + authorize.search, session);
  equal(consent.status, 302, "platform offers consent");
  const path = str(consent.headers.get("location"), "consent URL");
  const page = await http.get(path, session);
  const csrf = /name="csrf_token" value="([^"]+)"/.exec(page.text)?.[1] ?? "";
  const requestId = new URL(path, http.baseUrl).searchParams.get("request") ?? "";
  const approval = await http.form("/oauth/authorize", { consent: requestId, csrf_token: csrf, decision: "approve" },
    { ...session, headers: { ...session.headers, origin: http.baseUrl, "sec-fetch-site": "same-origin" } });
  equal(approval.status, 302, "platform consent");
  const target = new URL(str(approval.headers.get("location"), "OAuth callback"));
  const callbackPath = target.pathname + target.search;
  equal((await app.send("GET", callbackPath, headers)).status, 401, "callback needs the initiating browser");
  const login = await app.send("GET", callbackPath, { ...headers, Cookie: cookieOf(start) });
  equal([login.status, login.headers.location], [303, "/inbox"], "return with native session");
  const signedIn = { ...headers, Cookie: cookieOf(login) };
  equal((await app.send("GET", "/_auth/logout", signedIn)).status, 200, "native logout recognizes TerraScale session");
}

async function logoutReceiver(): Promise<{ url: string; tokens: string[]; refused: number; close: () => Promise<void> }> {
  const state = { url: "", tokens: [] as string[], refused: 0, close: async () => undefined };
  const server = createServer(async (req, res) => {
    const body = new URLSearchParams(await text(req));
    const value = body.get("logout_token");
    if (state.refused === 0) {
      state.refused++;
      res.writeHead(503).end();
      return;
    }
    if (req.method === "POST" && req.headers["content-type"]?.startsWith("application/x-www-form-urlencoded") && value !== null) {
      state.tokens.push(value);
    }
    res.writeHead(200).end();
  });
  await new Promise<void>((resolve) => server.listen(0, "127.0.0.1", resolve));
  const { port } = server.address() as AddressInfo;
  state.url = `http://127.0.0.1:${port}/logout`;
  state.close = () => new Promise((resolve) => server.close(() => resolve(undefined)));
  return state;
}

type Flow = { verifier: string; nonce: string; state: string; query: URLSearchParams };

function flow(clientId: string, extra: Record<string, string> = {}): Flow {
  const verifier = b64url(randomBytes(48));
  const nonce = b64url(randomBytes(16));
  const state = b64url(randomBytes(16));
  const query = new URLSearchParams({
    client_id: clientId,
    redirect_uri: callback,
    response_type: "code",
    scope: "openid profile email",
    state,
    nonce,
    code_challenge: b64url(createHash("sha256").update(verifier).digest()),
    code_challenge_method: "S256",
    response_mode: "query",
    ...extra,
  });
  return { verifier, nonce, state, query };
}

export async function appAuthStep(ctx: Context, starter: Promise<PromiseSettledResult<Buffer>>): Promise<void> {
  const { http } = ctx;
  const { token } = await ctx.ensurePlatformOwner();
  const a = expectJson(await http.post("/projects", { name: "app_auth" }, { token }), 201, "create app auth project");
  const projectId = str(a["id"], "app auth project id");
  const result = await starter;
  if (result.status === "rejected") {
    throw result.reason;
  }
  const appNames = ["idp", "idp-other"] as const;
  const apps = appNames.map((name) => `/projects/${projectId}/apps/${name}`);
  try {
    const [one, two] = await Promise.all(appNames.map(async (appName) => {
      const deployed = await deployWasmRelease(http, token, projectId, appName, result.value, {
        abi: 2,
        name: appName,
        wire: "json",
        instances: "long-lived",
      });
      return new Directory(http, deployed.url);
    }));
    const idp = one!;
    const other = two!;
    await platformSignIn(other, projectId, token);
    const [app, otherApp] = apps as [string, string];
    equal((await idp.send("GET", "/_auth/.well-known/openid-configuration")).status, 404, "no discovery before a client is registered");
    equal(expectJson(await http.post(`${app}/auth/clients`, { name: "Noe", redirectUris: ["http://noe.example/callback"] }, { token }), 400, "plain http redirect")["code"], "invalid_app", "only loopback may use http");
    const created = expectJson(await http.post(`${app}/auth/clients`, { name: "Noe", redirectUris: [callback] }, { token }), 201, "create client");
    const client = obj(created["client"], "client");
    const clientId = str(client["id"], "client id");
    let secret = str(created["clientSecret"], "client secret");
    equal(client["issuer"], idp.issuer, "client reports its issuer");
    equal(client["scopes"], ["openid", "profile", "email"], "default scopes");
    const listed = arr(expectJson(await http.get(`${app}/auth/clients`, { token }), 200, "list clients")["items"], "clients");
    ok(listed.length === 1 && JSON.stringify(listed).indexOf(secret) < 0, "listing never reveals secrets");
    const consoleTab = await http.get(`/app/_/tabs/auth?projectId=${projectId}&section=app-sign-in`, { headers: { cookie: `ts_session=${token}`, "datastar-request": "true" } });
    expectStatus(consoleTab, 200, "console app sign-in section");
    ok(consoleTab.text.includes(`app-auth-client-idp-${clientId}`) && consoleTab.text.includes(idp.issuer) && !consoleTab.text.includes(secret), "console Auth lists the client and issuer without the secret");
    const otherClient = expectJson(await http.post(`${otherApp}/auth/clients`, { name: "Other", redirectUris: [callback] }, { token }), 201, "other app client");
    const otherId = str(obj(otherClient["client"], "other client")["id"], "other client id");
    const otherSecret = str(otherClient["clientSecret"], "other secret");

    const discovery = json(await idp.send("GET", "/_auth/.well-known/openid-configuration"), 200, "discovery");
    equal(discovery["issuer"], idp.issuer, "issuer is the app origin plus /_auth");
    equal(discovery["code_challenge_methods_supported"], ["S256"], "only S256");
    equal(discovery["id_token_signing_alg_values_supported"], ["ES256"], "ES256 tokens");
    ok(arr(discovery["prompt_values_supported"], "prompts").includes("login"), "prompt=login advertised");
    ok(arr(discovery["grant_types_supported"], "grant types").includes("refresh_token") && arr(discovery["scopes_supported"], "scopes").includes("offline_access"), "refresh tokens and offline_access are advertised");
    const jwks = arr(json(await idp.send("GET", "/_auth/jwks"), 200, "jwks")["keys"], "keys").map((key) => obj(key, "jwk"));
    const otherJwks = arr(json(await other.send("GET", "/_auth/jwks"), 200, "other jwks")["keys"], "keys").map((key) => obj(key, "jwk"));
    ok(jwks[0]?.["kid"] !== otherJwks[0]?.["kid"] && jwks[0]?.["x"] !== otherJwks[0]?.["x"], "each app signs with its own key");

    const email = `oidc-${randomBytes(4).toString("hex")}@example.com`;
    let session = (await idp.account("register", email)).cookie;
    const users = arr(expectJson(await http.get(`${app}/users`, { token }), 200, "list users")["items"], "users").map((item) => obj(item, "user"));
    equal(users.map((user) => user["email"]), [email], "directory lists the new user");
    const subject = str(users[0]?.["id"], "user id");
    equal(users[0]?.["emailVerified"], false, "unverified email");

    const authorize = async (f: Flow, cookie = session): Promise<Reply> =>
      idp.send("GET", `/_auth/authorize?${f.query}`, cookie.length === 0 ? {} : { Cookie: cookie });
    const redirected = (reply: Reply, label: string): URL => {
      equal(reply.status, 302, `${label}: ${reply.body.slice(0, 300)}`);
      return new URL(str(reply.headers["location"], `${label} location`), idp.origin);
    };
    const code = async (f: Flow, cookie = session): Promise<string> => {
      const back = redirected(await authorize(f, cookie), "authorize");
      equal(back.origin + back.pathname, callback, "redirects to the registered URI");
      equal([back.searchParams.get("state"), back.searchParams.get("iss")], [f.state, idp.issuer], "state and iss");
      return str(back.searchParams.get("code"), "code");
    };
    const basic = (id = clientId, value = secret) => ({ Authorization: `Basic ${Buffer.from(`${encodeURIComponent(id)}:${encodeURIComponent(value)}`).toString("base64")}` });
    const exchange = (f: Flow, value: string, headers: Record<string, string> = basic(), dir = idp) =>
      dir.form("/_auth/token", { grant_type: "authorization_code", code: value, redirect_uri: callback, code_verifier: f.verifier }, headers);
    const tokens = async (f: Flow, cookie = session): Promise<JsonObject> => json(await exchange(f, await code(f, cookie)), 200, "token exchange");
    const userinfo = (access: string, dir = idp) => dir.send("GET", "/_auth/userinfo", { Authorization: `Bearer ${access}` });

    const errorOf = async (f: Flow): Promise<string | null> => redirected(await authorize(f), "authorize error").searchParams.get("error");
    const noPkce = flow(clientId);
    noPkce.query.delete("code_challenge");
    noPkce.query.delete("code_challenge_method");
    equal(await errorOf(noPkce), "invalid_request", "PKCE is required");
    equal(await errorOf(flow(clientId, { code_challenge_method: "plain" })), "invalid_request", "plain PKCE is refused");
    equal(await errorOf(flow(clientId, { scope: "openid admin" })), "invalid_scope", "unknown scopes are refused");
    equal(await errorOf(flow(clientId, { response_mode: "fragment" })), "invalid_request", "only query responses");
    const mismatch = json(await authorize(flow(clientId, { redirect_uri: "http://127.0.0.1:9/other" })), 400, "redirect mismatch");
    equal(mismatch["code"], "invalid_client", "a mismatched redirect is never followed");
    equal(json(await authorize(flow(otherId)), 400, "client of another app")["code"], "invalid_client", "clients are scoped to their app");
    equal(redirected(await authorize(flow(clientId, { prompt: "none" }), ""), "prompt none").searchParams.get("error"), "login_required", "prompt=none without a session");
    const anonymous = redirected(await authorize(flow(clientId), ""), "anonymous authorize");
    equal(anonymous.pathname, "/_auth/login", "anonymous users go to the hosted sign-in page");

    const first = flow(clientId);
    const issuedAt = Math.floor(Date.now() / 1000);
    const firstCode = await code(first);
    equal(json(await exchange({ ...first, verifier: b64url(randomBytes(48)) }, firstCode), 400, "wrong verifier")["error"], "invalid_grant", "PKCE verifier must match");
    const granted = json(await exchange(first, firstCode), 200, "exchange");
    equal([granted["token_type"], granted["expires_in"], granted["scope"]], ["Bearer", 600, "openid profile email"], "token response");
    const idToken = str(granted["id_token"], "id token");
    const access = str(granted["access_token"], "access token");
    const { header, payload } = claimsOf(idToken);
    equal([header["alg"], header["kid"]], ["ES256", jwks[0]?.["kid"]], "id token header");
    ok(await verifySignature(idToken, jwks[0]!), "id token signature verifies against the app JWKS");
    ok(!(await verifySignature(idToken, otherJwks[0]!)), "another app's key never verifies it");
    equal([payload["iss"], payload["aud"], payload["sub"], payload["nonce"], payload["email"], payload["email_verified"]],
      [idp.issuer, clientId, subject, first.nonce, email, false], "id token claims");
    ok(num(payload["exp"], "exp") > issuedAt && num(payload["auth_time"], "auth_time") <= num(payload["iat"], "iat"), "id token lifetime and auth_time");
    equal(claimsOf(access).header["typ"], "at+jwt", "access tokens are typed");
    equal(json(await userinfo(access), 200, "userinfo"), { sub: subject, email, email_verified: false }, "userinfo claims");
    const introspect = (value: string, headers = basic()) => idp.form("/_auth/introspect", { token: value }, headers);
    equal(json(await introspect(access), 200, "introspect")["active"], true, "introspection sees the live token");
    equal(json(await introspect(access, basic(otherId, otherSecret)), 401, "foreign client introspection")["error"], "invalid_client", "clients of another app cannot introspect");
    equal(json(await exchange(first, firstCode), 400, "code replay")["error"], "invalid_grant", "codes are single use");
    equal((await userinfo(access)).status, 401, "replaying a code revokes its tokens");

    const second = await tokens(flow(clientId));
    const live = str(second["access_token"], "second access");
    equal((await userinfo(live, other)).status, 401, "app A tokens never work for app B");
    equal((await idp.send("GET", "/_auth/userinfo", { Authorization: `Bearer ${token}` })).status, 401, "console sessions are not app tokens");
    equal((await http.get("/oauth/userinfo", { token: live })).status, 401, "app tokens never work on the console issuer");
    equal((await http.get("/auth/me", { token: live })).status, 401, "app tokens never act as console sessions");
    equal(json(await idp.form("/_auth/revoke", { token: live, client_id: clientId, client_secret: secret }), 200, "revoke"), {}, "revocation succeeds");
    equal((await userinfo(live)).status, 401, "revoked tokens fail userinfo");
    equal(json(await introspect(live), 200, "introspect revoked")["active"], false, "revoked tokens are inactive");

    const fresh = async (extra: Record<string, string>): Promise<void> => {
      const f = flow(clientId, extra);
      const login = redirected(await authorize(f), `${JSON.stringify(extra)} with a session`);
      equal(login.pathname, "/_auth/login", "step-up asks for the password again");
      const page = str(login.searchParams.get("page"), "return page");
      const form = await idp.send("GET", `/_auth/login?page=${encodeURIComponent(page)}`, { Cookie: session });
      ok(str(form.headers["content-security-policy"], "login policy").includes("form-action 'self' http://127.0.0.1:9;"), "sign-in form may continue to the client");
      const before = Math.floor(Date.now() / 1000);
      const signedIn = await idp.account("login", email, page);
      session = signedIn.cookie;
      equal(signedIn.location.split("?")[0], "/_auth/authorize", "sign-in returns to authorize");
      const back = redirected(await idp.send("GET", signedIn.location, { Cookie: session }), "authorize after step-up");
      const issued = json(await exchange(f, str(back.searchParams.get("code"), "step-up code")), 200, "step-up exchange");
      ok(num(claimsOf(str(issued["id_token"], "step-up id token")).payload["auth_time"], "auth_time") >= before, "auth_time reflects the new sign-in");
    };
    await fresh({ prompt: "login" });
    await fresh({ max_age: "0" });
    const tampered = redirected(await authorize(flow(clientId, { prompt: "login", ts_login: String(issuedAt + 5), ts_sig: "AAAA" })), "forged marker");
    equal(tampered.pathname, "/_auth/login", "a forged freshness marker is ignored");

    const disabledToken = str((await tokens(flow(clientId)))["access_token"], "pre-disable access");
    const disabled = expectJson(await http.post(`${app}/users/${subject}/disable`, {}, { token }), 200, "disable user");
    equal([disabled["disabled"], disabled["activeSessions"]], [true, 0], "disabled user has no sessions");
    equal((await userinfo(disabledToken)).status, 401, "disabling a user revokes tokens");
    equal(redirected(await authorize(flow(clientId)), "disabled authorize").pathname, "/_auth/login", "disabled sessions are gone");
    const refused = await idp.form("/_auth/login", { email, password }, { Origin: idp.origin.origin });
    equal(refused.status, 401, "disabled users cannot sign in");
    ok(/<input id="auth-password"[^>]* autofocus[^>]* aria-describedby="auth-error"/.test(refused.body) && refused.body.includes('id="auth-error" role="alert"'), "a refused sign-in puts the focus on the password and names the reason");
    const sheet = async (label: string): Promise<string> => {
      const href = str(new RegExp(`href="(/${label}[^"]*\\.css)"`).exec(refused.body)?.[1], `${label} stylesheet`);
      const reply = await idp.send("GET", href);
      equal(reply.status, 200, `${label} is served on the app host`);
      return reply.body;
    };
    const [core, browserLight] = await Promise.all(["core-bundle", "browser-light"].map(sheet));
    const colors = (css: string, theme: string): string[] =>
      [...css.matchAll(new RegExp(`data-theme="?${theme}"?\\]\\s*(body\\[[^{]*?)?\\s*\\{([^}]*)\\}`, "g"))]
        .flatMap(([, accent, body]) => str(body, "colors").split(";").map((line) => line.trim()).filter((line) => line.length > 0).map((line) => `${accent ?? ""} ${line}`)).sort();
    ok(refused.body.includes('media="(prefers-color-scheme: light)"') && refused.body.includes('data-theme="system"'), "the sign-in page of an app without its own look follows the browser");
    equal(colors(str(browserLight, "browser colors"), "system"), colors(str(core, "core styles"), "light"), "the light look of the browser setting has the same colors as the light theme");
    expectJson(await http.post(`${app}/users/${subject}/enable`, {}, { token }), 200, "enable user");
    session = (await idp.account("login", email)).cookie;
    const afterEnable = str((await tokens(flow(clientId)))["access_token"], "post-enable access");
    equal((await userinfo(afterEnable)).status, 200, "re-enabled users sign in again");
    expectJson(await http.post(`${app}/users/${subject}/revoke-sessions`, {}, { token }), 200, "revoke sessions");
    equal((await userinfo(afterEnable)).status, 401, "revoking sessions revokes tokens");
    equal(expectJson(await http.get(`${app}/users/${subject}`, { token }), 200, "get user")["activeSessions"], 0, "no sessions remain");
    equal(expectJson(await http.get(`${otherApp}/users/${subject}`, { token }), 404, "user of another app")["code"], "app_user_not_found", "users are scoped to their app");

    session = (await idp.account("login", email)).cookie;
    const pending = flow(clientId);
    const pendingCode = await code(pending);
    const rotated = expectJson(await http.post(`${app}/auth/clients/${clientId}/rotate-secret`, {}, { token }), 200, "rotate secret");
    const previous = secret;
    secret = str(rotated["clientSecret"], "rotated secret");
    equal(json(await exchange(pending, pendingCode, basic(clientId, previous)), 401, "old secret")["error"], "invalid_client", "rotation without grace retires the old secret");
    json(await exchange(pending, pendingCode), 200, "new secret works");
    const graced = expectJson(await http.post(`${app}/auth/clients/${clientId}/rotate-secret`, { graceSeconds: 60 }, { token }), 200, "rotate with grace");
    ok(typeof obj(graced["client"], "graced client")["previousSecretExpiresAt"] === "string", "grace period is reported");
    const graceFlow = flow(clientId);
    json(await exchange(graceFlow, await code(graceFlow), basic(clientId, secret)), 200, "previous secret works during the grace period");
    secret = str(graced["clientSecret"], "graced secret");

    const refresh = (value: string, headers: Record<string, string> = basic(), extra: Record<string, string> = {}) =>
      idp.form("/_auth/token", { grant_type: "refresh_token", refresh_token: value, ...extra }, headers);
    const refreshed = async (value: string, label: string, headers: Record<string, string> = basic()): Promise<JsonObject> => json(await refresh(value, headers), 200, label);
    const failsRefresh = async (value: string, label: string, headers: Record<string, string> = basic()): Promise<void> =>
      equal(json(await refresh(value, headers), 400, label)["error"], "invalid_grant", label);
    const grantOf = async (extra: Record<string, string> = {}, id = clientId, value = secret, cookie = session): Promise<{ access: string; refresh: string; expiresIn: number }> => {
      const f = flow(id, extra);
      const issued = json(await exchange(f, await code(f, cookie), basic(id, value)), 200, "grant with refresh token");
      return { access: str(issued["access_token"], "access"), refresh: str(issued["refresh_token"], "refresh"), expiresIn: num(issued["refresh_token_expires_in"], "refresh expiry") };
    };

    equal(await errorOf(flow(clientId, { scope: "openid offline_access" })), "invalid_scope", "offline_access needs a client that allows it");
    const family = await grantOf();
    const turn = await refreshed(family.refresh, "rotate refresh token");
    const rotatedAccess = str(turn["access_token"], "refreshed access");
    ok(str(turn["refresh_token"], "rotated refresh") !== family.refresh && rotatedAccess !== family.access, "refresh rotates both tokens");
    equal(claimsOf(str(turn["id_token"], "refreshed id token")).payload["sub"], subject, "refreshed id token keeps the subject");
    equal(json(await userinfo(rotatedAccess), 200, "refreshed userinfo")["sub"], subject, "refreshed access tokens work");
    const narrowed = json(await refresh(str(turn["refresh_token"], "rotated refresh"), basic(), { scope: "openid" }), 200, "narrow scope");
    equal(narrowed["scope"], "openid", "refresh can narrow the scope");
    const latest = str(narrowed["refresh_token"], "latest refresh");
    equal(json(await refresh(latest, basic(), { scope: "openid admin" }), 400, "widen scope")["error"], "invalid_scope", "refresh cannot widen the scope");
    await failsRefresh(family.refresh, "reusing a rotated refresh token fails");
    await failsRefresh(latest, "reuse revokes the whole token family");
    equal((await userinfo(str(narrowed["access_token"], "narrowed access"))).status, 401, "reuse revokes the family's access tokens");

    equal(expectJson(await http.post(`${app}/auth/clients`, { name: "Short", redirectUris: [callback], refreshTokenLifetimeSeconds: 0 }, { token }), 400, "lifetime bounds")["code"], "invalid_app", "refresh lifetimes are bounded");
    const offlineCreated = expectJson(await http.post(`${app}/auth/clients`, {
      name: "Offline", redirectUris: [callback], scopes: ["openid", "email", "offline_access"], refreshTokenLifetimeSeconds: 86400, refreshTokenIdleSeconds: 3600,
    }, { token }), 201, "offline client");
    const offlineClient = obj(offlineCreated["client"], "offline client");
    equal([offlineClient["refreshTokenLifetimeSeconds"], offlineClient["refreshTokenIdleSeconds"]], [86400, 3600], "refresh lifetimes are stored");
    const offlineId = str(offlineClient["id"], "offline client id");
    const offlineSecret = str(offlineCreated["clientSecret"], "offline secret");
    const offlineAuth = basic(offlineId, offlineSecret);
    const offlineScope = { scope: "openid email offline_access" };

    const stolen = await grantOf();
    await failsRefresh(stolen.refresh, "another client cannot use a refresh token", offlineAuth);
    await failsRefresh(stolen.refresh, "presenting it to another client revokes the family");

    expectJson(await http.send("PATCH", `${app}/auth/clients/${clientId}`, { json: { refreshTokenIdleSeconds: 2592000 }, token }), 200, "long idle window");
    const online = await grantOf();
    ok(online.expiresIn <= 604800 && online.expiresIn > 604800 - 3600, `session-bound refresh expiry is capped at the hosted session's end: ${online.expiresIn}`);
    const offline = await grantOf(offlineScope, offlineId, offlineSecret);
    equal(offline.expiresIn, 3600, "refresh expiry reports the idle timeout");
    for (let index = 0; index < 5; index++) {
      session = (await idp.account("login", email)).cookie;
    }
    await failsRefresh(online.refresh, "session-bound refresh tokens end with the hosted session");
    let kept = str((await refreshed(offline.refresh, "offline_access outlives the hosted session", offlineAuth))["refresh_token"], "kept refresh");

    const loggedOut = await grantOf(offlineScope, offlineId, offlineSecret);
    const logout = await idp.form("/_auth/logout", {}, { Cookie: session, Origin: idp.origin.origin });
    ok(logout.status === 303 || logout.status === 302, `logout: ${logout.status}`);
    await failsRefresh(loggedOut.refresh, "logout ends refresh tokens from that session", offlineAuth);
    kept = str((await refreshed(kept, "logout leaves other sessions alone", offlineAuth))["refresh_token"], "kept refresh");
    session = (await idp.account("login", email)).cookie;

    const byRefresh = await grantOf(offlineScope, offlineId, offlineSecret);
    equal(json(await idp.form("/_auth/revoke", { token: byRefresh.refresh, token_type_hint: "refresh_token" }, offlineAuth), 200, "revoke refresh"), {}, "refresh tokens can be revoked");
    await failsRefresh(byRefresh.refresh, "a revoked refresh token fails", offlineAuth);
    equal((await userinfo(byRefresh.access)).status, 401, "revoking the refresh token revokes its access tokens");
    const byAccess = await grantOf(offlineScope, offlineId, offlineSecret);
    json(await idp.form("/_auth/revoke", { token: byAccess.access }, offlineAuth), 200, "revoke access");
    await failsRefresh(byAccess.refresh, "revoking an access token ends its refresh token", offlineAuth);

    const beforeDisable = await grantOf(offlineScope, offlineId, offlineSecret);
    expectJson(await http.post(`${app}/users/${subject}/disable`, {}, { token }), 200, "disable for refresh");
    await failsRefresh(beforeDisable.refresh, "disabling the user ends refresh tokens", offlineAuth);
    await failsRefresh(kept, "disabling the user ends offline refresh tokens from every session", offlineAuth);
    expectJson(await http.post(`${app}/users/${subject}/enable`, {}, { token }), 200, "enable for refresh");
    session = (await idp.account("login", email)).cookie;
    const beforeRevoke = await grantOf(offlineScope, offlineId, offlineSecret);
    expectJson(await http.post(`${app}/users/${subject}/revoke-sessions`, {}, { token }), 200, "revoke sessions for refresh");
    await failsRefresh(beforeRevoke.refresh, "revoking sessions ends refresh tokens", offlineAuth);
    session = (await idp.account("login", email)).cookie;
    const beforeDelete = await grantOf(offlineScope, offlineId, offlineSecret);
    expectStatus(await http.delete(`${app}/auth/clients/${offlineId}`, { token }), 200, "delete offline client");
    equal(json(await refresh(beforeDelete.refresh, offlineAuth), 401, "refresh after client deletion")["error"], "invalid_client", "deleting the client ends its refresh tokens");

    const refreshExpiry = async (): Promise<void> => {
      const { cookie } = await idp.account("register", `expiring-${randomBytes(4).toString("hex")}@example.com`);
      const expiring = expectJson(await http.post(`${app}/auth/clients`, { name: "Expiring", redirectUris: [callback], refreshTokenLifetimeSeconds: 8, refreshTokenIdleSeconds: 4 }, { token }), 201, "short-lived client");
      const expiringId = str(obj(expiring["client"], "expiring client")["id"], "expiring client id");
      const expiringSecret = str(expiring["clientSecret"], "expiring secret");
      const expiringAuth = basic(expiringId, expiringSecret);
      const insideWindows = async (): Promise<boolean> => {
        const idleGrant = await grantOf({}, expiringId, expiringSecret, cookie);
        const issuing = Date.now();
        let capped = (await grantOf({}, expiringId, expiringSecret, cookie)).refresh;
        let renewing = issuing;
        const started = Date.now();
        const at = (ms: number) => new Promise((resolve) => setTimeout(resolve, Math.max(0, started + ms - Date.now())));
        const keepAlive = async (label: string): Promise<JsonObject | undefined> => {
          const sent = Date.now();
          const reply = await refresh(capped, expiringAuth);
          const answered = Date.now();
          if (reply.status === 400 && (answered - issuing >= 7000 || answered - renewing >= 3000)) return undefined;
          const turned = json(reply, 200, label);
          renewing = sent;
          capped = str(turned["refresh_token"], "capped refresh");
          return turned;
        };
        await at(2000);
        if ((await keepAlive("refresh inside the idle window")) === undefined) return false;
        await at(4000);
        if ((await keepAlive("refresh again inside the idle window")) === undefined) return false;
        await at(5200);
        await failsRefresh(idleGrant.refresh, "refresh tokens end after the idle window", expiringAuth);
        await at(6000);
        const last = await keepAlive("refresh near the absolute cap");
        if (last === undefined) return false;
        ok(num(last["refresh_token_expires_in"], "capped expiry") <= 2, "refresh expiry shrinks to the absolute cap");
        await at(8600);
        await failsRefresh(capped, "refresh tokens end at the absolute cap even when used", expiringAuth);
        return true;
      };
      for (let attempt = 1; !(await insideWindows()); attempt++) {
        ok(attempt < 5, "a refresh inside the idle and absolute windows is accepted in one of five attempts");
      }
      expectStatus(await http.delete(`${app}/auth/clients/${expiringId}`, { token }), 200, "delete short-lived client");
    };
    const expiry = refreshExpiry();
    expiry.catch(() => undefined);

    const keyOf = async (scopes: string[]): Promise<string> =>
      str(expectJson(await http.post(`/projects/${projectId}/keys`, { name: `idp-${scopes.join("-").replaceAll(":", "_")}`, scopes }, { token }), 201, `create ${scopes.join(" ")} key`)["secret"], "key secret");
    const usersWriter = await keyOf(["auth:users:write"]);
    const usersReader = await keyOf(["auth:users:read"]);
    const clientManager = await keyOf(["auth:clients:manage"]);
    const deployer = await keyOf(["fn:deploy"]);
    const denied = async (status: number, label: string, reply: Promise<{ status: number; text: string }>): Promise<void> =>
      equal((await reply).status, status, label);
    expectJson(await http.get(`${app}/users`, { token: usersWriter }), 200, "users:write lists users");
    expectJson(await http.post(`${app}/users/${subject}/revoke-sessions`, {}, { token: usersWriter }), 200, "users:write revokes sessions");
    expectJson(await http.post(`${app}/users/${subject}/disable`, {}, { token: usersWriter }), 200, "users:write disables");
    expectJson(await http.post(`${app}/users/${subject}/enable`, {}, { token: usersWriter }), 200, "users:write enables");
    await denied(403, "users:write cannot deploy", http.post(`${app}/releases`, { manifest: { abi: 2, name: "idp" }, module: "0".repeat(64) }, { token: usersWriter }));
    await denied(403, "users:write cannot manage clients", http.get(`${app}/auth/clients`, { token: usersWriter }));
    await denied(403, "users:write cannot create clients", http.post(`${app}/auth/clients`, { name: "Sneaky", redirectUris: [callback] }, { token: usersWriter }));
    expectJson(await http.get(`${app}/users/${subject}`, { token: usersReader }), 200, "users:read reads a user");
    await denied(403, "users:read cannot disable", http.post(`${app}/users/${subject}/disable`, {}, { token: usersReader }));
    expectJson(await http.get(`${app}/auth/clients`, { token: clientManager }), 200, "clients:manage lists clients");
    await denied(403, "clients:manage cannot read users", http.get(`${app}/users`, { token: clientManager }));
    await denied(403, "clients:manage cannot deploy", http.post(`${app}/releases`, { manifest: { abi: 2, name: "idp" }, module: "0".repeat(64) }, { token: clientManager }));
    expectJson(await http.get(`${app}/users`, { token: deployer }), 200, "fn:deploy keeps user access");
    expectJson(await http.get(`${app}/auth/clients`, { token: deployer }), 200, "fn:deploy keeps client access");

    ok(discovery["backchannel_logout_supported"] === true && discovery["backchannel_logout_session_supported"] === true && arr(discovery["claims_supported"], "claims").includes("sid"), "back-channel logout and sid are advertised");
    const receiver = await logoutReceiver();
    try {
      equal(expectJson(await http.send("PATCH", `${app}/auth/clients/${clientId}`, { json: { backchannelLogoutUri: "http://noe.example/logout" }, token }), 400, "plain http logout uri")["code"], "invalid_app", "logout URIs follow the redirect rules");
      equal(expectJson(await http.send("PATCH", `${app}/auth/clients/${clientId}`, { json: { backchannelLogoutUri: receiver.url }, token }), 200, "register logout uri")["backchannelLogoutUri"], receiver.url, "client stores the back-channel logout URI");
      const sidOf = async (): Promise<string> => {
        const issued = await tokens(flow(clientId));
        const sid = str(claimsOf(str(issued["id_token"], "id token")).payload["sid"], "sid");
        equal(claimsOf(str(issued["access_token"], "access")).payload["sid"], sid, "access tokens carry the same sid");
        equal(json(await introspect(str(issued["access_token"], "access")), 200, "introspect sid")["sid"], sid, "introspection reports the sid");
        return sid;
      };
      const loggedOutWith = async (sid: string, label: string): Promise<void> => {
        const deadline = Date.now() + 20_000;
        let found: string | undefined;
        while (found === undefined && Date.now() < deadline) {
          found = receiver.tokens.find((value) => claimsOf(value).payload["sid"] === sid);
          if (found === undefined) await new Promise((resolve) => setTimeout(resolve, 100));
        }
        const value = str(found, `${label}: logout token for the session`);
        const { header: head, payload: claims } = claimsOf(value);
        equal([head["alg"], head["typ"], head["kid"]], ["ES256", "logout+jwt", jwks[0]?.["kid"]], `${label}: logout token header`);
        ok(await verifySignature(value, jwks[0]!), `${label}: logout token verifies against the app JWKS`);
        equal([claims["iss"], claims["aud"], claims["sub"], claims["sid"], claims["nonce"]], [idp.issuer, clientId, subject, sid, undefined], `${label}: logout token claims`);
        ok(obj(claims["events"], "events")["http://schemas.openid.net/event/backchannel-logout"] !== undefined && num(claims["exp"], "exp") > num(claims["iat"], "iat"), `${label}: logout event`);
      };
      const status = async (sid: string): Promise<JsonObject> => expectJson(await http.get(`${app}/users/${subject}/sessions/${sid}`, { token: usersReader }), 200, "session status");

      session = (await idp.account("login", email)).cookie;
      const signedOut = await sidOf();
      const sessions = arr(expectJson(await http.get(`${app}/users/${subject}/sessions`, { token: usersReader }), 200, "list sessions")["items"], "sessions").map((item) => obj(item, "session"));
      ok(sessions.some((item) => item["sid"] === signedOut && item["active"] === true), "users:read lists live sessions by sid");
      equal((await status(signedOut))["active"], true, "session lookup sees the live session");
      await denied(403, "clients:manage cannot read sessions", http.get(`${app}/users/${subject}/sessions`, { token: clientManager }));
      const out = await idp.form("/_auth/logout", {}, { Cookie: session, Origin: idp.origin.origin });
      ok(out.status === 303 || out.status === 302, `logout: ${out.status}`);
      await loggedOutWith(signedOut, "logout");
      ok(receiver.refused === 1, "a refused delivery is retried from the durable outbox");
      equal((await status(signedOut))["active"], false, "session lookup reports a logged-out sid as inactive");
      equal(expectJson(await http.get(`${app}/users/${subject}/sessions/not-a-sid`, { token: usersReader }), 400, "malformed sid")["code"], "invalid_app", "malformed sids are refused");

      session = (await idp.account("login", email)).cookie;
      const revokedSid = await sidOf();
      expectJson(await http.post(`${app}/users/${subject}/revoke-sessions`, {}, { token: usersWriter }), 200, "revoke sessions for logout");
      await loggedOutWith(revokedSid, "revoke-sessions");
      equal((await status(revokedSid))["active"], false, "revoked sessions are inactive");

      session = (await idp.account("login", email)).cookie;
      const prunedSid = await sidOf();
      for (let index = 0; index < 5; index++) {
        session = (await idp.account("login", email)).cookie;
      }
      await loggedOutWith(prunedSid, "pruned by newer sign-ins");
      equal((await status(prunedSid))["active"], false, "pruned sessions are inactive");

      session = (await idp.account("login", email)).cookie;
      const disabledSid = await sidOf();
      expectJson(await http.post(`${app}/users/${subject}/disable`, {}, { token: usersWriter }), 200, "disable for logout");
      await loggedOutWith(disabledSid, "disable");
      expectJson(await http.post(`${app}/users/${subject}/enable`, {}, { token: usersWriter }), 200, "enable after logout");
    } finally {
      await receiver.close();
    }

    await expiry;

    const keyIds = (keys: JsonObject[]): string[] => keys.map((item) => str(item["kid"], "kid"));
    const signing = obj(expectJson(await http.get(`${app}/auth/keys`, { token: clientManager }), 200, "list signing keys"), "signing keys");
    const ring = arr(signing["items"], "key items").map((item) => obj(item, "key"));
    equal(ring.map((item) => item["status"]), ["current", "next"], "a fresh issuer has a current and a next key");
    equal(keyIds(ring), keyIds(jwks), "JWKS publishes the next key before it signs anything");
    equal(keyIds(ring)[0], header["kid"], "tokens are signed with the current key");
    await denied(403, "users:write cannot list signing keys", http.get(`${app}/auth/keys`, { token: usersWriter }));
    await denied(403, "users:write cannot rotate signing keys", http.post(`${app}/auth/keys/rotate`, {}, { token: usersWriter }));
    session = (await idp.account("login", email)).cookie;
    const beforeRotation = await tokens(flow(clientId));
    const oldAccess = str(beforeRotation["access_token"], "pre-rotation access");
    const oldIdToken = str(beforeRotation["id_token"], "pre-rotation id token");
    const turned = obj(expectJson(await http.post(`${app}/auth/keys/rotate`, {}, { token: clientManager }), 200, "rotate signing key"), "rotated keys");
    const after = arr(turned["items"], "rotated items").map((item) => obj(item, "key"));
    equal(after.map((item) => item["status"]), ["current", "next", "previous"], "rotation keeps the previous key published");
    const [oldCurrent, oldNext] = keyIds(ring);
    const [newCurrent, newNext, previousKid] = keyIds(after);
    ok(newCurrent === oldNext && previousKid === oldCurrent && newNext !== oldCurrent && newNext !== oldNext, "the published next key becomes current and a new next key appears");
    ok(typeof after[2]?.["retiresAt"] === "string", "the previous key reports when it leaves JWKS");
    const rotatedJwks = arr(json(await idp.send("GET", "/_auth/jwks"), 200, "jwks after rotation")["keys"], "keys").map((key) => obj(key, "jwk"));
    equal(keyIds(rotatedJwks), keyIds(after), "JWKS serves current, next and previous keys");
    ok(await verifySignature(oldIdToken, rotatedJwks.find((key) => key["kid"] === oldCurrent)!), "tokens signed before the rotation still verify against JWKS");
    equal((await userinfo(oldAccess)).status, 200, "access tokens signed with the previous key keep working");
    const afterRotation = await tokens(flow(clientId));
    const newIdToken = str(afterRotation["id_token"], "post-rotation id token");
    equal(claimsOf(newIdToken).header["kid"], newCurrent, "new tokens use the new current key");
    ok(await verifySignature(newIdToken, rotatedJwks[0]!), "new tokens verify against the new current key");
    equal((await userinfo(str(afterRotation["access_token"], "post-rotation access"))).status, 200, "new access tokens work");
    equal(expectJson(await http.post(`${app}/auth/keys/rotate`, {}, { token: deployer }), 409, "rotate again")["code"], "auth_key_rotation_too_soon", "rotations are at least ten minutes apart");
    const retired = arr(obj(expectJson(await http.post(`${app}/auth/keys/rotate`, { retirePrevious: true }, { token: clientManager }), 200, "emergency rotation"), "retired")["items"], "retired items").map((item) => obj(item, "key"));
    equal(retired.map((item) => item["status"]), ["current", "next"], "an emergency rotation drops the previous key at once");
    equal(keyIds(arr(json(await idp.send("GET", "/_auth/jwks"), 200, "jwks after emergency rotation")["keys"], "keys").map((key) => obj(key, "jwk"))), keyIds(retired), "JWKS stops publishing the retired key");
    equal((await userinfo(str(afterRotation["access_token"], "post-rotation access"))).status, 401, "tokens signed with a retired key stop working");
    equal(claimsOf(str((await tokens(flow(clientId)))["id_token"], "post-emergency id token")).header["kid"], keyIds(retired)[0], "new tokens use the promoted key");
    equal(keyIds(arr(json(await other.send("GET", "/_auth/jwks"), 200, "other jwks after rotation")["keys"], "keys").map((key) => obj(key, "jwk")))[0], otherJwks[0]?.["kid"], "rotating one app leaves other apps alone");

    expectStatus(await http.delete(`${app}/auth/clients/${clientId}`, { token }), 200, "delete client");
    equal((await idp.send("GET", "/_auth/.well-known/openid-configuration")).status, 404, "deleting the last client turns the issuer off");
  } finally {
    for (const app of apps) {
      await http.delete(app, { token }).catch(() => undefined);
    }
  }
}
