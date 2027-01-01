import { randomBytes, randomUUID } from "node:crypto";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { arr, equal, field, num, obj, ok, str, type JsonObject } from "./assert.ts";
import { ClusterNode } from "./cluster.ts";
import { expectJson, expectStatus, HttpClient, type HttpResponse } from "./http.ts";
import { linkToken, waitForMail } from "./mail.ts";
import type { Tenant } from "./tenant.ts";
import { reservePorts, resolveDotnetRoot, resolveServerBinary, serverLimits, startLimitMs } from "./server.ts";

const repoRoot = path.resolve(import.meta.dirname, "..", "..");
const runnerDir = path.join(repoRoot, "src", "TerraScale.Functions.Runner", "bin", "Release", "net11.0");

export const roundTripHandlers = ["roundTrip", "whoami", "spin", "sleep", "grow", "fail", "reject", "restart", "restartLater", "host"] as const;

export function resolveRunner(): string {
  const fromEnv = process.env["TS_FN_RUNNER_BIN"];
  const binary = fromEnv !== undefined && fromEnv.length > 0 ? path.resolve(fromEnv) : path.join(runnerDir, "ts-fn-runner");
  ok(fs.existsSync(binary), `ts-fn-runner is missing at ${binary}; run "dotnet build TerraScale.slnx -c Release" or set TS_FN_RUNNER_BIN`);
  return binary;
}

export async function until<T>(label: string, timeoutMs: number, probe: () => Promise<T | undefined>): Promise<T> {
  const deadline = Date.now() + timeoutMs;
  let last: unknown;
  while (Date.now() < deadline) {
    try {
      const value = await probe();
      if (value !== undefined) return value;
    } catch (error) {
      last = error;
    }
    await new Promise((resolve) => setTimeout(resolve, 250));
  }
  throw new Error(`timed out waiting for ${label}${last instanceof Error ? `: ${last.message}` : ""}`);
}

export type FunctionsNode = {
  readonly node: ClusterNode;
  readonly http: HttpClient;
  readonly internal: HttpClient;
  readonly peerSecret: string;
  readonly mailDir: string;
  readonly dataDir: string;
  launcherPid(): number | undefined;
  readonly ownerEmail: string;
  readonly port: number;
  waitReady(): Promise<void>;
  stop(): Promise<void>;
};

export type FunctionsPair = { readonly nodes: readonly [FunctionsNode, FunctionsNode]; stop(): Promise<void> };

type Placed = { readonly region: string; readonly binary?: string | undefined };

export async function startFunctionsPair(name: string, extraEnv: Readonly<Record<string, string>> = {}, placed: readonly [Placed, Placed] = [{ region: "local" }, { region: "local" }]): Promise<FunctionsPair> {
  const shared = fs.mkdtempSync(path.join(os.tmpdir(), `terrascale-${name}-pair-e2e-`));
  const [p1, i1, p2, i2] = (await reservePorts(4)).ports;
  ok(p1 !== undefined && i1 !== undefined && p2 !== undefined && i2 !== undefined, "four reserved ports");
  const names = [`${name}-1`, `${name}-2`] as const;
  const file = (label: string, value: string): string => {
    const target = path.join(shared, label);
    fs.writeFileSync(target, value, { mode: 0o600 });
    return target;
  };
  const peerSecret = `functions-peer-${randomBytes(24).toString("hex")}`;
  const env = {
    TS_MASTER_KEY_FILE: file("master_key", `functions-master-${randomBytes(24).toString("hex")}`), TS_PEER_SECRET_FILE: file("peer_secret", peerSecret),
    TS_PEERS_FILE: file("peers.json", JSON.stringify([[names[0], i1, placed[0].region], [names[1], i2, placed[1].region]].map(([nodeId, internalHttpPort, region]) => ({ nodeId, region, host: "127.0.0.1", internalHttpPort })))),
    TS_REPLICATION_INTERVAL_MS: "250", TS_PLATFORM_SPLIT: "true", TS_TENANCY_AUTHORITY_NODE: names[0], TS_OIDC_ISSUER: `http://127.0.0.1:${p1}`,
    TS_PLATFORM_OWNER_EMAIL: `fn-owner-${randomUUID().slice(0, 8)}@terrascale.test`, ...extraEnv,
  };
  const started = await Promise.allSettled([startFunctionsNode(names[0], env, { peerSecret, port: p1, internalPort: i1, ...placed[0] }), startFunctionsNode(names[1], env, { peerSecret, port: p2, internalPort: i2, ...placed[1] })]);
  const stop = async (): Promise<void> => {
    await Promise.all(started.map((result) => (result.status === "fulfilled" ? result.value.stop() : undefined)));
    fs.rmSync(shared, { recursive: true, force: true });
  };
  const [first, second] = started;
  if (first.status === "rejected" || second.status === "rejected") {
    await stop();
    throw first.status === "rejected" ? first.reason : (second as PromiseRejectedResult).reason;
  }
  return { nodes: [first.value, second.value], stop };
}

export async function startFunctionsNode(name: string, extraEnv: Readonly<Record<string, string>> = {}, member?: Placed & { readonly peerSecret: string; readonly port: number; readonly internalPort: number }): Promise<FunctionsNode> {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), `terrascale-${name}-e2e-`));
  const [port, internalPort] = member === undefined ? (await reservePorts(2)).ports : [member.port, member.internalPort];
  ok(port !== undefined && internalPort !== undefined, "two reserved ports");
  const peerSecret = member?.peerSecret ?? `functions-peer-${randomBytes(24).toString("hex")}`;
  const secretFile = path.join(root, "peer_secret");
  fs.writeFileSync(secretFile, peerSecret, { mode: 0o600 });
  const dataDir = path.join(root, member === undefined ? "data" : `data-${randomUUID()}`);
  const mailDir = path.join(root, "mail");
  fs.mkdirSync(dataDir);
  fs.mkdirSync(mailDir);
  const dotnetRoot = resolveDotnetRoot();
  const pressureFile = path.join(root, "memory.pressure");
  fs.writeFileSync(pressureFile, "some avg10=0.00 avg60=0.00 avg300=0.00 total=0\nfull avg10=0.00 avg60=0.00 avg300=0.00 total=0\n");
  const ownerEmail = extraEnv["TS_PLATFORM_OWNER_EMAIL"] ?? `fn-owner-${randomUUID().slice(0, 8)}@terrascale.test`;
  const node = new ClusterNode(member?.binary ?? resolveServerBinary(), dotnetRoot, {
    name, region: member?.region ?? "local", port, internalPort, dataDir,
    env: {
      TS_INTERNAL_PORT: String(internalPort), TS_INTERNAL_BIND: "127.0.0.1", TS_PEER_SECRET_FILE: secretFile,
      TS_FUNCTIONS: "1", TS_FUNCTIONS_RUNNER: resolveRunner(), TS_FUNCTIONS_TEST_ENGINE: "1", TS_FUNCTIONS_WARM_START: "1",
      TS_FUNCTIONS_PRESSURE_PATH: pressureFile, TS_FUNCTIONS_CAPACITY_TEST: "1", TS_FUNCTIONS_GUARD_WINDOW_SECONDS: "5", TS_FUNCTIONS_GUARD_RESTORE_SECONDS: "5",
      TS_FUNCTIONS_GUARD_P95_FLOOR_MS: "1000", TS_FUNCTIONS_GUARD_P99_FLOOR_MS: "1000",
      TS_SMTP_CAPTURE_DIR: mailDir, TS_PLATFORM_OWNER_EMAIL: ownerEmail,
      TS_METRICS_FLUSH_INTERVAL_SECONDS: "1", TS_REQUEST_OVERAGE_INVOICING: "preview",
      TS_STRIPE_WEBHOOK_SECRET: serverLimits.stripeWebhookSecret, TS_STRIPE_PRICE_PRO: serverLimits.stripeProPriceId,
      TS_STRIPE_PRICE_HOBBY: serverLimits.stripeHobbyPriceId, TS_STRIPE_PRICE_ENTERPRISE: serverLimits.stripeEnterprisePriceId,
      TS_AUTH_RATE_LIMIT_PER_MINUTE: String(serverLimits.authRateLimitPerMinute),
      ...extraEnv,
    },
  });
  node.start();
  const internal = new HttpClient(str(node.internalUrl, "internal url"));
  const waitReady = async (): Promise<void> => {
    await node.waitReady(startLimitMs);
    await until("functions to be ready", 120_000, async () => {
      const metrics = expectJson(await internal.get("/internal/metrics", { headers: { "x-terrascale-peer-secret": peerSecret } }), 200, "metrics");
      const pool = metrics["functions"] as JsonObject | undefined;
      const capacity = metrics["functionsCapacity"] as JsonObject | undefined;
      return pool?.["ready"] === true && capacity?.["ready"] === true ? true : undefined;
    });
  };
  try {
    await waitReady();
  } catch (error) {
    console.log(`  --- log of ${name} ---\n${node.logs.dump()}`);
    await node.stop();
    throw error;
  }
  return {
    node, http: new HttpClient(node.url), internal, peerSecret, mailDir, dataDir, ownerEmail, port, waitReady,
    launcherPid: () => (node.pid === undefined ? undefined : descendants(node.pid).find((pid) => commandOf(pid).includes(" launch "))),
    async stop() {
      await node.stop();
      fs.rmSync(root, { recursive: true, force: true });
    },
  };
}

export type Session = { readonly token: string; readonly userId: string; readonly email: string };

export async function signInByMail(httpClient: HttpClient, mailDir: string, email: string): Promise<Session> {
  const seen = new Set(fs.readdirSync(mailDir));
  expectStatus(await httpClient.post("/auth/login/magic", { email }), 202, `magic link for ${email}`);
  const mail = await waitForMail(mailDir, email, "Sign in to TerraScale", seen, 10_000);
  const signedIn = expectJson(await httpClient.post("/auth/login/magic/verify", { token: linkToken(mail, "/login/magic") }), 200, `sign in ${email}`);
  return { token: str(signedIn["token"], "token"), userId: str(field(signedIn, "user.id", "user"), "user id"), email };
}

export async function allowFunctions(httpClient: HttpClient, ownerToken: string, tenant: Tenant, addToKeys = true): Promise<void> {
  const token = tenant.userToken;
  const tenantId = str(expectJson(await httpClient.get("/auth/me", { token }), 200, "me")["id"], "user id");
  const gate = "/projects/00000000000000000000000001/auth/features/functions";
  expectStatus(await httpClient.send("PUT", gate, { token: ownerToken, json: { enabled: false } }), 204, "functions stay off for everyone else");
  expectStatus(await httpClient.send("PUT", gate, { token: ownerToken, json: { tenantId, enabled: true } }), 204, "allow functions for one owner");
  if (!addToKeys) return;
  const keys = `/projects/${tenant.projectId}/keys`;
  for (const key of arr(expectJson(await httpClient.get(keys, { token }), 200, "keys")["items"], "keys")) {
    expectJson(await httpClient.post(`${keys}/${str(obj(key, "key")["id"], "key id")}/functions-access`, {}, { token }), 200, "add functions to a key made before");
  }
}

export type Part = { readonly name: string; readonly bytes: Uint8Array; readonly contentType?: string; readonly role?: string };

export function multipart(parts: readonly Part[]): { body: Uint8Array; contentType: string } {
  const boundary = `ts-${randomUUID()}`;
  const chunks: Buffer[] = [];
  for (const part of parts) {
    const headers = [`Content-Disposition: form-data; name="${part.name}"`, `Content-Type: ${part.contentType ?? "application/octet-stream"}`];
    if (part.role !== undefined) headers.push(`X-TerraScale-Role: ${part.role}`);
    chunks.push(Buffer.from(`--${boundary}\r\n${headers.join("\r\n")}\r\n\r\n`), Buffer.from(part.bytes), Buffer.from("\r\n"));
  }
  chunks.push(Buffer.from(`--${boundary}--\r\n`));
  return { body: Buffer.concat(chunks), contentType: `multipart/form-data; boundary=${boundary}` };
}

export function manifest(handlers: readonly string[], extra: JsonObject = {}): Uint8Array {
  return Buffer.from(JSON.stringify({ language: "javascript", sdkVersion: "test", handlers: handlers.map((name) => ({ name, trigger: "call" })), ...extra }));
}

export async function uploadVersion(httpClient: HttpClient, token: string, projectId: string, fn: string, manifestBytes: Uint8Array, message = "e2e"): Promise<HttpResponse> {
  return uploadModule(httpClient, token, projectId, fn, manifestBytes, `export default {}; // ${randomUUID()}`, message);
}

export async function uploadModule(httpClient: HttpClient, token: string, projectId: string, fn: string, manifestBytes: Uint8Array, code: string, message = "e2e"): Promise<HttpResponse> {
  const { body, contentType } = multipart([
    { name: "manifest", bytes: manifestBytes, contentType: "application/json" },
    { name: "build/index.js", bytes: Buffer.from(code), contentType: "text/javascript", role: "module" },
    { name: "message", bytes: Buffer.from(message), contentType: "text/plain" },
  ]);
  return httpClient.send("POST", `/projects/${projectId}/functions/${fn}/versions`, { token, body, contentType });
}

export async function deployReady(httpClient: HttpClient, token: string, projectId: string, fn: string, handlers: readonly string[], extra: JsonObject = {}): Promise<{ id: string; number: number }> {
  const uploaded = expectJson(await uploadVersion(httpClient, token, projectId, fn, manifest(handlers, extra)), 201, `upload ${fn}`);
  const id = str(uploaded["id"], "version id");
  const ready = await until(`${fn} version ready`, 60_000, async () => {
    const version = expectJson(await httpClient.get(`/projects/${projectId}/functions/${fn}/versions/${id}`, { token }), 200, "version");
    ok(version["state"] !== "rejected", `version is not rejected: ${JSON.stringify(version["diagnostics"])}`);
    return version["state"] === "ready" ? version : undefined;
  });
  return { id, number: Number(ready["number"]) };
}

export async function activate(httpClient: HttpClient, token: string, projectId: string, fn: string, version: string, environment = "production"): Promise<JsonObject> {
  return expectJson(await httpClient.post(`/projects/${projectId}/functions/${fn}/environments/${environment}/activate`, { version }, { token }), 200, `activate ${fn} ${version}`);
}

export async function callWhenAdmitted(httpClient: HttpClient, token: string, projectId: string, fn: string, handler: string, args: unknown): Promise<HttpResponse> {
  const deadline = Date.now() + 30_000;
  for (;;) {
    const answer = await call(httpClient, token, projectId, fn, handler, args);
    const busy = answer.status === 503 && (answer.body as JsonObject | undefined)?.["code"] === "functions_busy";
    if (!busy || Date.now() > deadline) return answer;
    await new Promise((resolve) => setTimeout(resolve, 1_000 * Math.max(1, Number(answer.headers.get("retry-after") ?? "1"))));
  }
}

export function call(httpClient: HttpClient, token: string, projectId: string, fn: string, handler: string, args: unknown, headers: Readonly<Record<string, string>> = {}, signal?: AbortSignal): Promise<HttpResponse> {
  return signal === undefined
    ? httpClient.send("POST", `/projects/${projectId}/functions/${fn}/handlers/${handler}/call`, { token, json: args, headers })
    : fetch(`${httpClient.baseUrl}/projects/${projectId}/functions/${fn}/handlers/${handler}/call`, {
      method: "POST", headers: { ...headers, authorization: `Bearer ${token}`, "content-type": "application/json" }, body: JSON.stringify(args), signal,
    }).then(async (response) => {
      const text = await response.text();
      return { status: response.status, headers: response.headers, text, body: text.length > 0 ? JSON.parse(text) as unknown : undefined };
    });
}

async function monthlyRequests(httpClient: HttpClient, tenant: Tenant): Promise<number> {
  return num(expectJson(await httpClient.get(`/projects/${tenant.projectId}/usage`, { token: tenant.userToken }), 200, "project usage")["monthlyRequests"], "monthlyRequests");
}

export async function settled(httpClient: HttpClient, tenant: Tenant, expected?: number): Promise<number> {
  const deadline = Date.now() + 15_000;
  let last = -1;
  let since = Date.now();
  for (;;) {
    const now = await monthlyRequests(httpClient, tenant);
    if (now !== last) {
      last = now;
      since = Date.now();
    }
    ok(expected === undefined || now <= expected, `counted ${now} requests, more than the expected ${expected}`);
    const quiet = Date.now() - since >= 8_000;
    const over = Date.now() >= deadline;
    if (expected === undefined ? quiet : now === expected && (quiet || over)) return now;
    ok(!over, expected === undefined ? `the usage still changes after 15 seconds: ${now}` : `counted ${now} requests after 15 seconds, fewer than the expected ${expected}`);
    await new Promise((resolve) => setTimeout(resolve, 500));
  }
}

function commandOf(pid: number): string {
  try {
    return fs.readFileSync(`/proc/${pid}/cmdline`, "utf8").split("\0").join(" ");
  } catch {
    return "";
  }
}

function parentOf(pid: number): number | undefined {
  try {
    const stat = fs.readFileSync(`/proc/${pid}/stat`, "utf8");
    return Number(stat.slice(stat.lastIndexOf(")") + 2).split(" ")[1]);
  } catch {
    return undefined;
  }
}

export function descendants(root: number): number[] {
  const all = fs.readdirSync("/proc").filter((name) => /^\d+$/.test(name)).map(Number);
  const found: number[] = [];
  const frontier = [root];
  while (frontier.length > 0) {
    const parent = frontier.pop();
    for (const pid of all) {
      if (parentOf(pid) === parent && !found.includes(pid)) {
        found.push(pid);
        frontier.push(pid);
      }
    }
  }
  return found;
}

export function innerPid(pid: number): number | undefined {
  try {
    const line = fs.readFileSync(`/proc/${pid}/status`, "utf8").split("\n").find((l) => l.startsWith("NSpid:"));
    const values = line?.slice(6).trim().split(/\s+/).map(Number) ?? [];
    return values.at(-1);
  } catch {
    return undefined;
  }
}

export function runnerOf(node: FunctionsNode, reportedPid: number): number | undefined {
  const root = node.launcherPid();
  if (root === undefined) return undefined;
  return descendants(root).find((pid) => innerPid(pid) === reportedPid && pid !== root);
}
