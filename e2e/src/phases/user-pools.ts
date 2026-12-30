import { spawn } from "node:child_process";
import { createHash, createHmac, createPublicKey, verify } from "node:crypto";
import fs from "node:fs";
import { createServer } from "node:http";
import os from "node:os";
import path from "node:path";
import { arr, equal, obj, ok, str, type JsonObject } from "../assert.ts";
import { CdnStandIn } from "../cdn-stand-in.ts";
import type { Context } from "../context.ts";
import { expectJson, type HttpResponse } from "../http.ts";
import { Passkey } from "../passkey.ts";
import type { Step } from "../runner.ts";
import { serverFeatures } from "../server.ts";
import { SocialProviders } from "../social-providers.ts";
import { delay, startStrongCluster, waitFor } from "../strong-cluster.ts";
import { createTenant } from "../tenant.ts";

const identityHashes = [
  ["sha256", "correct horse battery", "AQAAAAEAACcQAAAAEGa3yV2RWyGdjWeqbf7UCnQmRDZxSu4mahesXcUgH2uS2uv1E3lZAKQ2Y4aksiA89w=="],
  ["sha256-accents", "senha çom acentos ✓ 9", "AQAAAAEAACcQAAAAEIS/yjoAlknFZ//0yVzXDv6L9g2kjKHEYZbdg8TDFmvaAhQ22C5LqNjbORUUUprzew=="],
  ["sha512", "correct horse battery", "AQAAAAIAAYagAAAAED4Z+SN3FEgrI0ornab02PldKTIaT9LXYxYBpO0ai+DLMd4MmnwduQFRZ8KX3ASqgw=="],
  ["sha512-accents", "senha çom acentos ✓ 9", "AQAAAAIAAYagAAAAENEFMNPkRkLvaOW3u/Sdkt3cAnz1vXLjB5zJ//vyByp3FUvaUvcAYzL6giVK1LqRBg=="],
  ["v2", "correct horse battery", "AEaktsObQyXqvn1tZrdSczgqUUSugcXk1x1IYWjEvYOaZT0HYxrtje6BpAkGPyUtng=="],
  ["v2-long", "é".repeat(200) + "x9".repeat(156), "ANBX0OiSznRL9TJpAoUvuNfDXsst2OsQ4ac1h3LVPK+5uo/o9Qw11qwkrfl/ezpc2Q=="],
  ["v3-sha1", "correct horse battery", "AQAAAAAAACcQAAAAEK27i9nKEmGdzIZcd/KwHGoefeMZYLlJq7OdgByDc9t3gGqkwU4RKiTxuSvj9ayCLw=="],
  ["argon2id", "correct horse battery", "$argon2id$v=19$m=65536,t=3,p=1$MDEyMzQ1Njc4OWFiY2RlZg$ALrFYrQHh1KWaC4LgENojgm+lPzqMm6ZqmLQ7bREBPw"],
] as const;

const password = "correct horse battery";
const origin = "https://shop.example.com";
const totpSecret = "JBSWY3DPEHPK3PXPJBSWY3DPEHPK3PXP";

const totp = (secret: string, offset = 0): string => {
  const alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
  const bits = [...secret].map((c) => alphabet.indexOf(c).toString(2).padStart(5, "0")).join("");
  const key = Buffer.from((bits.match(/.{8}/g) ?? []).map((byte) => Number.parseInt(byte, 2)));
  const counter = Buffer.alloc(8);
  counter.writeBigUInt64BE(BigInt(Math.floor(Date.now() / 30_000) + offset));
  const mac = createHmac("sha1", key).update(counter).digest();
  const at = mac[19]! & 15;
  return String((mac.readUInt32BE(at) & 0x7fffffff) % 1_000_000).padStart(6, "0");
};

const code = (res: HttpResponse): string => String((res.body as { code?: string } | undefined)?.code ?? "");
const answer = (res: HttpResponse): string => JSON.stringify({ status: res.status, ...(res.body as object), requestId: undefined });

export async function userPoolsPhase(_: Context, step: Step): Promise<void> {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), "terrascale-pools-"));
  const social = await SocialProviders.start(dir, "visitor@example.com");
  const cdn = await CdnStandIn.start();
  const edge = { TS_EDGE_READ_SIGNING_KEY: serverFeatures.edgeReadSigningKey, TS_CF_ZONE_ID: serverFeatures.cloudflareZoneId, TS_CF_PURGE_TOKEN: serverFeatures.cloudflarePurgeToken, TS_CF_PURGE_API_BASE_URL: `${cdn.baseUrl}/pools` };
  const cluster = await startStrongCluster(["gru", "gru"], undefined, { ...edge, HTTPS_PROXY: social.env["HTTPS_PROXY"]!, https_proxy: social.env["https_proxy"]!, SSL_CERT_FILE: social.env["SSL_CERT_FILE"]!, TS_WEBHOOKS_ALLOW_LOOPBACK: "true" });
  const { clients, tenant } = cluster;
  const secrets: string[] = [];
  let rotated = { at: 0, kid: "" };

  const call = (node: number, method: string, route: string, json?: unknown, token = tenant.key): Promise<HttpResponse> =>
    clients[node]!.send(method, `/projects/${tenant.projectId}/user-pools${route}`, { token, ...(json === undefined ? {} : { json }), timeoutMs: 40_000 });
  const good = async (node: number, method: string, route: string, json?: unknown): Promise<JsonObject> => {
    const res = await call(node, method, route, json);
    return expectJson(res, 200, `${method} ${route}`);
  };
  const sessionOf = (body: JsonObject): { id: string; access: string; refresh: string } => {
    const session = obj(body["session"], "session");
    const tokens = { id: str(session["sessionId"], "sessionId"), access: str(session["accessToken"], "accessToken"), refresh: str(session["refreshToken"], "refreshToken") };
    secrets.push(tokens.access, tokens.refresh);
    return tokens;
  };
  const signUp = (pool: string, email: string, node = 0): Promise<JsonObject> => good(node, "POST", `/${pool}/sign-up`, { email, password });
  const signIn = (pool: string, identifier: string, node = 0, secret: string = password): Promise<JsonObject> => good(node, "POST", `/${pool}/sign-in`, { identifier, password: secret });
  const userId = (body: JsonObject): string => str(obj(body["user"], "user")["id"], "user.id");
  const refused = async (node: number, route: string, json: unknown, status: number, reason: string, label: string): Promise<void> => {
    const res = await call(node, "POST", route, json);
    equal(`${res.status} ${code(res)}`, `${status} ${reason}`, label);
  };
  const oneWinner = async (label: string, attempts: Promise<HttpResponse>[], loser: string): Promise<HttpResponse> => {
    const results = await Promise.all(attempts);
    const winners = results.filter((res) => res.status === 200);
    equal(winners.length, 1, `${label}: ${results.map((res) => `${res.status} ${code(res)}`).join(", ")}`);
    ok(results.every((res) => res.status === 200 || code(res) === loser), `${label}: losers answer ${loser}, got ${results.map(code).join(", ")}`);
    return winners[0]!;
  };

  try {
    await step("user pools: created on one server, used on the other, and hidden from every database route", async () => {
      const settings = { displayName: "Shop", passkeys: { rpId: "shop.example.com", rpName: "Shop", origins: [origin] }, redirectUris: [`${origin}/back`], providers: { google: { clientId: "own-google", clientSecret: "own-google-secret" } } };
      secrets.push("own-google-secret");
      const [shop] = await Promise.all([good(0, "PUT", "/shop", settings), good(1, "PUT", "/other", { passkeys: { rpId: "other.example.com", rpName: "Other", origins: ["https://other.example.com"] } }), good(0, "PUT", "/moved", {})]);
      ok(!JSON.stringify(shop).includes("own-google-secret"), "no provider secret is returned");
      equal(obj(shop["providers"], "providers"), { google: "own-google" }, "client IDs are shown");
      equal(arr((await good(1, "GET", ""))["items"], "items").length, 3, "pools listed on the other server");
      for (const node of [0, 1]) {
        const listed = expectJson(await clients[node]!.get(`/projects/${tenant.projectId}/databases`, { token: tenant.key }), 200, "databases");
        ok(!JSON.stringify(listed).includes("ts_user_pool"), "pools are not in the database list");
        ok(!(await clients[node]!.get(`/projects/${tenant.projectId}/database-directory?q=ts_user`, { token: tenant.key })).text.includes("ts_user_pool"), "pools are not in the directory");
        for (const route of ["/databases/ts_user_pool_shop", "/databases/ts_user_pool_shop/collections", "/databases/ts_user_pool_shop/export", "/databases/ts_user_pool_shop/collections/users/documents", "/databases/ts%5Fuser_pool_shop/collections/users/documents"]) {
          equal((await clients[node]!.get(`/projects/${tenant.projectId}${route}`, { token: tenant.key })).status, 404, `project route ${route}`);
          equal((await clients[node]!.get(route, { token: tenant.key })).status, 404, `short route ${route}`);
        }
        equal((await clients[node]!.post(`/projects/${tenant.projectId}/databases/ts_user_pool_shop/collections/users/query`, {}, { token: tenant.key })).status, 404, "query");
        equal((await clients[node]!.post(`/projects/${tenant.projectId}/databases/ts_user_pool_shop/transactions`, { operations: [] }, { token: tenant.key })).status, 404, "transaction");
      }
      equal((await clients[0]!.post(`/projects/${tenant.projectId}/databases`, { name: "ts_user_pool_fake" }, { token: tenant.key })).status, 400, "the prefix is reserved");
    });

    await step("user pools: their answers are never cached, and a sign-up clears nothing at Cloudflare", async () => {
      const route = `/projects/${tenant.projectId}/databases/ts_user_pool_shop/collections/users/documents`;
      for (const node of [0, 1]) {
        for (const headers of [CdnStandIn.signed(tenant.projectId, route), { authorization: `Bearer ${tenant.key}` }]) {
          const reply = await clients[node]!.get(route, { headers });
          ok(reply.status === 404 && !reply.headers.has("cache-tag") && !reply.headers.has("cloudflare-cdn-cache-control"), `a pool is not cached: ${reply.status}`);
        }
      }
      await signUp("shop", "uncached@example.com");
      await new Promise((resolve) => setTimeout(resolve, 2_500));
      equal(cdn.purges.flatMap((purge) => purge.tags).filter((tag) => tag.includes("ts_user_pool")), [], "tags cleared for a user pool");
    });

    await step("user pools: no change of a pool reaches an event stream or a webhook of the project", async () => {
      const received: string[] = [];
      const receiver = createServer((req, res) => {
        let body = "";
        req.on("data", (chunk: Buffer) => (body += chunk.toString()));
        req.on("end", () => {
          received.push(body);
          res.end("ok");
        });
      });
      await new Promise<void>((resolve) => receiver.listen(0, "127.0.0.1", resolve));
      const port = (receiver.address() as { port: number }).port;
      const base = `/projects/${tenant.projectId}`;
      const streams = await Promise.all(cluster.nodes.map(async (node) => {
        const abort = new AbortController();
        const response = await fetch(`${node.url}${base}/events`, { headers: { authorization: `Bearer ${tenant.key}` }, signal: abort.signal });
        equal(response.status, 200, "project events");
        const stream = { text: "", stop: () => abort.abort() };
        void (async () => {
          for await (const chunk of response.body!) stream.text += Buffer.from(chunk as Uint8Array).toString();
        })().catch(() => undefined);
        return stream;
      }));
      try {
        const hook = await clients[0]!.post(`${base}/webhooks`, { url: `http://127.0.0.1:${port}/hook`, events: ["document.created", "document.updated", "document.deleted"] }, { token: tenant.key });
        const hooked = hook.status === 201;
        await delay(500);
        await signUp("shop", "events@example.com");
        await signIn("shop", "events@example.com", 1);
        expectJson(await clients[0]!.post("/databases/plain/collections", { name: "control", mode: "schemaless" }, { token: tenant.key }), 201, "control collection");
        expectJson(await clients[0]!.post("/databases/plain/collections/control/documents", { marker: "seen-by-everyone" }, { token: tenant.key }), 201, "control document");
        await waitFor("the control document on every stream", 15_000, async () => ok(streams.every((stream) => stream.text.includes("seen-by-everyone")), "control"));
        if (hooked) await waitFor("the control document at the webhook", 30_000, async () => ok(received.some((body) => body.includes("seen-by-everyone") || body.includes("control")), "webhook control"));
        for (const text of [...streams.map((stream) => stream.text), ...received]) {
          for (const leak of ["ts_user_pool", "password_hash", "events@example.com", "nonce", "mfa_"]) ok(!text.includes(leak), `a pool change with ${leak} reached the project`);
        }
        ok(hooked, `webhook ${hook.status} ${hook.text}`);
        await clients[0]!.delete(`${base}/webhooks/${str((hook.body as JsonObject)["id"] ?? obj((hook.body as JsonObject)["webhook"], "webhook")["id"], "id")}`, { token: tenant.key });
      } finally {
        for (const stream of streams) stream.stop();
        receiver.close();
      }
    });

    await step("user pools: a key reaches only its project and its scopes", async () => {
      const keyOf = async (body: object): Promise<string> =>
        str(expectJson(await clients[0]!.post(`/projects/${tenant.projectId}/keys`, { name: "k", ...body }, { token: tenant.userToken }), 201, "key")["secret"], "secret");
      const [signInKey, readKey, databaseKey, tenantKey, stranger] = await Promise.all([
        keyOf({ scopes: ["auth:sign-in"] }), keyOf({ scopes: ["auth:users:read"] }), keyOf({ scopes: ["db:read", "db:write", "db:admin"] }), keyOf({ projectDatabases: false }), createTenant(clients[0]!, "stranger", "plain", true),
      ]);
      await signUp("shop", "scopes@example.com");
      const expected: [string, string, string, unknown, number][] = [
        [signInKey, "POST", "/shop/sign-in", { identifier: "scopes@example.com", password }, 200], [signInKey, "GET", "/shop/users", undefined, 403], [signInKey, "GET", "/shop/export", undefined, 403],
        [signInKey, "PUT", "/shop", {}, 403], [signInKey, "PUT", "/shop/passkey-domains/x.example.com", { rpName: "X", origins: ["https://x.example.com"] }, 403], [readKey, "POST", "/shop/account/sessions", { accessToken: "x" }, 403], [signInKey, "POST", "/shop/import", { users: [] }, 403], [readKey, "GET", "/shop/users", undefined, 200], [readKey, "POST", "/shop/users", { email: "x@example.com" }, 403],
        [readKey, "GET", "/shop/export/secrets", undefined, 403], [readKey, "POST", "/shop/sign-in", { identifier: "a", password }, 403], [databaseKey, "GET", "/shop/users", undefined, 403], [databaseKey, "GET", "", undefined, 403],
        [tenantKey, "GET", "/shop/users", undefined, 404], [stranger.key, "GET", "/shop/users", undefined, 403], [stranger.key, "POST", "/shop/sign-in", { identifier: "scopes@example.com", password }, 403],
      ];
      await waitFor("keys on every server", 10_000, async () => {
        for (const node of [0, 1]) equal((await call(node, "GET", "/shop", undefined, signInKey)).status, 200, "sign-in key");
      });
      for (const [key, method, route, json, status] of expected) {
        for (const node of [0, 1]) equal((await call(node, method, route, json, key)).status, status, `${method} ${route} on server ${node}`);
      }
      const own = await clients[1]!.get(`/projects/${stranger.projectId}/user-pools/shop/users`, { token: stranger.key });
      equal(`${own.status} ${code(own)}`, "404 user_pool_not_found", "the same pool name in another project is another pool");
    });

    await step("user pools: the same email in two pools is two users, and no token crosses", async () => {
      const [first, second] = await Promise.all([signUp("shop", "Twin@Example.com"), good(1, "POST", "/other/sign-up", { email: "twin@example.com", password: "another long secret" })]);
      ok(userId(first) !== userId(second), "two users");
      await refused(0, "/other/sign-in", { identifier: "twin@example.com", password }, 401, "invalid_credentials", "the password of one pool in the other");
      const tokens = sessionOf(first);
      await refused(1, "/other/sessions/verify", { accessToken: tokens.access }, 401, "invalid_session", "access token in another pool");
      await refused(1, "/other/sessions/refresh", { refreshToken: tokens.refresh }, 401, "invalid_session", "refresh token in another pool");
      equal((await call(0, "GET", `/other/users/${userId(first)}`)).status, 404, "user ID in another pool");
      const token = str(obj(first["verification"], "verification")["token"], "token");
      await refused(0, "/other/email/verify", { token }, 400, "invalid_token", "mail token in another pool");
      equal(obj((await good(1, "POST", "/shop/sessions/verify", { accessToken: tokens.access }))["user"], "user")["email"], "twin@example.com", "its own pool accepts it on the other server");
    });

    await step("user pools: concurrent sign-ups of one email on two servers give one user", async () => {
      for (let round = 0; round < 6; round++) {
        await oneWinner(`round ${round}`, [0, 1, 0, 1].map((node) => call(node, "POST", "/shop/sign-up", { email: `race-${round}@example.com`, password })), "email_taken");
        equal(arr((await good(round % 2, "GET", `/shop/users?email=RACE-${round}@example.com`))["items"], "items").length, 1, "one user");
      }
    });

    await step("user pools: real ASP.NET Identity v2 and v3 and Go Argon2id hashes, authenticator, recovery codes and passkeys are imported, upgraded once, and repeats are safe", async () => {
      const passkey = Passkey.create("shop.example.com", origin);
      const recovery = "ABCDE-FGHJK";
      const users = [
        ...identityHashes.map(([name, , hash]) => ({ id: `legacy-${name}`, email: `${name}@legacy.example.com`, emailVerified: true, passwordHash: hash, createdAt: "2024-05-01T10:00:00Z" })),
        { id: "3f0b9a0e-6f0e-7000-8000-000000000001", username: "+5541999990000", passwordHash: identityHashes[0][2], totpSecret, recoveryCodeHashes: [createHash("sha256").update("ABCDEFGHJK").digest("hex")], passkeys: [{ credentialId: passkey.id, publicKeyCose: passkey.cose }] },
        { email: "short@legacy.example.com", passwordHash: "AQAAAAIAAYagAAAAEA==" },
        { email: "huge@legacy.example.com", passwordHash: "$argon2id$v=19$m=4194304,t=9,p=1$c29tZXNhbHQ$aaaa" },
      ];
      const first = await good(0, "POST", "/shop/import", { users });
      equal([first["created"], first["failed"]], [9, 2], `import ${JSON.stringify(first)}`);
      equal((await good(1, "POST", "/shop/import", { users, updateExisting: true }))["unchanged"], 9, "a repeat changes nothing");
      await Promise.all(identityHashes.map(async ([name], i) => refused(i % 2, "/shop/sign-in", { identifier: `${name}@legacy.example.com`, password: "not the password" }, 401, "invalid_credentials", name)));
      await Promise.all(identityHashes.map(async ([name, secret], i) => equal(userId(await signIn("shop", `${name}@legacy.example.com`, i % 2, secret)), `legacy-${name}`, name)));
      const exported = arr((await good(0, "GET", "/shop/export/secrets?limit=100"))["users"], "users").map((user) => obj(user, "user"));
      await refused(0, "/shop/sign-in", { identifier: "nobody@example.com", password: "x".repeat(513) }, 400, "password_too_long", "the limit is the same for everyone");
      for (const [name, secret] of identityHashes) {
        ok(str(exported.find((user) => user["id"] === `legacy-${name}`)?.["passwordHash"], "hash").startsWith("$argon2id$"), `${name} is upgraded`);
        await signIn("shop", `${name}@legacy.example.com`, 1, secret);
      }
      equal((await good(0, "POST", "/shop/import", { users: users.slice(0, 8), updateExisting: true }))["unchanged"], 8, "an upgraded hash is never replaced");
      const challenge = obj((await signIn("shop", "+5541999990000"))["challenge"], "challenge");
      const finished = await good(1, "POST", "/shop/sign-in/mfa", { challengeToken: challenge["token"], code: recovery });
      equal(userId(finished), "3f0b9a0e-6f0e-7000-8000-000000000001", "imported recovery code");
      const start = await good(0, "POST", "/shop/passkeys/sign-in/start", {});
      equal(userId(await good(1, "POST", "/shop/passkeys/sign-in/finish", { challengeToken: start["challengeToken"], ...passkey.assert(obj(start["publicKey"], "publicKey")) })), "3f0b9a0e-6f0e-7000-8000-000000000001", "imported passkey");
    });

    await step("user pools: unknown, wrong, disabled and locked accounts look alike in answer and time", async () => {
      const disabled = await signUp("shop", "disabled@example.com");
      await good(0, "POST", `/shop/users/${userId(disabled)}/disable`, {});
      await signUp("shop", "present@example.com");
      await good(0, "POST", "/shop/import", { users: [{ email: "old@legacy.example.com", passwordHash: identityHashes[2][2] }] });
      const names = { unknown: "nobody@example.com", wrong: "present@example.com", legacy: "old@legacy.example.com", disabled: "disabled@example.com" } as const;
      const times: Record<string, number[]> = {};
      const answers = new Set<string>();
      for (let i = 0; i < 5; i++) {
        for (const [kind, identifier] of Object.entries(names)) {
          const started = performance.now();
          const res = await call(0, "POST", "/shop/sign-in", { identifier, password: kind === "disabled" ? password : "not the password" });
          (times[kind] ??= []).push(performance.now() - started);
          answers.add(answer(res));
        }
      }
      equal(answers.size, 1, `one answer for all: ${[...answers].join(" | ")}`);
      const fastest = Object.values(times).map((values) => Math.min(...values));
      ok(Math.max(...fastest) < Math.min(...fastest) * 1.35, `similar time ${JSON.stringify(Object.fromEntries(Object.entries(times).map(([kind, values]) => [kind, Math.round(Math.min(...values))])))}`);
      const [known, unknown] = [await call(0, "POST", "/shop/password/forgot", { identifier: "present@example.com" }), await call(1, "POST", "/shop/password/forgot", { identifier: "nobody@example.com" })];
      equal([known.status, unknown.status], [200, 200], "forgot password has one status");
      ok((known.body as JsonObject)["delivery"] !== undefined && (unknown.body as JsonObject)["delivery"] === undefined, "only the server learns which address gets a mail");
      const locked = new Set<string>();
      for (const identifier of ["present@example.com", "nobody@example.com"]) {
        let last: HttpResponse | undefined;
        for (let i = 0; i < 7; i++) last = await call(i % 2, "POST", "/shop/sign-in", { identifier, password: "not the password" });
        ok(Number(last!.headers.get("retry-after")) > 600, "Retry-After");
        locked.add(answer(last!));
      }
      equal(locked.size, 1, "a locked account and an unknown one answer the same");
      ok([...locked][0]!.includes("sign_in_locked"), `locked: ${[...locked][0]}`);
      await refused(1, "/shop/sign-in", { identifier: "present@example.com", password }, 429, "sign_in_locked", "the right password does not pass a lock, on any server");
    });

    await step("user pools: an IPv6 network counts as one address, strangers do not lock out a visitor who is signed in, and a reset lifts the lock", async () => {
      await good(0, "POST", "/shop/users", { email: "locks@example.com", emailVerified: true, username: "locks", password });
      const from = (ip: string, secret = password, identifier = "locks@example.com"): Promise<HttpResponse> => call(0, "POST", "/shop/sign-in", { identifier, password: secret, client: { ip } });
      equal((await from("198.51.100.7")).status, 200, "signed in at home");
      for (let i = 0; i < 10; i++) equal(code(await from(`2001:db8:0:1::${i + 1}`, "not the password")), "invalid_credentials", "failure");
      equal(code(await from("2001:db8:0:1::ffff")), "sign_in_locked", "another address of the same network");
      await Promise.all([2, 3, 4, 5].map(async (net) => {
        for (let i = 0; i < 10; i++) await from(`2001:db8:0:${net}::${i + 1}`, "not the password");
      }));
      equal(code(await from("203.0.113.9")), "sign_in_locked", "50 failures lock the identifier for new networks");
      equal((await from("198.51.100.7")).status, 200, "a network with a live session is not locked out");
      for (let i = 0; i < 10; i++) await from("203.0.113.10", "not the password", "locks");
      equal(code(await from("203.0.113.10", password, "locks")), "sign_in_locked", "the username is locked for this address");
      const delivery = obj((await good(0, "POST", "/shop/password/forgot", { identifier: "locks" }))["delivery"], "delivery");
      await good(1, "POST", "/shop/password/reset", { token: delivery["token"], newPassword: "a reset lifts the locks", client: { ip: "203.0.113.10" } });
      for (const identifier of ["locks", "locks@example.com"]) equal((await from("203.0.113.10", "a reset lifts the locks", identifier)).status, 200, `${identifier} after the reset`);
    });

    await step("user pools: only who proves both the account and the address gets an account, also through an import, a changed address or a later reset", async () => {
      const addPasskey = async (access: string): Promise<Passkey> => {
        const passkey = Passkey.create("shop.example.com", origin);
        const start = await good(0, "POST", "/shop/passkeys/start", { accessToken: access });
        await good(1, "POST", "/shop/passkeys/finish", { accessToken: access, challengeToken: start["challengeToken"], ...passkey.attest(obj(start["publicKey"], "publicKey")) });
        return passkey;
      };
      const withPasskey = async (passkey: Passkey): Promise<HttpResponse> => {
        const start = await good(0, "POST", "/shop/passkeys/sign-in/start", {});
        return call(0, "POST", "/shop/passkeys/sign-in/finish", { challengeToken: start["challengeToken"], ...passkey.assert(obj(start["publicKey"], "publicKey")) });
      };
      const squatted = await signUp("shop", "squatted@example.com");
      const stranger = sessionOf(squatted);
      const planted = await addPasskey(stranger.access);
      const row = { email: "squatted@example.com", emailVerified: true, passwordHash: identityHashes[1][2], totpSecret };
      const importRow = async (user: object, updateExisting = true, replaceUnverified = false): Promise<unknown[]> => {
        const result = obj(arr((await good(0, "POST", "/shop/import", { users: [user], updateExisting, replaceUnverified }))["rows"], "rows")[0], "row");
        return [result["status"], result["code"]];
      };
      equal(await importRow(row, false), ["unchanged", "unverified_account_exists"], "an import that changes nothing says so");
      equal(await importRow({ ...row, emailVerified: false }), ["failed", "unverified_account_exists"], "an unverified row does not join the account");
      equal(await importRow(row), ["failed", "unverified_account_exists"], "nor does a verified row, without a decision");
      equal(await importRow({ ...row, id: userId(squatted), name: "Updated" }), ["updated", "email_not_marked_verified"], "its ID updates the account");
      equal((await good(0, "GET", `/shop/users/${userId(squatted)}`))["emailVerified"], false, "but does not verify it");
      equal(await importRow({ ...row, emailVerified: false }, true, true), ["failed", "unverified_account_exists"], "an unverified row never replaces an account");
      equal(await importRow(row, true, true), ["created", "unverified_account_replaced"], "a verified row replaces the account when asked to");
      equal(await importRow(row), ["unchanged", undefined], "the repeat changes nothing");
      await refused(1, "/shop/sessions/verify", { accessToken: stranger.access }, 401, "invalid_session", "the stranger's session");
      await refused(1, "/shop/sign-in", { identifier: "squatted@example.com", password }, 401, "invalid_credentials", "the stranger's password");
      equal(code(await withPasskey(planted)), "invalid_passkey", "the stranger's passkey");
      equal((await signIn("shop", "squatted@example.com", 1, identityHashes[1][1]))["status"], "mfa_required", "the imported password and second factor");

      ok(userId(await signIn("shop", "squatted@example.com", 0, identityHashes[1][1]).then(async (body) => good(0, "POST", "/shop/sign-in/mfa", { challengeToken: obj(body["challenge"], "challenge")["token"], code: totp(totpSecret) }))) !== userId(squatted), "the owner gets a new ID");
      await good(0, "POST", "/shop/sign-up", { username: "+5541988880000", password });
      equal(await importRow({ username: "+5541988880000", name: "Someone else", passwordHash: identityHashes[0][2] }), ["failed", "username_taken"], "a row does not join a stranger's username");

      const waiting = await signUp("shop", "waiting@example.com");
      const kept = await addPasskey(sessionOf(waiting).access);
      const mail = str(obj(waiting["verification"], "verification")["token"], "token");
      await refused(0, "/shop/email/verify", { token: mail }, 403, "account_proof_required", "a click by the owner of the address");
      await refused(0, "/shop/email/verify", { token: mail, accessToken: stranger.access }, 403, "account_proof_required", "an ended session");
      await refused(0, "/shop/email/verify", { token: mail, password: "not the password" }, 403, "wrong_password", "a wrong password");
      equal((await good(0, "PATCH", `/shop/users/${userId(waiting)}`, { email: "stranger@example.com" }))["pendingEmail"], "stranger@example.com", "the stranger asks for another address");
      const reset = obj((await good(0, "POST", "/shop/password/forgot", { identifier: "waiting@example.com" }))["delivery"], "delivery");
      const taken = await good(0, "POST", "/shop/password/reset", { token: reset["token"], newPassword: "the owner of the address" });
      equal([taken["email"], taken["pendingEmail"]], ["waiting@example.com", undefined], "a reset forgets the pending address");
      equal((await good(0, "POST", "/shop/email/verification", { identifier: "waiting@example.com" }))["delivery"], undefined, "nothing is sent to it");
      equal(code(await withPasskey(kept)), "invalid_passkey", "a passkey from before the reset");

      const owner = await signUp("shop", "before@example.com");
      equal((await good(1, "POST", "/shop/email/verify", { token: str(obj(owner["verification"], "verification")["token"], "token"), password }))["emailVerified"], true, "the password proves the account");
      const session = sessionOf(await signIn("shop", "before@example.com"));
      const secret = str((await good(0, "POST", "/shop/totp/start", { accessToken: session.access }))["secret"], "secret");
      await good(0, "POST", "/shop/totp/confirm", { accessToken: session.access, code: totp(secret, -1) });
      secrets.push(secret);
      const patched = await good(0, "PATCH", `/shop/users/${userId(owner)}`, { email: "after@example.com", emailVerified: false });
      equal(code(await call(0, "PATCH", `/shop/users/${userId(owner)}`, { emailVerified: true })), "email_change_pending", "it must be clear which address was verified");
      equal([patched["email"], patched["emailVerified"], patched["pendingEmail"]], ["before@example.com", true, "after@example.com"], "the earlier address stays until the new one is verified");
      equal((await good(0, "POST", "/shop/password/forgot", { identifier: "after@example.com" }))["delivery"], undefined, "no reset for a pending address");
      equal(obj((await good(0, "POST", "/shop/password/forgot", { identifier: "before@example.com" }))["delivery"], "delivery")["to"], "before@example.com", "a reset goes to the earlier one");
      const rightful = await signUp("shop", "after@example.com");
      await good(0, "DELETE", `/shop/users/${userId(rightful)}`);
      const changed = obj((await good(0, "POST", "/shop/email/verification", { identifier: "before@example.com" }))["delivery"], "delivery");
      equal(changed["to"], "after@example.com", "the verification goes to the pending address");
      await refused(0, "/shop/email/verify", { token: changed["token"] }, 403, "account_proof_required", "the new address alone");
      const moved = await good(0, "POST", "/shop/email/verify", { token: changed["token"], accessToken: session.access });
      equal([moved["email"], moved["emailVerified"], moved["pendingEmail"]], ["after@example.com", true, undefined], "the new address replaces the earlier one");
      const authenticatedAt = async (access: string): Promise<unknown> => obj((await good(1, "POST", "/shop/sessions/verify", { accessToken: access }))["session"], "session")["authenticatedAt"];
      const signedInAt = await authenticatedAt(session.access);
      const next = sessionOf(await good(0, "POST", "/shop/password/change", { accessToken: session.access, currentPassword: password, newPassword: "another long secret" }));
      equal(await authenticatedAt(next.access), signedInAt, "a password change is no new sign-in for a user with a second factor");
      const again = obj((await good(0, "POST", "/shop/password/forgot", { identifier: "after@example.com" }))["delivery"], "delivery");
      equal((await good(0, "POST", "/shop/password/reset", { token: again["token"], newPassword: password }))["mfaEnabled"], true, "a reset of a verified address keeps the second factor");
      equal((await signIn("shop", "after@example.com"))["status"], "mfa_required", "and still asks for it");
    });

    await step("user pools: refresh tokens rotate, a lost answer can be repeated, and reuse ends the session", async () => {
      const first = sessionOf(await signUp("shop", "rotate@example.com"));
      const together = await Promise.all([0, 1, 0, 1].map((node) => good(node, "POST", "/shop/sessions/refresh", { refreshToken: first.refresh })));
      const next = new Set(together.map((body) => str(body["refreshToken"], "refreshToken")));
      equal(next.size, 1, "concurrent refreshes agree on one next token");
      const second = [...next][0]!;
      const third = str((await good(1, "POST", "/shop/sessions/refresh", { refreshToken: second }))["refreshToken"], "refreshToken");
      secrets.push(second, third);
      await refused(0, "/shop/sessions/refresh", { refreshToken: first.refresh }, 401, "invalid_session", "reuse of an older token");
      await refused(1, "/shop/sessions/refresh", { refreshToken: third }, 401, "invalid_session", "the session ended with the reuse");
      await refused(1, "/shop/sessions/verify", { accessToken: first.access }, 401, "invalid_session", "its access token too");
      const forged = third.replace(/.$/, (last) => (last === "A" ? "B" : "A"));
      await refused(0, "/shop/sessions/refresh", { refreshToken: forged }, 401, "invalid_session", "forged");
    });

    await step("user pools: revocation, a reset and a disabled user take effect on the other server at once, and the stream tells it", async () => {
      const user = await signUp("shop", "revoke@example.com");
      const id = userId(user);
      const cursor = Number((await good(1, "GET", "/shop/revocations"))["cursor"]);
      let seen = cursor;
      const cases: [string, () => Promise<unknown>][] = [
        ["one session", async () => good(0, "DELETE", `/shop/sessions/${current.id}`)],
        ["all sessions", async () => good(0, "DELETE", `/shop/users/${id}/sessions`)],
        ["sign-out", async () => good(0, "POST", "/shop/sign-out", { refreshToken: current.refresh })],
        ["reset", async () => {
          const delivery = obj((await good(0, "POST", "/shop/password/forgot", { identifier: "revoke@example.com" }))["delivery"], "delivery");
          return good(0, "POST", "/shop/password/reset", { token: delivery["token"], newPassword: password });
        }],
        ["disable", async () => good(0, "POST", `/shop/users/${id}/disable`, {})],
      ];
      let current = sessionOf(user);
      for (const [index, [label, act]] of cases.entries()) {
        if (index > 0) current = sessionOf(await signIn("shop", "revoke@example.com", index % 2));
        await good(1, "POST", "/shop/sessions/verify", { accessToken: current.access });
        const waiting = good(1, "GET", `/shop/revocations?after=${seen}&waitSeconds=20`);
        await delay(50);
        await act();
        const acted = performance.now();
        await refused(1, "/shop/sessions/verify", { accessToken: current.access }, 401, "invalid_session", `${label} on the other server`);
        await refused(1, "/shop/sessions/refresh", { refreshToken: current.refresh }, 401, "invalid_session", `${label} refresh`);
        const page = await waiting;
        ok(performance.now() - acted < 2_000, `${label} reaches the stream within 2 s`);
        ok(arr(page["items"], "items").some((item) => obj(item, "item")["sessionId"] === current.id), `${label} is in the stream`);
        seen = Number(page["cursor"]);
      }
      equal((await call(0, "GET", "/shop/revocations?after=999999999")).body, { ...(await good(0, "GET", "/shop/revocations")), reset: true }, "an unknown cursor starts again");
    });

    await step("user pools: one-time tokens and codes work once, on whichever server they arrive", async () => {
      const user = await signUp("shop", "once@example.com");
      const verification = str(obj(user["verification"], "verification")["token"], "token");
      const { access } = sessionOf(user);
      await refused(1, "/shop/email/verify", { token: verification }, 403, "account_proof_required", "the mail alone does not prove the account");
      await oneWinner("verify email", [0, 1, 0, 1].map((node) => call(node, "POST", "/shop/email/verify", { token: verification, accessToken: access })), "invalid_token");
      const reset = str(obj((await good(0, "POST", "/shop/password/forgot", { identifier: "once@example.com" }))["delivery"], "delivery")["token"], "token");
      secrets.push(verification, reset);
      await oneWinner("reset password", [0, 1, 0, 1].map((node) => call(node, "POST", "/shop/password/reset", { token: reset, newPassword: password })), "invalid_token");
      const session = sessionOf(await signIn("shop", "once@example.com"));
      const setup = await good(0, "POST", "/shop/totp/start", { accessToken: session.access });
      const secret = str(setup["secret"], "secret");
      const recovery = arr((await good(1, "POST", "/shop/totp/confirm", { accessToken: session.access, code: totp(secret, -1) }))["recoveryCodes"], "recoveryCodes").map(String);
      secrets.push(secret, ...recovery);
      equal(recovery.length, 8, "recovery codes");
      const challenge = async (): Promise<string> => {
        const body = await signIn("shop", "once@example.com");
        equal(body["status"], "mfa_required", "second factor");
        ok(body["session"] === undefined, "no session before the second factor");
        return str(obj(body["challenge"], "challenge")["token"], "token");
      };
      const now = totp(secret);
      const challenges = await Promise.all([challenge(), challenge(), challenge()]);
      await refused(0, "/shop/sessions/verify", { accessToken: challenges[0]! }, 401, "invalid_session", "a challenge is not a session");
      await oneWinner("one code for three challenges", challenges.map((token, i) => call(i % 2, "POST", "/shop/sign-in/mfa", { challengeToken: token, code: now })), "invalid_code");
      const again = await challenge();
      await oneWinner("one challenge twice", [0, 1].map((node) => call(node, "POST", "/shop/sign-in/mfa", { challengeToken: again, code: recovery[0]! })), "invalid_token");
      const last = await challenge();
      for (let i = 0; i < 5; i++) await refused(i % 2, "/shop/sign-in/mfa", { challengeToken: last, code: "000000" }, 401, "invalid_code", `attempt ${i}`);
      await refused(0, "/shop/sign-in/mfa", { challengeToken: last, code: recovery[1]! }, 400, "invalid_token", "five attempts end the challenge");
    });

    await step("user pools: signing in always makes a new session, and a password change ends the earlier ones", async () => {
      const first = sessionOf(await signUp("shop", "fixation@example.com"));
      const second = sessionOf(await signIn("shop", "fixation@example.com", 1));
      ok(first.id !== second.id && first.refresh !== second.refresh, "a new session for each sign-in");
      await refused(0, "/shop/password/change", { accessToken: first.access, currentPassword: "wrong", newPassword: "a new long secret" }, 403, "wrong_password", "current password");
      const changed = sessionOf(await good(1, "POST", "/shop/password/change", { accessToken: first.access, currentPassword: password, newPassword: "a new long secret" }));
      ok(changed.id !== first.id, "the change makes a new session");
      for (const old of [first, second]) await refused(0, "/shop/sessions/verify", { accessToken: old.access }, 401, "invalid_session", "earlier session");
      await good(0, "POST", "/shop/sessions/verify", { accessToken: changed.access });
      for (const weak of ["short", "aaaaaaaaaaaaaa", "abcdefghijkl", "fixation@example.com"]) await refused(0, "/shop/password/change", { accessToken: changed.access, currentPassword: "a new long secret", newPassword: weak }, 400, "weak_password", weak);
    });

    await step("user pools: passkeys belong to the RP ID and origins of their pool and an answer works once", async () => {
      const session = sessionOf(await signUp("shop", "passkey@example.com"));
      const add = async (passkey: Passkey): Promise<HttpResponse> => {
        const start = await good(0, "POST", "/shop/passkeys/start", { accessToken: session.access });
        return call(1, "POST", "/shop/passkeys/finish", { accessToken: session.access, challengeToken: start["challengeToken"], name: "Phone", ...passkey.attest(obj(start["publicKey"], "publicKey")) });
      };
      equal(code(await add(Passkey.create("shop.example.com", "https://evil.example.com"))), "invalid_passkey", "another origin");
      equal(code(await add(Passkey.create("other.example.com", origin))), "invalid_passkey", "another RP ID");
      const passkey = Passkey.create("shop.example.com", origin);
      equal((await add(passkey)).status, 200, "added");
      const starts = await Promise.all(Array.from({ length: 30 }, () => call(0, "POST", "/shop/passkeys/start", { accessToken: session.access })));
      ok(starts.some((res) => code(res) === "rate_limited"), "ceremonies of one user are limited");
      const start = await good(0, "POST", "/shop/passkeys/sign-in/start", {});
      const signed = { challengeToken: start["challengeToken"], ...passkey.assert(obj(start["publicKey"], "publicKey")) };
      const winner = await oneWinner("passkey answer", [0, 1].map((node) => call(node, "POST", "/shop/passkeys/sign-in/finish", signed)), "invalid_token").catch(async (error: unknown) => {
        throw error;
      });
      equal(userId(winner.body as JsonObject), userId(await good(0, "POST", "/shop/sessions/verify", { accessToken: session.access })), "the right user");
      const other = await good(0, "POST", "/other/passkeys/sign-in/start", {});
      await refused(0, "/other/passkeys/sign-in/finish", { challengeToken: other["challengeToken"], ...passkey.assert(obj(other["publicKey"], "publicKey")) }, 401, "invalid_passkey", "another pool");
    });

    await step("user pools: a reset by the owner of an address removes what a stranger added before, and ending all sessions ends a pending second factor", async () => {
      const stranger = sessionOf(await signUp("shop", "victim@example.com"));
      const passkey = Passkey.create("shop.example.com", origin);
      const start = await good(0, "POST", "/shop/passkeys/start", { accessToken: stranger.access });
      await good(0, "POST", "/shop/passkeys/finish", { accessToken: stranger.access, challengeToken: start["challengeToken"], ...passkey.attest(obj(start["publicKey"], "publicKey")) });
      const setup = await good(0, "POST", "/shop/totp/start", { accessToken: stranger.access });
      await good(0, "POST", "/shop/totp/confirm", { accessToken: stranger.access, code: totp(str(setup["secret"], "secret")) });
      const pending = str(obj((await signIn("shop", "victim@example.com"))["challenge"], "challenge")["token"], "token");
      const delivery = obj((await good(1, "POST", "/shop/password/forgot", { identifier: "victim@example.com" }))["delivery"], "delivery");
      const victim = await good(1, "POST", "/shop/password/reset", { token: delivery["token"], newPassword: "the real owner chose this" });
      equal([victim["mfaEnabled"], victim["emailVerified"]], [false, true], "the stranger's second factor is gone");
      equal(arr((await good(0, "GET", `/shop/users/${str(victim["id"], "id")}/passkeys`))["items"], "items"), [], "the stranger's passkey is gone");
      const again = await good(0, "POST", "/shop/passkeys/sign-in/start", {});
      await refused(0, "/shop/passkeys/sign-in/finish", { challengeToken: again["challengeToken"], ...passkey.assert(obj(again["publicKey"], "publicKey")) }, 401, "invalid_passkey", "the stranger's passkey");
      await refused(1, "/shop/sign-in/mfa", { challengeToken: pending, code: totp(str(setup["secret"], "secret"), 1) }, 400, "invalid_token", "a challenge from before the reset");
      equal((await signIn("shop", "victim@example.com", 0, "the real owner chose this"))["status"], "signed_in", "the owner signs in");

      const row = { id: "ended-1", email: "ended-challenge@example.com", emailVerified: true, passwordHash: identityHashes[0][2], totpSecret, passkeys: [{ credentialId: Passkey.create("shop.example.com", origin).id, publicKeyCose: Passkey.create("shop.example.com", origin).cose }] };
      await good(0, "POST", "/shop/import", { users: [row] });
      const waiting = str(obj((await signIn("shop", "ended-challenge@example.com"))["challenge"], "challenge")["token"], "token");
      await good(1, "DELETE", "/shop/users/ended-1/sessions");
      await refused(0, "/shop/sign-in/mfa", { challengeToken: waiting, code: totp(totpSecret) }, 400, "invalid_token", "a challenge from before the end of all sessions");
      const [added] = arr((await good(0, "GET", "/shop/users/ended-1/passkeys"))["items"], "items") as JsonObject[];
      await good(0, "DELETE", `/shop/users/ended-1/passkeys/${str(added!["id"], "id")}`);
      await good(0, "DELETE", "/shop/users/ended-1/totp");
      equal(obj(arr((await good(1, "POST", "/shop/import", { users: [row], updateExisting: true }))["rows"], "rows")[0], "row")["code"], "sign_in_methods_not_imported", "the row says that the factors were left out");
      equal(arr((await good(0, "GET", "/shop/users/ended-1/passkeys"))["items"], "items"), [], "a repeated import does not bring a removed passkey back");
      equal((await good(0, "GET", "/shop/users/ended-1"))["mfaEnabled"], false, "nor a removed authenticator app");
    });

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
      const only = str(obj(arr((await mine(0, "/passkeys", { accessToken: loneSession.access }))["items"], "items")[0], "passkey")["id"], "id");
      equal(code(await web(0, "/passkeys/delete", { accessToken: loneSession.access, passkeyId: only })), "last_sign_in_method", "the only way to sign in stays");
      await add(loneSession.access);
      equal((await mine(0, "/passkeys/delete", { accessToken: loneSession.access, passkeyId: only }))["deleted"], true, "with a second passkey the first one can go");

      const data = await mine(1, "/export", { accessToken: first.access });
      equal([obj(data["user"], "user")["email"], arr(data["sessions"], "sessions").length], ["own@example.com", 1], "own data");
      ok(arr(data["events"], "events").every((item) => obj(item, "event")["userId"] === userId(created)), "own events only");
      for (const leak of ["neighbour@", "password_hash", "argon2id", "nonce", first.refresh]) ok(!JSON.stringify(data).includes(leak), `the export holds no ${leak}`);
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

    await step("user pools: a provider sign-in uses the pool's own credentials, an allowed URL and a state that works once", async () => {
      await refused(0, "/other/social/google/start", { redirectUri: `${origin}/back` }, 404, "provider_not_configured", "another pool has no credentials");
      await refused(0, "/shop/social/google/start", { redirectUri: "https://evil.example.com/back" }, 400, "redirect_uri_not_allowed", "redirect");
      const start = async (): Promise<string> => {
        const body = await good(0, "POST", "/shop/social/google/start", { redirectUri: `${origin}/back` });
        const url = new URL(str(body["authorizationUrl"], "authorizationUrl"));
        equal([url.searchParams.get("client_id"), url.searchParams.get("state"), url.searchParams.get("code_challenge_method")], ["own-google", body["state"], "S256"], "authorization URL");
        return str(body["state"], "state");
      };
      await signUp("shop", "google-visitor@example.com");
      equal(code(await call(1, "POST", "/shop/social/google/finish", { state: await start(), code: "code" })), "email_taken", "an unverified local account is not taken over");
      const local = str(obj(arr((await good(0, "GET", "/shop/users?email=google-visitor@example.com"))["items"], "items")[0], "user")["id"], "id");
      await good(0, "PATCH", `/shop/users/${local}`, { emailVerified: true });
      const state = await start();
      const winner = await oneWinner("state", [0, 1].map((node) => call(node, "POST", "/shop/social/google/finish", { state, code: "code" })), "invalid_token");
      equal(userId(winner.body as JsonObject), local, "linked to the verified account");
    });

    await step("user pools: users are managed, linked to tenants, exported and moved to another pool", async () => {
      const created = await good(0, "POST", "/shop/users", { id: "managed-1", email: "managed@example.com", username: "managed", name: "Managed", metadata: { plan: "pro" } });
      equal([created["emailVerified"], created["hasPassword"]], [false, false], "created without a password");
      await refused(1, "/shop/users", { id: "managed-1", email: "managed-2@example.com" }, 409, "user_id_taken", "ID");
      await refused(1, "/shop/users", { username: "MANAGED" }, 409, "username_taken", "username");
      await refused(1, "/shop/users", { username: "a@b.example" }, 400, "validation_error", "a username is never an email");
      const changed = await good(1, "PATCH", "/shop/users/managed-1", { email: "managed-new@example.com", password });
      equal([changed["email"], changed["emailVerified"]], ["managed-new@example.com", false], "a new email is unverified");
      equal((await good(0, "PATCH", "/shop/users/managed-1", { emailVerified: true }))["emailVerified"], true, "marked as verified");
      equal((await call(0, "PUT", "/shop/users/managed-1/tenants/unknown", {})).status, 404, "unknown tenant");
      const project = `/projects/${tenant.projectId}`;
      expectJson(await clients[0]!.send("PUT", `${project}/tenancy`, { token: tenant.userToken, json: { personalDatabases: false, types: [{ key: "organization", label: "Organization", databases: [] }] } }), 200, "tenancy");
      const tenantOf = async (externalId: string): Promise<string> => str(expectJson(await clients[0]!.post(`${project}/tenants`, { type: "organization", externalId, displayName: externalId }, { token: tenant.userToken }), 200, "tenant")["id"], "tenant.id");
      const [mine, theirs] = [await tenantOf("mine"), await tenantOf("theirs")];
      const limited = str(expectJson(await clients[0]!.post(`${project}/keys`, { name: "one tenant", scopes: ["auth:users:read", "auth:users:write"], tenants: { mode: "selected", ids: [mine] }, projectDatabases: true }, { token: tenant.userToken }), 201, "key")["secret"], "secret");
      for (const id of [mine, theirs]) await good(0, "PUT", `/shop/users/managed-1/tenants/${id}`, { role: "member" });
      const linked = async (token?: string): Promise<unknown[]> => arr(expectJson(await call(0, "GET", "/shop/users/managed-1/tenants", undefined, token), 200, "links")["items"], "items").map((item) => obj(item, "link")["tenantId"]);
      equal(await linked(limited), [mine], "a key for one tenant sees only its link");
      equal((await call(0, "GET", `/shop/users?tenantId=${theirs}`, undefined, limited)).status, 404, "nor the users of another tenant");
      equal((await call(0, "DELETE", `/shop/users/managed-1/tenants/${theirs}`, undefined, limited)).status, 404, "nor removes another link");
      equal((await linked()).length, 2, "both links stay");
      equal((await call(0, "PUT", "/broken", { minPasswordLength: 1 })).status, 400, "settings that are not valid");
      equal((await call(0, "GET", "/broken")).status, 404, "create no pool");
      const plain = arr((await good(0, "GET", "/shop/export?limit=100"))["users"], "users");
      ok(!JSON.stringify(plain).includes("passwordHash"), "the plain export has no secret");
      const moved = (arr((await good(0, "GET", "/shop/export/secrets?limit=100"))["users"], "users") as JsonObject[]).filter((user) => user["id"] === "managed-1");
      equal((await good(1, "POST", "/other/import", { users: moved }))["created"], 1, "moved");
      equal(userId(await signIn("other", "managed-new@example.com")), "managed-1", "signs in with the same password");
      const session = sessionOf(await good(0, "POST", "/shop/sign-in", { identifier: "managed", password, client: { ip: "198.51.100.23" } }));
      const addresses = async (): Promise<unknown[]> => arr((await good(0, "GET", "/shop/events?userId=managed-1&limit=100"))["items"], "items").map((item) => obj(item, "event")["ip"]).filter((ip) => ip !== undefined && ip !== null);
      equal(await addresses(), ["198.51.100.23"], "the event names the address");
      await good(1, "DELETE", "/shop/users/managed-1");
      equal(await addresses(), [], "no address stays after the user is deleted");
      await refused(0, "/shop/sessions/verify", { accessToken: session.access }, 401, "invalid_session", "deleted user");
      equal((await call(0, "GET", "/shop/users/managed-1")).status, 404, "deleted");
      let cursor = "";
      const ids = new Set<string>();
      do {
        const page = await good(0, "GET", `/shop/users?limit=7${cursor === "" ? "" : `&cursor=${encodeURIComponent(cursor)}`}`);
        for (const item of arr(page["items"], "items")) ids.add(str(obj(item, "item")["id"], "id"));
        cursor = String(page["nextCursor"] ?? "");
      } while (cursor !== "");
      ok(ids.size > 14, `every page is read, ${ids.size} users`);
    });

    await step("user pools: access tokens verify offline with the public keys, also after a rotation", async () => {
      const session = sessionOf(await signUp("shop", "offline@example.com"));
      const valid = async (node: number): Promise<boolean> => {
        const [head, body, signature] = session.access.split(".") as [string, string, string];
        const kid = (JSON.parse(Buffer.from(head, "base64url").toString()) as { kid: string }).kid;
        const jwk = (arr((await good(node, "GET", "/shop/jwks"))["keys"], "keys") as JsonObject[]).find((key) => key["kid"] === kid);
        return jwk !== undefined && verify("sha256", Buffer.from(`${head}.${body}`), { key: createPublicKey({ key: jwk as never, format: "jwk" }), dsaEncoding: "ieee-p1363" }, Buffer.from(signature, "base64url"));
      };
      ok(await valid(1), "verified");
      equal(arr((await good(0, "POST", "/shop/keys/rotate", {}))["keys"], "keys").length, 2, "two keys");
      ok(await valid(1), "verified after the rotation");
      await good(1, "POST", "/shop/sessions/verify", { accessToken: session.access });
      const keys = arr((await good(0, "GET", "/shop/jwks"))["keys"], "keys") as JsonObject[];
      rotated = { at: Date.now(), kid: str(keys[0]!["kid"], "kid") };
    });

    await step("user pools: the Go SDK works against both servers, and its verifier follows revocations", async () => {
      const go = spawn("go", ["test", "-run", "TestUserPoolsOnRealServers", "-count=1", "-v", "."], {
        cwd: path.join(import.meta.dirname, "../../../sdk/go"),
        env: { ...process.env, CGO_ENABLED: "0", TERRASCALE_TEST_URLS: cluster.nodes.map((node) => node.url).join(","), TERRASCALE_TEST_KEY: tenant.key, TERRASCALE_TEST_PROJECT: tenant.projectId },
      });
      let output = "";
      go.stdout.on("data", (chunk: Buffer) => (output += chunk.toString()));
      go.stderr.on("data", (chunk: Buffer) => (output += chunk.toString()));
      const status = await new Promise((resolve) => go.on("close", resolve));
      ok(status === 0 && output.includes("--- PASS"), output);
    });

    await step("user pools: a pool moves to another server with its sessions, revocations and locks", async () => {
      const kept = sessionOf(await signUp("moved", "kept@example.com"));
      const ended = sessionOf(await signUp("moved", "ended@example.com"));
      await good(0, "POST", "/moved/sign-out", { refreshToken: ended.refresh });
      const { cursor } = await good(0, "GET", "/moved/revocations");
      for (const node of cluster.nodes) {
        await cluster.move("ts_user_pool_moved", node.spec.name);
        await waitFor(`moved to ${node.spec.name}`, 20_000, async () => good(1, "POST", "/moved/sessions/verify", { accessToken: kept.access }));
        await refused(0, "/moved/sessions/verify", { accessToken: ended.access }, 401, "invalid_session", "stays revoked");
        await waitFor("sign-in after the move", 20_000, async () => signIn("moved", "kept@example.com", 1));
        equal((await good(1, "GET", "/moved/revocations"))["cursor"], cursor, "the cursor stays");
      }
    });

    await step("user pools: events name no secret, logs hold none, and a pool is deleted only with its name", async () => {
      await delay(Math.max(0, rotated.at + 15_500 - Date.now()));
      const { access } = sessionOf(await signIn("shop", "offline@example.com"));
      equal((JSON.parse(Buffer.from(access.split(".")[0]!, "base64url").toString()) as { kid: string }).kid, rotated.kid, "15 seconds after the rotation new tokens use the new key");
      const events = JSON.stringify((await good(0, "GET", "/shop/events?limit=100"))["items"]);
      ok(events.includes("session.created") && events.includes("sign_in"), "events");
      const text = events + cluster.nodes.map((node) => node.logs.dump()).join("\n");
      for (const secret of [password, "not the password", "a new long secret", ...secrets]) ok(!text.includes(secret), "a secret is in the events or in a log");
      equal((await call(0, "DELETE", "/other")).status, 400, "confirm");
      equal((await call(0, "DELETE", "/other?confirm=other")).status, 200, "deleted");
      await waitFor("gone on the other server", 10_000, async () => equal((await call(1, "GET", "/other/users")).status, 404, "gone"));
    });
  } catch (error) {
    if (process.env["TS_STRONG_LOGS"] !== undefined) fs.writeFileSync(process.env["TS_STRONG_LOGS"], cluster.nodes.map((node) => node.logs.dump()).join("\n"));
    throw error;
  } finally {
    await cluster.stop();
    await cdn.close();
    social.stop();
    fs.rmSync(dir, { recursive: true, force: true });
  }
}
