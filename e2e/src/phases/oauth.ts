import { createHash, randomBytes } from "node:crypto";
import { equal, ok, str } from "../assert.ts";
import { expectJson, type HttpClient, type HttpResponse } from "../http.ts";

export async function checkOAuthRevocation(http: HttpClient, clientId: string, fresh: string, issuer: HttpClient, login: ReturnType<typeof oauthLogin>): Promise<void> {
  const { refresh: limited } = await login();
  const narrowed = expectJson(await issuer.form("/oauth/token", { grant_type: "refresh_token", refresh_token: limited, client_id: clientId, scope: "openid" }), 200, "drop offline access");
  equal(narrowed["scope"], "openid", "narrowed grant keeps only openid");
  ok(!("refresh_token" in narrowed), "dropping offline access ends refresh rotation");
  const malformed = await http.send("POST", "/oauth/token", { body: "x=1", contentType: "application/x-www-form-urlencoded-invalid" });
  equal(expectJson(malformed, 400, "invalid media type")["error"], "invalid_request", "OAuth request error");
  const rotated = expectJson(await http.post("/oauth/token", { grant_type: "refresh_token", refresh_token: fresh, client_id: clientId, scope: "openid offline_access" }), 200, "JSON refresh on fra-1");
  equal(rotated["scope"], "openid offline_access", "refresh returns the narrowed scope");
  const access = str(rotated["access_token"], "access token");
  const next = str(rotated["refresh_token"], "rotated refresh token");
  for (const jwt of [access, str(rotated["id_token"], "ID token")]) {
    const claims = JSON.parse(Buffer.from(str(jwt.split(".")[1], "JWT payload"), "base64url").toString("utf8"));
    ok(!("name" in claims), "narrowed refresh omits profile claims");
  }
  const info = expectJson(await http.get("/oauth/userinfo", { token: access }), 200, "userinfo after refresh");
  ok(str(info["sub"], "subject").length > 0, "userinfo has subject");
  const revoked = expectJson(await http.post("/oauth/revoke", { client_id: clientId, token: access }), 200, "JSON revocation");
  equal(revoked["revoked"], true, "SDK revocation response");
  equal((await http.get("/oauth/userinfo", { token: access })).status, 401, "revoked userinfo");
  equal((await http.post("/oauth/token", { grant_type: "refresh_token", refresh_token: next, client_id: clientId })).status, 400, "revoked grant cannot refresh");
}

function browserForm(page: HttpResponse, url: string, token: string) {
  const origin = page.headers.get("referrer-policy") === "no-referrer" ? "null" : new URL(url).origin;
  return { headers: { cookie: `ts_session=${token}`, origin, "sec-fetch-site": "same-origin" }, redirect: "manual" as const };
}

export function oauthLogin(h1: HttpClient, url: string, token: string, clientId: string, redirectUri: string) {
  const session = { token, headers: { cookie: `ts_session=${token}` }, redirect: "manual" as const };
  return async () => {
    const verifier = randomBytes(32).toString("base64url");
    const challenge = createHash("sha256").update(verifier).digest("base64url");
    const query = new URLSearchParams({ response_type: "code", client_id: clientId, redirect_uri: redirectUri, scope: "openid profile offline_access", state: "s", code_challenge: challenge, code_challenge_method: "S256" });
    const authorize = await h1.get(`/oauth/authorize?${query.toString()}`, session);
    equal(authorize.status, 302, "authorize redirects to consent");
    const consentPath = str(authorize.headers.get("location"), "consent location");
    const page = await h1.get(consentPath, session);
    const request = new URL(consentPath, url).searchParams.get("request") ?? "";
    const csrf = /name="csrf_token" value="([^"]+)"/.exec(page.text)?.[1] ?? "";
    ok(request.length > 0 && csrf.length > 0, "consent page carries request and csrf token");
    const switchPath = /name="next" value="([^"]+)"/.exec(page.text)?.[1]?.replaceAll("&amp;", "&") ?? "";
    const restart = new URL(switchPath, url);
    equal(restart.pathname, "/oauth/authorize", "switch account starts a new authorization");
    query.forEach((value, key) => equal(restart.searchParams.get(key), value, "switch account preserves " + key));
    const decided = await h1.form("/oauth/authorize", { consent: request, csrf_token: csrf, decision: "approve" }, browserForm(page, url, token));
    equal(decided.status, 302, "a browser can approve on the consent page");
    equal(page.headers.get("referrer-policy"), "strict-origin", "consent page keeps its query out of referrers");
    const callback = new URL(str(decided.headers.get("location"), "code location")).searchParams;
    const discovery = expectJson(await h1.get("/.well-known/openid-configuration"), 200, "OIDC discovery");
    equal(callback.get("iss"), str(discovery["issuer"], "issuer"), "callback matches discovery issuer");
    const code = str(callback.get("code"), "authorization code");
    const issued = expectJson(await h1.form("/oauth/token", { grant_type: "authorization_code", code, redirect_uri: redirectUri, client_id: clientId, code_verifier: verifier }), 200, "exchange code on gru-1");
    return { refresh: str(issued["refresh_token"], "refresh_token"), access: str(issued["access_token"], "access_token") };
  };
}
