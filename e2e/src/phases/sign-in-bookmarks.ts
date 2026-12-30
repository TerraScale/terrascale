import { createHmac, randomBytes } from "node:crypto";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { arr, equal, obj, ok, str } from "../assert.ts";
import { ClusterNode } from "../cluster.ts";
import type { Context } from "../context.ts";
import { expectJson, expectStatus, HttpClient, type HttpResponse } from "../http.ts";
import { linkToken, waitForMail } from "../mail.ts";
import { Passkey } from "../passkey.ts";
import type { Step } from "../runner.ts";
import { reservePorts, resolveDotnetRoot, resolveServerBinary } from "../server.ts";
import { buildWasmFixture, deployWasmRelease, parseJsonReply, sendToApp } from "../wasm-fixtures.ts";
import { configureTenantDatabases, waitForRoute, writeRouteFile } from "./wasm-apps.ts";
import { SocialProviders } from "../social-providers.ts";

const password = "correct-horse-battery-staple";

type Way = readonly [label: string, signIn: () => Promise<HttpResponse>];

const cookiesOf = (response: HttpResponse): Map<string, string> =>
  new Map(response.headers.getSetCookie().map((line) => line.split(";")[0] ?? "").map((pair) => [pair.slice(0, pair.indexOf("=")), pair.slice(pair.indexOf("=") + 1)]));

const cookieHeader = (cookies: ReadonlyMap<string, string>): string => [...cookies].map(([name, value]) => `${name}=${value}`).join("; ");

function totp(secret: string): string {
  const alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
  const bits = [...secret].map((letter) => alphabet.indexOf(letter)).filter((value) => value >= 0).map((value) => value.toString(2).padStart(5, "0")).join("");
  const key = Buffer.from((bits.match(/.{8}/g) ?? []).map((byte) => Number.parseInt(byte, 2)));
  const counter = Buffer.alloc(8);
  counter.writeBigUInt64BE(BigInt(Math.floor(Date.now() / 30_000)));
  const digest = createHmac("sha1", key).update(counter).digest();
  const at = (digest.at(-1) ?? 0) & 0x0f;
  return String((digest.readUInt32BE(at) & 0x7fffffff) % 1_000_000).padStart(6, "0");
}

export async function signInBookmarksPhase(_ctx: Context, step: Step): Promise<void> {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), "terrascale-sign-in-"));
  const nodes: ClusterNode[] = [];
  const providers = await SocialProviders.start(root, `${randomBytes(4).toString("hex")}@example.com`);
  try {
    await runSignIns(root, nodes, providers, step);
  } finally {
    await Promise.all(nodes.map((node) => node.stop()));
    providers.stop();
    fs.rmSync(root, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 });
  }
}

async function runSignIns(root: string, nodes: ClusterNode[], providers: SocialProviders, step: Step): Promise<void> {
  const [p1, i1, p2, i2] = (await reservePorts(4)).ports;
  ok(p1 !== undefined && i1 !== undefined && p2 !== undefined && i2 !== undefined, "four reserved ports");
  const peersFile = path.join(root, "peers.json");
  fs.writeFileSync(peersFile, JSON.stringify([
    { nodeId: "gru-1", region: "gru", host: "127.0.0.1", internalHttpPort: i1 },
    { nodeId: "gru-2", region: "gru", host: "127.0.0.1", internalHttpPort: i2 },
  ]));
  await writeRouteFile(root, []);
  const mailDir = path.join(root, "mail");
  fs.mkdirSync(mailDir);
  const env = {
    ...providers.env,
    TS_MASTER_KEY: randomBytes(24).toString("hex"),
    TS_PEER_SECRET: randomBytes(24).toString("hex"),
    TS_INTERNAL_BIND: "127.0.0.1",
    TS_PEERS_FILE: peersFile,
    TS_APPS_DOMAIN: "localhost",
    TS_APP_ROUTES_FILE: path.join(root, "app-routes.json"),
    TS_OIDC_ISSUER: "http://sign-in.test",
    TS_SMTP_CAPTURE_DIR: mailDir,
    TS_AUTH_RATE_LIMIT_PER_MINUTE: "6000",
    TS_TENANCY_AUTHORITY_NODE: "gru-1",
  };
  const makeNode = (name: string, port: number, internalPort: number): HttpClient => {
    const dataDir = path.join(root, name);
    fs.mkdirSync(dataDir);
    const node = new ClusterNode(resolveServerBinary(), resolveDotnetRoot(), { name, region: "gru", port, internalPort, dataDir, env: { ...env, TS_INTERNAL_PORT: String(internalPort) } });
    nodes.push(node);
    return new HttpClient(node.url);
  };
  const h1 = makeNode("gru-1", p1, i1);
  const h2 = makeNode("gru-2", p2, i2);

  await step("boot two nodes of one region with a stand-in for Google and GitHub", async () => {
    nodes.forEach((node) => node.start());
    await Promise.all(nodes.map((node) => node.waitReady(90_000)));
  });

  const seen = new Set<string>();
  const newEmail = (label: string): string => `${label}-${randomBytes(4).toString("hex")}@example.com`;
  const signUp = async (email: string): Promise<string> =>
    str(expectJson(await h1.post("/auth/register", { email, password, name: "Sign In" }), 201, "sign up")["token"], "token");
  const form = (route: string, fields: Readonly<Record<string, string>>, cookies: ReadonlyMap<string, string> = new Map()): Promise<HttpResponse> =>
    h1.form(route, { next: "/app", ...fields }, { headers: { origin: h1.baseUrl, cookie: cookieHeader(cookies) }, redirect: "manual" });

  const check = async (ways: readonly Way[]): Promise<void> => {
    const wrong: string[] = [];
    for (const [label, signIn] of ways) {
      const answer = await signIn();
      const cookies = cookiesOf(answer);
      const session = cookies.get("ts_session");
      ok(session !== undefined && session.length > 0, `${label} sets the session cookie (${answer.status} ${answer.text.slice(0, 200)})`);
      const [scope, bookmark] = decodeURIComponent(cookies.get("ts_bookmark") ?? "").split("|");
      if (scope === undefined || bookmark === undefined || !bookmark.startsWith("gru-1:")) {
        wrong.push(`${label}: no bookmark cookie`);
        continue;
      }
      const next = await h2.get("/login?next=%2Fapp", { headers: { cookie: cookieHeader(cookies), accept: "text/html" }, redirect: "manual" });
      if (next.status !== 302 || next.headers.get("location") !== "/app") {
        wrong.push(`${label}: the next page on the other node says ${next.status} ${next.headers.get("location") ?? "signed out"}`);
      }
      const read = await h2.get("/auth/me", { token: session, headers: { "x-terrascale-bookmark": bookmark } });
      if (read.status !== 200 || read.headers.get("x-terrascale-bookmark-status") !== "reached") {
        wrong.push(`${label}: its bookmark gives ${read.status} ${read.headers.get("x-terrascale-bookmark-status") ?? "none"}`);
      }
    }
    ok(wrong.length === 0, `every way to sign in gives the next page a bookmark (${wrong.join("; ")})`);
  };

  const social = async (provider: string): Promise<HttpResponse> => {
    const started = await h1.get(`/auth/social/${provider}/start?returnUrl=%2Fapp`, { redirect: "manual" });
    equal(started.status, 302, `${provider} start`);
    const state = str(new URL(str(started.headers.get("location"), "provider address")).searchParams.get("state"), "state");
    const answer = await h1.get(`/auth/social/${provider}/callback?code=stand-in&state=${encodeURIComponent(state)}`, { headers: { cookie: cookieHeader(cookiesOf(started)) }, redirect: "manual" });
    equal(answer.status, 302, `${provider} callback: ${answer.text.slice(0, 300)}`);
    equal(answer.headers.get("location"), "/app", `${provider} returns to the console`);
    return answer;
  };
  const requestCode = async (email: string): Promise<string> => {
    expectJson(await h1.post("/auth/login/code", { email }), 202, "request code");
    return str(/Sign-in code:\s*([0-9]{6})/.exec((await waitForMail(mailDir, email, "sign-in code", seen, 10_000)).text)?.[1], "sign-in code");
  };
  const requestLink = async (email: string): Promise<string> => {
    expectJson(await h1.post("/auth/login/magic", { email }), 202, "request link");
    return linkToken(await waitForMail(mailDir, email, "Sign in to TerraScale", seen, 10_000), "/login/magic");
  };

  await step("social sign-in, first and again, gives the next page a bookmark that the other node accepts", async () => {
    await check([
      ["Google, new account", () => social("google")],
      ["Google, known account", () => social("google")],
      ["GitHub, new account", () => social("github")],
      ["GitHub, known account", () => social("github")],
    ]);
  });

  const email = newEmail("plain");
  const apiEmail = newEmail("plain-api");
  const keyEmail = newEmail("passkey");
  const mfaEmail = newEmail("mfa");
  let passkey: Passkey | undefined;
  let recovery: string[] = [];
  await step("accounts with a passkey and with a second factor", async () => {
    await Promise.all([email, apiEmail].map(signUp));
    passkey = await Passkey.register(h1, await signUp(keyEmail), password);
    const token = await signUp(mfaEmail);
    const setup = expectJson(await h1.send("POST", "/auth/mfa/setup", { token }), 200, "second factor setup");
    recovery = arr(setup["recoveryCodes"], "recovery codes").map((code) => str(code, "recovery code"));
    expectJson(await h1.post("/auth/mfa/confirm", { code: totp(str(setup["secret"], "secret")) }, { token }), 200, "second factor confirmed");
  });

  const answerPasskey = async (options: Promise<HttpResponse>): Promise<ReturnType<Passkey["answer"]>> => {
    ok(passkey !== undefined, "passkey");
    return passkey.answer(expectJson(await options, 200, "passkey sign-in options"));
  };

  await step("every sign-in page of the console gives the next page a bookmark that the other node accepts", async () => {
    await check([
      ["sign-up page", () => form("/register", { name: "Page", email: newEmail("page"), password })],
      ["password page", () => form("/login", { email, password })],
      ["email code page", async () => form("/login/code", { step: "verify", email, code: await requestCode(email) })],
      ["magic link page", async () => form("/login/magic", { token: await requestLink(email) })],
      ["second factor page", async () => form("/login/mfa", { code: str(recovery.pop(), "recovery code") }, cookiesOf(await form("/login", { email: mfaEmail, password })))],
      ["passkey page", async () => h1.post("/login/passkey/verify", { next: "/app", ...await answerPasskey(h1.post("/login/passkey/options", { email: keyEmail }, { headers: { origin: h1.baseUrl } })) }, { headers: { origin: h1.baseUrl } })],
    ]);
  });

  await step("every sign-in address of the API that sets the session cookie also sets the bookmark", async () => {
    await check([
      ["POST /auth/register", () => h1.post("/auth/register", { email: newEmail("api"), password, name: "Api" })],
      ["POST /auth/login", () => h1.post("/auth/login", { email: apiEmail, password })],
      ["POST /auth/login/code/verify", async () => h1.post("/auth/login/code/verify", { email: apiEmail, code: await requestCode(apiEmail) })],
      ["POST /auth/login/magic/verify", async () => h1.post("/auth/login/magic/verify", { token: await requestLink(apiEmail) })],
      ["POST /auth/mfa/challenge", async () => {
        const challenge = expectJson(await h1.post("/auth/login", { email: mfaEmail, password }), 200, "second factor asked");
        return h1.post("/auth/mfa/challenge", { challengeToken: str(challenge["challengeToken"], "challenge"), code: str(recovery.pop(), "recovery code") });
      }],
      ["POST /auth/passkeys/login/verify", async () => h1.post("/auth/passkeys/login/verify", await answerPasskey(h1.post("/auth/passkeys/login/options", { email: keyEmail })))],
    ]);
  });

  await step("a session of a moment ago sends a large body to the other node", async () => {
    const body = { name: "large", description: "d".repeat(60_000) };
    for (let i = 0; i < 10; i++) {
      const answer = await h1.post("/auth/register", { email: newEmail(`large${i}`), password, name: "Large" });
      const session = str(expectJson(answer, 201, "sign up")["token"], "token");
      const bookmark = str(answer.headers.get("x-terrascale-bookmark"), "bookmark");
      const byHeader = await h2.post("/projects", body, { token: session, headers: { "x-terrascale-bookmark": bookmark } });
      ok(byHeader.status !== 401, `sign-up ${i}: ${byHeader.status} ${byHeader.text.slice(0, 200)}`);
      expectStatus(await h2.post("/projects", body, { token: `${session}x`, headers: { "x-terrascale-bookmark": bookmark } }), 401, "a session that does not exist");
    }
  });

  let app: { readonly token: string; readonly projectId: string; readonly bytes: Buffer } | undefined;
  await step("an app uploaded to one node is released on the other at once, and registration on one node signs the visitor in on the other", async () => {
    const owner = expectJson(await h1.post("/auth/login", { email: apiEmail, password }), 200, "sign in app owner");
    const token = str(owner["token"], "app owner token");
    const project = expectJson(await h1.post("/projects", { name: "app_bookmarks" }, { token }), 201, "create bookmark project");
    const projectId = str(project["id"], "project id");
    const { bytes } = await buildWasmFixture("go");
    app = { token, projectId, bytes };
    const deployed = await deployWasmRelease(h1, token, projectId, "visitor", bytes, {
      abi: 2, name: "visitor", wire: "json", instances: "long-lived",
    }, { releaseOn: h2 });
    await Promise.all([h1, h2].map((http) => waitForRoute(http.baseUrl, deployed.url, "/health", deployed.version, 90_000)));
    const visitor = newEmail("visitor");
    const registered = await sendToApp(h1.baseUrl, deployed.url, "POST", "/_auth/register", {
      body: new URLSearchParams({ email: visitor, password }).toString(),
      headers: { "Content-Type": "application/x-www-form-urlencoded" },
    });
    equal(registered.status, 303, "app registration redirects");
    const pairs = (registered.headers["set-cookie"] ?? []).map(line => line.split(";")[0] ?? "");
    ok(pairs.some(pair => pair.startsWith("ts-local-app-bookmark=")), "app registration sets a bookmark");
    const page = await sendToApp(h2.baseUrl, deployed.url, "GET", "/", { headers: { Cookie: pairs.join("; ") } });
    equal(obj(parseJsonReply(page, 200, "app landing page")["user"], "signed-in visitor")["email"], visitor, "app session reaches the second node");
  });

  await step("an app reads the only database of a tenant, whatever its name, while the other node is down", async () => {
    ok(app !== undefined, "the app of the step before");
    const { token, projectId, bytes } = app;
    await configureTenantDatabases(h1, token, projectId, "orders");
    const { version } = await deployWasmRelease(h1, token, projectId, "tenants", bytes, {
      abi: 2, name: "tenants", wire: "json", instances: "long-lived",
      databases: { tenant: { tenant: true, access: "write" } },
      routes: [{ host: "*.club.example", path: "/", tenant: "subdomain" }],
    });
    await writeRouteFile(root, [{ host: "*.club.example", projectId, app: "tenants", tenant: "subdomain" }]);
    const alpha = new URL("http://alpha.club.example");
    await waitForRoute(h1.baseUrl, alpha, "/health", version, 90_000);
    parseJsonReply(await sendToApp(h1.baseUrl, alpha, "POST", "/tenant", {
      body: JSON.stringify({ id: "first", data: { title: "first order" } }),
      headers: { "Content-Type": "application/json" },
    }), 200, "tenant write with both nodes up");
    await nodes[1]?.stop();
    let answer = await sendToApp(h1.baseUrl, alpha, "GET", "/tenant");
    for (const deadline = Date.now() + 15_000; answer.status !== 200 && Date.now() < deadline;) {
      await new Promise((resolve) => setTimeout(resolve, 250));
      answer = await sendToApp(h1.baseUrl, alpha, "GET", "/tenant");
    }
    const page = parseJsonReply(answer, 200, "tenant page with one node down");
    equal(obj(page["tenant"], "tenant")["externalId"], "alpha", "tenant of the subdomain");
    equal(arr(obj(page["page"], "notes")["items"], "notes").length, 1, "the tenant database answers");
  });
}
