import { createHash, randomBytes, randomUUID } from "node:crypto";
import { equal, obj, ok, str } from "../assert.ts";
import type { Context } from "../context.ts";
import { expectJson, expectStatus, type HttpClient, type HttpResponse } from "../http.ts";
import type { Step } from "../runner.ts";

const redirectUri = "http://127.0.0.1:9/callback";

type User = { readonly token: string; readonly id: string };

type Pkce = { readonly verifier: string; readonly challenge: string };

type ConsentForm = { readonly request: string; readonly csrf: string };

const pkce = (): Pkce => {
  const verifier = randomBytes(32).toString("base64url");
  return { verifier, challenge: createHash("sha256").update(verifier).digest("base64url") };
};

const cookie = (token: string): Record<string, string> => ({ cookie: `ts_session=${token}` });

const location = (res: HttpResponse, label: string): string => {
  expectStatus(res, 302, label);
  return str(res.headers.get("location"), `${label} location`);
};

const hiddenValue = (html: string, name: string): string => {
  const match = new RegExp(`<input type="hidden" name="${name}" value="([^"]*)"`).exec(html);
  ok(match?.[1] !== undefined && match[1].length > 0, `consent page must render a hidden ${name} input`);
  return match[1];
};

export async function registerUser(http: HttpClient, label: string): Promise<User> {
  const res = await http.post("/auth/register", {
    email: `${label}-${randomUUID().slice(0, 8)}@example.com`,
    password: "correct-horse-battery-staple",
    name: `${label} runner`,
  });
  const body = expectJson(res, 201, `POST /auth/register ${label}`);
  return { token: str(body["token"], `${label}.token`), id: str(obj(body["user"], `${label}.user`)["id"], `${label}.user.id`) };
}

export async function oauthPhase(ctx: Context, step: Step): Promise<void> {
  const { http } = ctx;
  let user: User = { token: "", id: "" };
  let projectId = "";
  let clientId = "";
  let confidentialClientId = "";
  let apiKey = "";
  let consent: ConsentForm = { request: "", csrf: "" };
  let consentPkce = pkce();
  let accessToken = "";
  let refreshToken = "";
  const origin = { origin: http.baseUrl };

  const authorizePath = (scope: string, challenge: string, state: string): string =>
    `/oauth/authorize?${new URLSearchParams({
      client_id: clientId,
      redirect_uri: redirectUri,
      response_type: "code",
      scope,
      state,
      code_challenge: challenge,
      code_challenge_method: "S256",
    }).toString()}`;

  const startConsent = async (scope: string, state: string): Promise<{ form: ConsentForm; pkce: Pkce }> => {
    const proof = pkce();
    const consentUrl = location(
      await http.get(authorizePath(scope, proof.challenge, state), { headers: cookie(user.token), redirect: "manual" }),
      "GET /oauth/authorize with session",
    );
    const page = await http.get(consentUrl, { headers: cookie(user.token) });
    expectStatus(page, 200, "GET /oauth/consent");
    return { form: { request: hiddenValue(page.text, "request"), csrf: hiddenValue(page.text, "csrf_token") }, pkce: proof };
  };

  const approve = async (form: ConsentForm, state: string): Promise<string> => {
    const res = await http.form("/oauth/consent", { request: form.request, csrf_token: form.csrf, decision: "approve" }, {
      headers: { ...cookie(user.token), ...origin },
      redirect: "manual",
    });
    const target = new URL(location(res, "POST /oauth/consent approve"));
    equal(`${target.origin}${target.pathname}`, redirectUri, "approve redirect target");
    equal(target.searchParams.get("state"), state, "approve state");
    return str(target.searchParams.get("code"), "approve code");
  };

  const exchange = async (code: string, verifier: string): Promise<HttpResponse> =>
    http.form("/oauth/token", {
      grant_type: "authorization_code",
      code,
      redirect_uri: redirectUri,
      client_id: clientId,
      code_verifier: verifier,
    });

  await step("bootstrap OAuth owner, project, public + confidential clients and API key", async () => {
    user = await registerUser(http, "oauth");
    const project = expectJson(await http.post("/projects", { name: "oauth_proj" }, { token: user.token }), 201, "POST /projects oauth_proj");
    projectId = str(project["id"], "oauth project id");
    const created = expectJson(
      await http.post(`/projects/${projectId}/oauth/clients`, { name: "Journey Console", redirectUris: [redirectUri] }, { token: user.token }),
      201,
      "POST oauth client",
    );
    clientId = str(obj(created["client"], "client")["clientId"], "client.clientId");
    const confidential = expectJson(
      await http.post(
        `/projects/${projectId}/oauth/clients`,
        { name: "Journey Backend", redirectUris: [redirectUri], isPublic: false },
        { token: user.token },
      ),
      201,
      "POST confidential oauth client",
    );
    confidentialClientId = str(obj(confidential["client"], "client")["clientId"], "confidential clientId");
    str(confidential["clientSecret"], "confidential clientSecret");
    const key = expectJson(await http.post(`/projects/${projectId}/keys`, { name: "oauth-key" }, { token: user.token }), 201, "POST key");
    apiKey = str(key["secret"], "api key secret");
  });

  await step("GET /oauth/authorize without a session redirects to /login?next= and never issues a code", async () => {
    const path = authorizePath("openid", pkce().challenge, "anon-state");
    const target = location(await http.get(path, { redirect: "manual" }), "GET /oauth/authorize anonymous");
    ok(target.startsWith("/login?next="), `anonymous authorize must redirect to /login, got ${target}`);
    equal(decodeURIComponent(target.slice("/login?next=".length)), path, "login next parameter");
    ok(!target.includes("code="), "anonymous authorize must never carry a code");
  });

  await step("GET /oauth/authorize with a session redirects to the consent page, never straight to redirect_uri", async () => {
    const target = location(
      await http.get(authorizePath("openid", pkce().challenge, "s1"), { headers: cookie(user.token), redirect: "manual" }),
      "GET /oauth/authorize with session",
    );
    ok(target.startsWith("/oauth/consent?request="), `authorize must redirect to consent, got ${target}`);
    ok(!target.startsWith(redirectUri) && !target.includes("code="), "authorize must not auto-issue a code on GET");
  });

  await step("GET /oauth/consent renders client name, scopes and a CSRF token", async () => {
    const started = await startConsent("openid profile email offline_access", "state-main");
    consent = started.form;
    consentPkce = started.pkce;
    const page = await http.get(`/oauth/consent?request=${encodeURIComponent(consent.request)}`, { headers: cookie(user.token) });
    expectStatus(page, 200, "GET /oauth/consent again");
    ok(page.text.includes("Journey Console"), "consent page must show the client name");
    for (const scope of ["openid", "profile", "email", "offline_access"]) {
      ok(page.text.includes(`<strong>${scope}</strong>`), `consent page must list scope ${scope}`);
    }
    equal(page.headers.get("x-frame-options"), "DENY", "consent X-Frame-Options");
  });

  await step("GET /oauth/consent with another session is rejected", async () => {
    const other = await registerUser(http, "oauth-other");
    const page = await http.get(`/oauth/consent?request=${encodeURIComponent(consent.request)}`, { headers: cookie(other.token) });
    expectStatus(page, 400, "GET /oauth/consent with a foreign session");
  });

  await step("POST /oauth/consent with a forged CSRF token is rejected (403)", async () => {
    const res = await http.form("/oauth/consent", { request: consent.request, csrf_token: "forged", decision: "approve" }, {
      headers: { ...cookie(user.token), ...origin },
      redirect: "manual",
    });
    equal(expectJson(res, 403, "POST /oauth/consent forged csrf")["code"], "csrf_invalid", "forged csrf code");
  });

  await step("cross-origin cookie POST /oauth/consent is blocked by the CSRF middleware (403)", async () => {
    const res = await http.form("/oauth/consent", { request: consent.request, csrf_token: consent.csrf, decision: "approve" }, {
      headers: { ...cookie(user.token), origin: "https://evil.example" },
      redirect: "manual",
    });
    equal(expectJson(res, 403, "POST /oauth/consent cross-origin")["code"], "csrf_blocked", "cross-origin code");
  });

  await step("POST /oauth/consent deny redirects with error=access_denied and state", async () => {
    const res = await http.form("/oauth/consent", { request: consent.request, csrf_token: consent.csrf, decision: "deny" }, {
      headers: { ...cookie(user.token), ...origin },
      redirect: "manual",
    });
    const target = new URL(location(res, "POST /oauth/consent deny"));
    equal(target.searchParams.get("error"), "access_denied", "deny error");
    equal(target.searchParams.get("state"), "state-main", "deny state");
    equal(target.searchParams.get("code"), null, "deny must not carry a code");
  });

  await step("a denied consent request cannot be replayed to approve", async () => {
    const res = await http.form("/oauth/consent", { request: consent.request, csrf_token: consent.csrf, decision: "approve" }, {
      headers: { ...cookie(user.token), ...origin },
      redirect: "manual",
    });
    equal(expectJson(res, 400, "POST /oauth/consent replay after deny")["code"], "invalid_request", "replay after deny code");
  });

  await step("approve -> code -> /oauth/token issues access, id and refresh tokens (offline_access)", async () => {
    const started = await startConsent("openid profile email offline_access", "state-main");
    consent = started.form;
    consentPkce = started.pkce;
    const code = await approve(consent, "state-main");
    const body = expectJson(await exchange(code, consentPkce.verifier), 200, "POST /oauth/token authorization_code");
    accessToken = str(body["access_token"], "access_token");
    refreshToken = str(body["refresh_token"], "refresh_token");
    str(body["id_token"], "id_token");
    equal(body["token_type"], "Bearer", "token_type");
  });

  await step("RFC 6749 §4.1.2: replaying a redeemed code is rejected and revokes every refresh token minted from it", async () => {
    const started = await startConsent("openid offline_access", "state-replay");
    const code = await approve(started.form, "state-replay");
    const minted = expectJson(await exchange(code, started.pkce.verifier), 200, "POST /oauth/token before replay");
    const mintedRefresh = str(minted["refresh_token"], "replay-family refresh_token");
    const replay = await exchange(code, started.pkce.verifier);
    const replayBody = expectJson(replay, 400, "authorization code replay");
    equal(replayBody["error"], "invalid_grant", "code replay error");
    ok(String(replayBody["error_description"] ?? "").includes("revoked"), `code replay description was ${String(replayBody["error_description"])}`);
    const revoked = await http.form("/oauth/token", { grant_type: "refresh_token", refresh_token: mintedRefresh, client_id: clientId });
    equal(expectJson(revoked, 400, "refresh token minted before code replay")["error"], "invalid_grant", "code replay revoked family error");
    const second = await exchange(code, started.pkce.verifier);
    equal(expectJson(second, 400, "second authorization code replay")["error"], "invalid_grant", "second code replay error");
  });

  await step("the original fresh code's refresh token is untouched by another code's replay", async () => {
    const body = expectJson(
      await http.form("/oauth/token", { grant_type: "refresh_token", refresh_token: refreshToken, client_id: clientId }),
      200,
      "POST /oauth/token refresh_token from an unrelated family",
    );
    refreshToken = str(body["refresh_token"], "unrelated family rotated refresh_token");
  });

  await step("replaying an already-used /oauth/consent token is rejected and issues no code", async () => {
    const res = await http.form("/oauth/consent", { request: consent.request, csrf_token: consent.csrf, decision: "approve" }, {
      headers: { ...cookie(user.token), ...origin },
      redirect: "manual",
    });
    const body = expectJson(res, 400, "POST /oauth/consent replay");
    equal(body["code"], "invalid_request", "consent replay code");
    ok(String(body["message"]).includes("already used"), `consent replay message was ${String(body["message"])}`);
    equal(res.headers.get("location"), null, "consent replay must not redirect");
    const page = await http.get(`/oauth/consent?request=${encodeURIComponent(consent.request)}`, { headers: cookie(user.token) });
    expectStatus(page, 400, "GET /oauth/consent for a used request");
  });

  await step("GET /oauth/userinfo returns real email_verified=false for a password signup", async () => {
    const body = expectJson(await http.get("/oauth/userinfo", { token: accessToken }), 200, "GET /oauth/userinfo");
    equal(body["sub"], user.id, "userinfo.sub");
    equal(body["email_verified"], false, "userinfo.email_verified");
    str(body["email"], "userinfo.email");
    str(body["name"], "userinfo.name");
  });

  await step("scope 'openid' only: no refresh_token without offline_access and userinfo omits email/name", async () => {
    const started = await startConsent("openid", "state-narrow");
    const code = await approve(started.form, "state-narrow");
    const body = expectJson(await exchange(code, started.pkce.verifier), 200, "POST /oauth/token openid only");
    equal(body["refresh_token"], undefined, "refresh_token without offline_access");
    equal(body["scope"], "openid", "narrow scope");
    const info = expectJson(await http.get("/oauth/userinfo", { token: str(body["access_token"], "narrow access_token") }), 200, "userinfo narrow");
    equal(info, { sub: user.id }, "userinfo with openid scope only");
  });

  await step("refresh token rotation: rotate once, replay is rejected and revokes the whole family", async () => {
    const first = expectJson(
      await http.form("/oauth/token", { grant_type: "refresh_token", refresh_token: refreshToken, client_id: clientId }),
      200,
      "POST /oauth/token refresh_token",
    );
    const rotated = str(first["refresh_token"], "rotated refresh_token");
    ok(rotated !== refreshToken, "refresh must rotate the refresh token");
    const replay = await http.form("/oauth/token", { grant_type: "refresh_token", refresh_token: refreshToken, client_id: clientId });
    equal(expectJson(replay, 400, "refresh token replay")["error"], "invalid_grant", "replay error");
    const familyRevoked = await http.form("/oauth/token", { grant_type: "refresh_token", refresh_token: rotated, client_id: clientId });
    equal(expectJson(familyRevoked, 400, "rotated token after reuse")["error"], "invalid_grant", "family revoked error");
  });

  await step("concurrent replay of one refresh token succeeds at most once", async () => {
    const started = await startConsent("openid offline_access", "state-race");
    const code = await approve(started.form, "state-race");
    const token = str(expectJson(await exchange(code, started.pkce.verifier), 200, "race exchange")["refresh_token"], "race refresh_token");
    const results = await Promise.all(
      Array.from({ length: 6 }, () => http.form("/oauth/token", { grant_type: "refresh_token", refresh_token: token, client_id: clientId })),
    );
    equal(results.filter((res) => res.status === 200).length, 1, "successful concurrent refreshes");
  });

  await step("malformed Basic client credentials (%ZZ) return 401 invalid_client, not 500", async () => {
    const res = await http.form("/oauth/token", { grant_type: "refresh_token", refresh_token: "ts_rt_nope" }, {
      headers: { authorization: `Basic ${Buffer.from(`${confidentialClientId}%ZZ:%ZZsecret`).toString("base64")}` },
    });
    equal(expectJson(res, 401, "POST /oauth/token malformed basic")["error"], "invalid_client", "malformed basic error");
  });

  await step("project API keys cannot manage the project (owner session required, 403)", async () => {
    const attempts: Array<[string, Promise<HttpResponse>]> = [
      ["DELETE project", http.delete(`/projects/${projectId}`, { token: apiKey })],
      ["POST keys", http.post(`/projects/${projectId}/keys`, { name: "escalate" }, { token: apiKey })],
      ["GET keys", http.get(`/projects/${projectId}/keys`, { token: apiKey })],
      ["DELETE key", http.delete(`/projects/${projectId}/keys/key_x`, { token: apiKey })],
      ["POST oauth client", http.post(`/projects/${projectId}/oauth/clients`, { name: "x", redirectUris: [redirectUri] }, { token: apiKey })],
      ["GET oauth clients", http.get(`/projects/${projectId}/oauth/clients`, { token: apiKey })],
      ["DELETE oauth client", http.delete(`/projects/${projectId}/oauth/clients/${clientId}`, { token: apiKey })],
    ];
    for (const [label, pending] of attempts) {
      equal(expectJson(await pending, 403, `${label} with API key`)["code"], "owner_session_required", `${label} code`);
    }
    expectJson(await http.get(`/projects/${projectId}/keys`, { token: user.token }), 200, "GET keys with owner session");
  });
}
