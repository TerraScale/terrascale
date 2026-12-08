import { createHmac, randomUUID } from "node:crypto";
import { arr, equal, isObject, num, obj, ok, str } from "../assert.ts";
import type { Context } from "../context.ts";
import { expectJson, expectStatus, type HttpResponse } from "../http.ts";
import type { Step } from "../runner.ts";

const base32Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

function base32Decode(input: string): Buffer {
  const bytes: number[] = [];
  let buffer = 0;
  let bits = 0;
  for (const char of input.replace(/=+$/, "").toUpperCase()) {
    const index = base32Alphabet.indexOf(char);
    ok(index >= 0, `base32 character ${char}`);
    buffer = (buffer << 5) | index;
    bits += 5;
    if (bits >= 8) {
      bytes.push((buffer >> (bits - 8)) & 0xff);
      bits -= 8;
    }
  }
  return Buffer.from(bytes);
}

function totp(secret: Buffer, step: number): string {
  const counter = Buffer.alloc(8);
  counter.writeBigUInt64BE(BigInt(step));
  const mac = createHmac("sha1", secret).update(counter).digest();
  const offset = (mac[mac.length - 1] ?? 0) & 0x0f;
  const binary =
    (((mac[offset] ?? 0) & 0x7f) << 24) | ((mac[offset + 1] ?? 0) << 16) | ((mac[offset + 2] ?? 0) << 8) | (mac[offset + 3] ?? 0);
  return String(binary % 1_000_000).padStart(6, "0");
}

const currentStep = (): number => Math.floor(Date.now() / 1000 / 30);

const cookieValue = (res: HttpResponse, name: string): string | undefined => {
  for (const cookie of res.headers.getSetCookie()) {
    const [pair] = cookie.split(";");
    const [key, value] = (pair ?? "").split("=");
    if (key?.trim() === name && value !== undefined && value.length > 0) {
      return value;
    }
  }
  return undefined;
};

const forbiddenKey = /hash|secret|password|token/i;

function assertNoSecretKeys(value: unknown, path: string): void {
  if (Array.isArray(value)) {
    value.forEach((item, index) => assertNoSecretKeys(item, `${path}[${index}]`));
    return;
  }
  if (isObject(value)) {
    for (const [key, child] of Object.entries(value)) {
      ok(!forbiddenKey.test(key), `export must not contain sensitive key ${path}.${key}`);
      assertNoSecretKeys(child, `${path}.${key}`);
    }
  }
}

export async function authSecurityPhase(ctx: Context, step: Step): Promise<void> {
  const { http } = ctx;
  const account = {
    email: `mfa-${randomUUID().slice(0, 8)}@example.com`,
    password: "mfa-correct-horse-battery",
    name: "MFA Runner",
  };
  const credentials = { email: account.email, password: account.password };
  const origin = { origin: http.baseUrl };
  let token = "";
  let secret: Buffer = Buffer.alloc(0);
  let recovery: readonly string[] = [];

  const login = async (label: string): Promise<string> => {
    const res = await http.post("/auth/login", credentials);
    const body = expectJson(res, 200, label);
    equal(body["mfaRequired"], true, `${label}.mfaRequired`);
    ok(body["token"] === undefined, `${label} must not issue a session token`);
    ok(cookieValue(res, "ts_session") === undefined, `${label} must not set ts_session`);
    return str(body["challengeToken"], `${label}.challengeToken`);
  };

  const challenge = (challengeToken: string, code: string): Promise<HttpResponse> =>
    http.post("/auth/mfa/challenge", { challengeToken, code });

  await step("TOTP setup, confirm, MFA login challenge and replay rejection", async () => {
    token = str(expectJson(await http.post("/auth/register", account), 201, "register mfa user")["token"], "mfa token");
    const setup = expectJson(await http.send("POST", "/auth/mfa/setup", { token }), 200, "POST /auth/mfa/setup");
    const base32 = str(setup["secret"], "setup.secret");
    ok(str(setup["otpauthUri"], "setup.otpauthUri").startsWith(`otpauth://totp/TerraScale:${encodeURIComponent(account.email)}?secret=${base32}&issuer=TerraScale&digits=6&period=30`), "otpauth uri");
    recovery = arr(setup["recoveryCodes"], "setup.recoveryCodes").map((code, i) => str(code, `recovery[${i}]`));
    equal(recovery.length, 8, "recovery code count");
    ok(recovery.every((code) => /^[A-Z2-9]{4}-[A-Z2-9]{4}$/.test(code)), "recovery code format");
    secret = base32Decode(base32);
    equal(expectJson(await http.get("/auth/mfa", { token }), 200, "GET /auth/mfa pending")["enabled"], false, "pending mfa disabled");
    const confirmed = expectJson(await http.post("/auth/mfa/confirm", { code: totp(secret, currentStep()) }, { token }), 200, "POST /auth/mfa/confirm");
    equal(confirmed["enabled"], true, "confirm.enabled");
    equal(confirmed["recoveryCodesRemaining"], 8, "confirm.recoveryCodesRemaining");
    expectStatus(await http.send("POST", "/auth/mfa/setup", { token }), 409, "setup while enabled");

    const challengeToken = await login("MFA login");
    const code = totp(secret, currentStep() + 1);
    const signedIn = await challenge(challengeToken, code);
    const session = expectJson(signedIn, 200, "POST /auth/mfa/challenge totp");
    equal(obj(session["user"], "challenge.user")["email"], account.email, "challenge.user.email");
    ok(cookieValue(signedIn, "ts_session") !== undefined, "challenge sets ts_session");
    expectStatus(await http.get("/auth/me", { token: str(session["token"], "challenge.token") }), 200, "MFA session works");
    expectStatus(await challenge(challengeToken, code), 401, "reused challenge token");
    expectStatus(await challenge(await login("MFA login replay"), code), 401, "replayed TOTP code");
  });

  await step("single-use recovery codes over API and dashboard /login/mfa", async () => {
    const first = recovery[0] ?? "";
    expectJson(await challenge(await login("recovery login"), first.toLowerCase()), 200, "recovery code sign-in");
    expectStatus(await challenge(await login("recovery reuse login"), first), 401, "reused recovery code");
    equal(expectJson(await http.get("/auth/mfa", { token }), 200, "GET /auth/mfa")["recoveryCodesRemaining"], 7, "recovery codes remaining");

    const page = await http.form("/login", credentials, { headers: origin, redirect: "manual" });
    expectStatus(page, 303, "dashboard POST /login with MFA");
    equal(page.headers.get("location"), "/login/mfa", "dashboard redirects to /login/mfa");
    ok(cookieValue(page, "ts_session") === undefined, "dashboard login must not set ts_session before MFA");
    const mfaCookie = str(cookieValue(page, "ts_mfa"), "ts_mfa cookie");
    const form = await http.get("/login/mfa", { headers: { cookie: `ts_mfa=${mfaCookie}` } });
    expectStatus(form, 200, "GET /login/mfa");
    equal(form.headers.get("x-frame-options"), "DENY", "/login/mfa frame protection");
    const done = await http.form("/login/mfa", { code: recovery[1] ?? "" }, { headers: { ...origin, cookie: `ts_mfa=${mfaCookie}` }, redirect: "manual" });
    expectStatus(done, 303, "dashboard POST /login/mfa");
    equal(done.headers.get("location"), "/app", "dashboard MFA redirect");
    ok(cookieValue(done, "ts_session") !== undefined, "dashboard MFA sets ts_session");
  });

  await step("GDPR account export is an attachment without secrets", async () => {
    const project = expectJson(await http.post("/projects", { name: "gdpr_export" }, { token }), 201, "export project");
    const key = expectJson(await http.post(`/projects/${str(project["id"], "project.id")}/keys`, { name: "export-key" }, { token }), 201, "export key");
    equal(expectJson(await http.get("/auth/me/export", { token }), 403, "export without step-up")["code"], "password_required", "export needs the password");
    const stepUp = { password: account.password, code: recovery[4] ?? "" };
    const res = await http.post("/auth/me/export", stepUp, { token });
    const body = expectJson(res, 200, "POST /auth/me/export");
    equal(expectJson(await http.post("/auth/me/export", stepUp, { token }), 403, "export with a used recovery code")["code"], "invalid_mfa_code", "step-up recovery code is used up");
    ok((res.headers.get("content-disposition") ?? "").includes('attachment; filename="terrascale-account-export.json"'), "export attachment");
    equal(res.headers.get("cache-control"), "no-store", "export no-store");
    equal(obj(body["account"], "export.account")["email"], account.email, "export.account.email");
    equal(obj(body["account"], "export.account")["mfaEnabled"], true, "export.account.mfaEnabled");
    const summary = expectJson(await http.get("/auth/me/summary", { token }), 200, "GET /auth/me/summary mfa");
    equal([summary["mfaEnabled"], summary["planSlug"], summary["ownedProjects"]], [true, "free", 1], "summary mfa, plan and owned projects");
    const projects = arr(body["projects"], "export.projects");
    const exported = obj(projects.find((p) => isObject(p) && p["name"] === "gdpr_export"), "export project entry");
    equal(num(arr(exported["apiKeys"], "export apiKeys").length, "apiKeys length"), 1, "export api key count");
    ok(arr(body["sessions"], "export.sessions").length >= 1, "export sessions");
    equal(arr(body["memberships"], "export.memberships").length, 0, "owner-only account has no memberships");
    assertNoSecretKeys(body, "export");
    ok(!res.text.includes(token) && !res.text.includes(str(key["secret"], "key.secret")) && !res.text.includes("$argon2"), "export leaks no credentials");
    const cookie = { cookie: `ts_session=${token}` };
    const tab = await http.get("/app/_/tabs/account", { headers: { ...cookie, "datastar-request": "true" } });
    expectStatus(tab, 200, "GET account tab");
    ok(tab.text.includes("account-mfa") && tab.text.includes("Export account data (JSON)"), "account tab renders MFA panel and export");
    const download = await http.form("/app/_/account/export", { password: account.password, code: recovery[5] ?? "" }, { headers: { ...origin, ...cookie, "datastar-request": "true" } });
    expectStatus(download, 200, "dashboard export download");
    ok(download.text.includes("terrascale-account-export.json") && download.text.includes(account.email), "dashboard export streams the file with the email");
  });

  await step("disable MFA requires password and code, then plain login works", async () => {
    expectStatus(await http.post("/auth/mfa/disable", { password: "wrong-password-123", code: recovery[2] }, { token }), 403, "disable wrong password");
    const disabled = expectJson(await http.post("/auth/mfa/disable", { password: account.password, code: recovery[2] }, { token }), 200, "POST /auth/mfa/disable");
    equal(disabled["enabled"], false, "disable.enabled");
    const plain = await http.post("/auth/login", credentials);
    const body = expectJson(plain, 200, "plain login after disable");
    str(body["token"], "plain login token");
    ok(body["mfaRequired"] === undefined, "plain login has no mfaRequired");
    ok(cookieValue(plain, "ts_session") !== undefined, "plain login sets ts_session");
  });
}
