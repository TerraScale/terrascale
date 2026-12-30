import { arr, equal, obj, ok, str, type JsonObject } from "../assert.ts";
import { expectJson, type HttpClient, type HttpResponse } from "../http.ts";
import { Passkey } from "../passkey.ts";
import type { Step } from "../runner.ts";
import { waitFor } from "../strong-cluster.ts";
import type { Tenant } from "../tenant.ts";

export type PoolKit = {
  readonly step: Step;
  readonly clients: readonly HttpClient[];
  readonly tenant: Tenant;
  readonly secrets: string[];
  readonly call: (node: number, method: string, route: string, json?: unknown, token?: string) => Promise<HttpResponse>;
  readonly good: (node: number, method: string, route: string, json?: unknown) => Promise<JsonObject>;
  readonly sessionOf: (body: JsonObject) => { id: string; access: string; refresh: string };
  readonly signUp: (pool: string, email: string, node?: number) => Promise<JsonObject>;
  readonly signIn: (pool: string, identifier: string, node?: number, secret?: string) => Promise<JsonObject>;
  readonly userId: (body: JsonObject) => string;
  readonly refused: (node: number, route: string, json: unknown, status: number, reason: string, label: string) => Promise<void>;
  readonly oneWinner: (label: string, attempts: Promise<HttpResponse>[], loser: string) => Promise<HttpResponse>;
  readonly totp: (secret: string, offset?: number) => string;
  readonly code: (res: HttpResponse) => string;
  readonly answer: (res: HttpResponse) => string;
  readonly password: string;
  readonly origin: string;
  readonly totpSecret: string;
};

export async function accountSteps(kit: PoolKit): Promise<void> {
  const { step, clients, tenant, secrets, call, good, sessionOf, signUp, signIn, userId, refused, oneWinner, totp, code, answer, password, origin, totpSecret } = kit;
  await step("user pools: with only a sign-in key and their own session, users manage their own account and nobody else's", async () => {
    const key = str(expectJson(await clients[0]!.post(`/projects/${tenant.projectId}/keys`, { name: "web", scopes: ["auth:sign-in"] }, { token: tenant.userToken }), 201, "key")["secret"], "secret");
    const web = (node: number, route: string, json: object): Promise<HttpResponse> => call(node, "POST", `/shop/account${route}`, json, key);
    const mine = async (node: number, route: string, json: object): Promise<JsonObject> => expectJson(await web(node, route, json), 200, route);
    await waitFor("the key on both servers", 10_000, async () => {
      for (const node of [0, 1]) equal((await call(node, "GET", "/shop", undefined, key)).status, 200, "key");
    });
    const created = await signUp("shop", "own@example.com");
    const first = sessionOf(created);
    const second = sessionOf(await signIn("shop", "own@example.com", 1));
    const other = sessionOf(await signUp("shop", "neighbour@example.com"));
    const listed = arr((await mine(1, "/sessions", { accessToken: first.access }))["items"], "items").map((item) => obj(item, "session")["id"]);
    equal(new Set(listed), new Set([first.id, second.id]), "own sessions only");
    equal((await mine(0, "/sessions/end", { accessToken: first.access, sessionId: other.id }))["sessions"], 0, "another user's session is not ended");
    await good(1, "POST", "/shop/sessions/verify", { accessToken: other.access });
    equal((await mine(0, "/sessions/end", { accessToken: first.access, sessionId: second.id }))["sessions"], 1, "one own session");
    await refused(1, "/shop/sessions/verify", { accessToken: second.access }, 401, "invalid_session", "ended");
    equal((await mine(1, "/update", { accessToken: first.access, name: "Own Name", emailVerified: true, disabled: true }))["name"], "Own Name", "own name");
    const user = await good(0, "GET", `/shop/users/${userId(created)}`);
    equal([user["name"], user["emailVerified"], user["disabled"]], ["Own Name", false, false], "only the name changes");
    equal((await web(0, "/update", { accessToken: first.access })).status, 400, "a name is needed");

    const add = async (access: string): Promise<string> => {
      const passkey = Passkey.create("shop.example.com", origin);
      const start = await good(0, "POST", "/shop/passkeys/start", { accessToken: access });
      return str((await good(0, "POST", "/shop/passkeys/finish", { accessToken: access, challengeToken: start["challengeToken"], ...passkey.attest(obj(start["publicKey"], "publicKey")) }))["id"], "id");
    };
    const [own, foreign] = [await add(first.access), await add(other.access)];
    equal(arr((await mine(1, "/passkeys", { accessToken: first.access }))["items"], "items").map((item) => [obj(item, "passkey")["id"], obj(item, "passkey")["rpId"]]), [[own, "shop.example.com"]], "own passkeys only");
    equal(code(await web(0, "/passkeys/delete", { accessToken: first.access, passkeyId: foreign })), "passkey_not_found", "another user's passkey");
    equal((await mine(0, "/passkeys/delete", { accessToken: first.access, passkeyId: own }))["deleted"], true, "own passkey");
    const lone = Passkey.create("shop.example.com", origin);
    await good(0, "POST", "/shop/import", { users: [{ id: "lone-1", username: "lone", passkeys: [{ credentialId: lone.id, publicKeyCose: lone.cose }] }] });
    const ceremony = await good(0, "POST", "/shop/passkeys/sign-in/start", {});
    const loneSession = sessionOf(await good(0, "POST", "/shop/passkeys/sign-in/finish", { challengeToken: ceremony["challengeToken"], ...lone.assert(obj(ceremony["publicKey"], "publicKey")) }));
    const gone = "gone.example.org";
    await good(0, "PUT", `/shop/passkey-domains/${gone}`, { rpName: "Gone", origins: [`https://${gone}`] });
    const elsewhere = Passkey.create(gone, `https://${gone}`);
    const begun = await good(0, "POST", "/shop/passkeys/start", { accessToken: loneSession.access, rpId: gone });
    const only = str(obj(arr((await mine(0, "/passkeys", { accessToken: loneSession.access }))["items"], "items")[0], "passkey")["id"], "id");
    equal(code(await web(0, "/passkeys/delete", { accessToken: loneSession.access, passkeyId: only })), "last_sign_in_method", "the only way to sign in stays");
    await good(0, "POST", "/shop/passkeys/finish", { accessToken: loneSession.access, challengeToken: begun["challengeToken"], ...elsewhere.attest(obj(begun["publicKey"], "publicKey")) });
    await good(0, "DELETE", `/shop/passkey-domains/${gone}`);
    equal(code(await web(0, "/passkeys/delete", { accessToken: loneSession.access, passkeyId: only })), "last_sign_in_method", "a passkey of a removed domain does not count");
    await add(loneSession.access);
    equal((await mine(0, "/passkeys/delete", { accessToken: loneSession.access, passkeyId: only }))["deleted"], true, "with a second passkey the first one can go");

    await call(0, "POST", "/shop/sign-in", { identifier: "own@example.com", password: "not the password", client: { ip: "198.51.100.66" } });
    const home = sessionOf(await good(0, "POST", "/shop/sign-in", { identifier: "own@example.com", password, client: { ip: "198.51.100.77" } }));
    const data = await mine(1, "/export", { accessToken: first.access });
    equal([obj(data["user"], "user")["email"], arr(data["sessions"], "sessions").length], ["own@example.com", 2], "own data");
    ok(arr(data["events"], "events").every((item) => obj(item, "event")["userId"] === userId(created)), "own events only");
    for (const leak of ["neighbour@", "password_hash", "argon2id", "nonce", first.refresh]) ok(!JSON.stringify(data).includes(leak), `the export holds no ${leak}`);
    ok(JSON.stringify(data).includes("198.51.100.77") && !JSON.stringify(data).includes("198.51.100.66"), "own addresses, but not the one of a stranger who failed");
    await good(0, "POST", "/shop/sign-out", { refreshToken: home.refresh });
    const third = sessionOf(await signIn("shop", "own@example.com"));
    equal((await mine(1, "/sign-out-everywhere", { accessToken: first.access, keepCurrent: true }))["sessions"], 1, "all but this session");
    await refused(0, "/shop/sessions/refresh", { refreshToken: third.refresh }, 401, "invalid_session", "ended everywhere");
    await good(0, "POST", "/shop/sessions/verify", { accessToken: first.access });
    equal((await mine(0, "/sign-out-everywhere", { accessToken: first.access }))["sessions"], 1, "this session too");
    for (const route of ["/sessions", "/passkeys", "/export", "/sign-out-everywhere"]) equal(code(await web(1, route, { accessToken: first.access })), "invalid_session", `${route} with an ended session`);
    await good(1, "POST", "/shop/sessions/verify", { accessToken: other.access });
  });

  await step("user pools: sign-in by email code or link works once, reveals nothing, and gives an account only to the owner of the address", async () => {
    const begin = async (identifier: string, more: object = {}, node = 0): Promise<{ challenge: string; token: string; code: string; sent: boolean }> => {
      const body = await good(node, "POST", "/shop/email/sign-in/start", { identifier, ...more });
      const delivery = body["delivery"] === undefined ? {} : obj(body["delivery"], "delivery");
      const result = { challenge: str(body["challengeToken"], "challengeToken"), token: String(delivery["token"] ?? ""), code: String(delivery["code"] ?? ""), sent: body["delivery"] !== undefined };
      secrets.push(result.challenge, ...(result.sent ? [result.token, result.code] : []));
      return result;
    };
    const finish = "/shop/email/sign-in/finish";
    await refused(0, "/shop/email/sign-in/start", { identifier: "mail@example.com" }, 403, "email_sign_in_disabled", "off until it is turned on");
    equal(obj((await good(0, "PUT", "/shop", { emailSignInEnabled: true }))["settings"], "settings")["emailSignInEnabled"], true, "turned on");
    const user = await good(0, "POST", "/shop/users", { email: "mail@example.com", emailVerified: true, username: "mail", password });
    const one = await begin("mail@example.com");
    ok(/^\d{8}$/.test(one.code), "eight digits");
    const winner = await oneWinner("email code", [0, 1, 0, 1].map((node) => call(node, "POST", finish, { challengeToken: one.challenge, code: `${one.code.slice(0, 4)} ${one.code.slice(4)}` })), "invalid_token");
    equal(userId(winner.body as JsonObject), str(user["id"], "id"), "the right user");
    await refused(1, finish, { token: one.token }, 400, "invalid_token", "the code ends the link");
    const two = await begin("mail", {}, 1);
    await oneWinner("email link", [0, 1, 0, 1].map((node) => call(node, "POST", finish, { token: two.token })), "invalid_token");
    await refused(0, finish, { challengeToken: two.challenge, code: two.code }, 400, "invalid_token", "the link ends the code");
    await refused(0, finish, { challengeToken: two.challenge, code: two.code, token: two.token }, 400, "validation_error", "one proof only");
    equal((await signIn("shop", "mail@example.com"))["status"], "signed_in", "a verified user keeps the password");

    const [known, unknown] = [await begin("mail@example.com"), await begin("no-mail@example.com")];
    equal([known.sent, unknown.sent], [true, false], "only the server learns which address gets a mail");
    const wrong = known.code === "00000000" ? "11111111" : "00000000";
    for (let i = 0; i < 6; i++) {
      const [left, right] = [await call(i % 2, "POST", finish, { challengeToken: known.challenge, code: wrong }), await call(i % 2, "POST", finish, { challengeToken: unknown.challenge, code: wrong })];
      equal(answer(left), answer(right), `attempt ${i} looks the same`);
      equal(code(left), i < 5 ? "invalid_code" : "invalid_token", `attempt ${i}`);
    }
    const locked = await begin("mail@example.com");
    for (let i = 0; i < 5; i++) await call(0, "POST", finish, { challengeToken: locked.challenge, code: wrong });
    const late = await begin("mail@example.com");
    equal(code(await call(1, "POST", finish, { challengeToken: late.challenge, code: late.code })), "sign_in_locked", "ten wrong codes lock the codes");
    equal((await call(1, "POST", finish, { token: late.token })).status, 200, "the link still works, because it cannot be guessed");
    equal((await begin("mail@example.com")).sent, false, "at most five mails in 15 minutes");

    const planted = await signUp("shop", "hijack@example.com");
    const stranger = sessionOf(planted);
    const setup = await good(0, "POST", "/shop/totp/start", { accessToken: stranger.access });
    await good(0, "POST", "/shop/totp/confirm", { accessToken: stranger.access, code: totp(str(setup["secret"], "secret")) });
    const passkey = Passkey.create("shop.example.com", origin);
    const ceremony = await good(0, "POST", "/shop/passkeys/start", { accessToken: stranger.access });
    await good(0, "POST", "/shop/passkeys/finish", { accessToken: stranger.access, challengeToken: ceremony["challengeToken"], ...passkey.attest(obj(ceremony["publicKey"], "publicKey")) });
    const owner = await good(1, "POST", finish, { token: (await begin("hijack@example.com")).token });
    const reclaimed = obj(owner["user"], "user");
    equal([owner["status"], reclaimed["emailVerified"], reclaimed["hasPassword"], reclaimed["mfaEnabled"]], ["signed_in", true, false, false], "what the stranger added is gone");
    await refused(0, "/shop/sessions/verify", { accessToken: stranger.access }, 401, "invalid_session", "the stranger's session");
    await refused(0, "/shop/sign-in", { identifier: "hijack@example.com", password }, 401, "invalid_credentials", "the stranger's password");
    const again = await good(0, "POST", "/shop/passkeys/sign-in/start", {});
    await refused(0, "/shop/passkeys/sign-in/finish", { challengeToken: again["challengeToken"], ...passkey.assert(obj(again["publicKey"], "publicKey")) }, 401, "invalid_passkey", "the stranger's passkey");

    const typo = await good(1, "POST", finish, { token: (await begin("email-only@example.com", { signUp: true })).token });
    const change = await good(0, "PATCH", `/shop/users/${userId(typo)}`, { email: "someone-else@example.com" });
    equal([change["email"], change["emailVerified"], change["pendingEmail"]], ["email-only@example.com", true, "someone-else@example.com"], "a user with only email sign-in keeps the address until the new one is verified");
    equal((await begin("someone-else@example.com")).sent, false, "the owner of the new address does not get the account");
    equal(userId(await good(0, "POST", finish, { token: (await begin("email-only@example.com")).token })), userId(typo), "the user still signs in");

    await good(0, "POST", "/shop/users", { email: "linked@example.com", emailVerified: true, username: "linked" });
    const guess = async (identifier: string, times: number): Promise<string> => {
      const { challenge } = await begin(identifier);
      let last = "";
      for (let i = 0; i < times; i++) last = code(await call(0, "POST", finish, { challengeToken: challenge, code: wrong }));
      return last;
    };
    for (const identifier of ["linked", "linked", "unlinked", "unlinked"]) await guess(identifier, 5);
    equal([await guess("linked@example.com", 1), await guess("unlinked@example.com", 1)], ["invalid_code", "invalid_code"], "a locked username does not tell its email");

    await good(0, "POST", "/shop/users", { email: "flooded@example.com", emailVerified: true });
    for (let i = 0; i < 5; i++) await begin("flooded@example.com:198.51.100.88");
    for (let i = 0; i < 6; i++) equal((await begin("flooded@example.com", { client: { ip: "198.51.100.88" } })).sent, i < 5, `mail ${i} for a stranger`);
    ok((await begin("flooded@example.com", { client: { ip: "198.51.100.99" } })).sent, "the user on another network still gets one");

    const twice = [await begin("twice@example.com", { signUp: true }), await begin("twice@example.com", { signUp: true })];
    const entered = sessionOf(await good(0, "POST", finish, { token: twice[0]!.token }));
    await good(0, "POST", "/shop/account/sign-out-everywhere", { accessToken: entered.access });
    await refused(1, finish, { token: twice[1]!.token }, 400, "invalid_token", "an earlier sign-up link after sign out everywhere");

    const moving = await good(0, "POST", "/shop/users", { email: "moving@example.com", emailVerified: true });
    const stale = await begin("moving@example.com");
    await good(0, "PATCH", `/shop/users/${str(moving["id"], "id")}`, { email: "moved-away@example.com", emailVerified: true });
    await refused(0, finish, { token: stale.token }, 400, "invalid_token", "a link to an earlier address");

    await good(0, "POST", "/shop/import", { users: [{ id: "mail-mfa", email: "mail-mfa@example.com", emailVerified: true, totpSecret }] });
    const guarded = await good(0, "POST", finish, { token: (await begin("mail-mfa@example.com")).token });
    equal([guarded["status"], guarded["session"]], ["mfa_required", undefined], "an email does not replace the second factor");

    const fresh = await begin("fresh-mail@example.com", { signUp: true });
    ok(fresh.sent, "a new address gets a mail with signUp");
    equal(arr((await good(0, "GET", "/shop/users?email=fresh-mail@example.com"))["items"], "items"), [], "no user before the proof");
    const joined = await good(1, "POST", finish, { challengeToken: fresh.challenge, code: fresh.code });
    equal([joined["created"], obj(joined["user"], "user")["emailVerified"]], [true, true], "created and verified");
    const pair = [await begin("pair-mail@example.com", { signUp: true }), await begin("pair-mail@example.com", { signUp: true })];
    const both = await Promise.all(pair.map((start, node) => good(node, "POST", finish, { token: start.token })));
    equal(both.map((body) => body["created"]).sort(), [false, true], "two links of one address make one user");
    equal(userId(both[0]!), userId(both[1]!), "the same user");
    await good(0, "PUT", "/shop", { signUpEnabled: false });
    await refused(0, "/shop/email/sign-in/start", { identifier: "closed@example.com", signUp: true }, 403, "sign_up_disabled", "sign-up is off");
    await good(0, "PUT", "/shop", { signUpEnabled: true });
  });

  await step("user pools: passkeys work on more domains, each only with its own, until the domain is removed", async () => {
    const tenantOrigin = "https://login.tenant.example.org";
    const domain = "tenant.example.org";
    const session = sessionOf(await signUp("shop", "domains@example.com"));
    await refused(0, "/shop/passkeys/start", { accessToken: session.access, rpId: domain }, 404, "passkey_domain_not_found", "not added yet");
    equal((await call(0, "PUT", `/shop/passkey-domains/${domain}`, { rpName: "Tenant", origins: ["https://evil.example.com"] })).status, 400, "an origin outside the domain");
    for (const node of [0, 1]) await good(node, "PUT", `/shop/passkey-domains/${domain}`, { rpName: "Tenant", origins: [tenantOrigin] });
    equal(arr((await good(1, "GET", "/shop/passkey-domains"))["items"], "items"), [{ rpId: domain, rpName: "Tenant", origins: [tenantOrigin] }], "listed once");
    equal(code(await call(0, "PUT", "/shop/passkey-domains/shop.example.com", { rpName: "Shop", origins: [origin] })), "main_passkey_domain", "the main domain belongs to the settings");
    const passkey = Passkey.create(domain, tenantOrigin);
    const start = await good(0, "POST", "/shop/passkeys/start", { accessToken: session.access, rpId: domain });
    equal(obj(obj(start["publicKey"], "publicKey")["rp"], "rp"), { id: domain, name: "Tenant" }, "the browser is told the domain");
    equal((await good(1, "POST", "/shop/passkeys/finish", { accessToken: session.access, challengeToken: start["challengeToken"], ...passkey.attest(obj(start["publicKey"], "publicKey")) }))["rpId"], domain, "added");
    const mainStart = await good(0, "POST", "/shop/passkeys/start", { accessToken: session.access });
    await refused(0, "/shop/passkeys/finish", { accessToken: session.access, challengeToken: mainStart["challengeToken"], ...Passkey.create(domain, tenantOrigin).attest(obj(mainStart["publicKey"], "publicKey")) }, 401, "invalid_passkey", "a tenant passkey for the main domain");
    const use = async (rpId?: string): Promise<HttpResponse> => {
      const begun = await good(0, "POST", "/shop/passkeys/sign-in/start", rpId === undefined ? {} : { rpId });
      return call(1, "POST", "/shop/passkeys/sign-in/finish", { challengeToken: begun["challengeToken"], ...passkey.assert(obj(begun["publicKey"], "publicKey")) });
    };
    equal((await use(domain)).status, 200, "signs in on its domain");
    equal(code(await use()), "invalid_passkey", "not on the main domain");
    const pending = await good(0, "POST", "/shop/passkeys/sign-in/start", { rpId: domain });
    await good(0, "DELETE", `/shop/passkey-domains/${domain}`);
    await refused(1, "/shop/passkeys/sign-in/finish", { challengeToken: pending["challengeToken"], ...passkey.assert(obj(pending["publicKey"], "publicKey")) }, 404, "passkey_domain_not_found", "a step that began before the removal");
    await good(0, "PUT", "/moved/passkey-domains/a.example.org", { rpName: "A", origins: ["https://a.example.org"] });
    await good(0, "PUT", "/moved", { passkeys: { rpId: "a.example.org", rpName: "A", origins: ["https://a.example.org"] } });
    equal(arr((await good(1, "GET", "/moved/passkey-domains"))["items"], "items"), [], "a domain that becomes the main one leaves the list");
  });

  await step("user pools: an export with secrets keeps the recovery codes, and a user shows how many are left", async () => {
    const session = sessionOf(await signUp("shop", "codes@example.com"));
    const secret = str((await good(0, "POST", "/shop/totp/start", { accessToken: session.access }))["secret"], "secret");
    const codes = arr((await good(0, "POST", "/shop/totp/confirm", { accessToken: session.access, code: totp(secret, -1) }))["recoveryCodes"], "recoveryCodes").map(String);
    secrets.push(secret, ...codes);
    const spend = async (pool: string, recovery: string): Promise<JsonObject> => {
      const challenge = obj((await signIn(pool, "codes@example.com"))["challenge"], "challenge");
      return obj((await good(1, "POST", `/${pool}/sign-in/mfa`, { challengeToken: challenge["token"], code: recovery }))["user"], "user");
    };
    equal((await spend("shop", codes[0]!))["recoveryCodesLeft"], 7, "one used");
    let cursor = "";
    let row: JsonObject | undefined;
    do {
      const page = await good(0, "GET", `/shop/export/secrets?limit=100${cursor === "" ? "" : `&cursor=${encodeURIComponent(cursor)}`}`);
      row ??= (arr(page["users"], "users") as JsonObject[]).find((user) => user["email"] === "codes@example.com");
      cursor = String(page["nextCursor"] ?? "");
    } while (cursor !== "" && row === undefined);
    equal(arr(row!["recoveryCodeHashes"], "recoveryCodeHashes").length, 7, "the hashes are exported");
    equal((await good(0, "POST", "/other/import", { users: [row] }))["created"], 1, "imported");
    equal((await spend("other", codes[1]!))["recoveryCodesLeft"], 6, "a recovery code works after the move");
    const challenge = obj((await signIn("other", "codes@example.com"))["challenge"], "challenge");
    await refused(0, "/other/sign-in/mfa", { challengeToken: challenge["token"], code: codes[0]! }, 401, "invalid_code", "a used one does not come back");
  });
}
