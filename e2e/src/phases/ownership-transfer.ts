import { randomBytes } from "node:crypto";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { arr, equal, fail, num, obj, ok, str, type JsonObject } from "../assert.ts";
import { ClusterNode } from "../cluster.ts";
import type { Context } from "../context.ts";
import { expectJson, expectStatus, HttpClient } from "../http.ts";
import { waitForMail, type CapturedMail } from "../mail.ts";
import type { Step } from "../runner.ts";
import { upgradeToPro } from "./files-billing.ts";
import { serverLimits, PLATFORM_OWNER_EMAIL, reservePorts, resolveDotnetRoot, resolveServerBinary, startLimitMs } from "../server.ts";
import { SseStream } from "../sse.ts";

const password = "correct-horse-battery-staple";
const holdSeconds = 20;
const delay = (ms: number): Promise<void> => new Promise((resolve) => setTimeout(resolve, ms));

async function eventually<T>(label: string, timeoutMs: number, probe: () => Promise<T>, intervalMs = 200): Promise<T> {
  const deadline = Date.now() + timeoutMs;
  let last = "no attempt";
  while (Date.now() < deadline) {
    try {
      return await probe();
    } catch (error) {
      last = error instanceof Error ? error.message : String(error);
    }
    await delay(intervalMs);
  }
  throw new Error(`${label}: did not happen within ${timeoutMs}ms (${last})`);
}

function mailToken(mail: CapturedMail, route: string): string {
  const match = new RegExp(`${route}\\?token=([A-Za-z0-9_%.-]+)`).exec(mail.text);
  if (match?.[1] === undefined) {
    fail(`${mail.subject}: no ${route}?token= link`);
  }
  return decodeURIComponent(match[1]);
}

type Account = { readonly email: string; readonly token: string; readonly id: string };

export async function ownershipTransferPhase(_ctx: Context, step: Step): Promise<void> {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), "terrascale-transfer-e2e-"));
  const nodes: ClusterNode[] = [];
  try {
    await runTransfer(root, nodes, step);
  } finally {
    await Promise.all(nodes.map((node) => node.stop()));
    fs.rmSync(root, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 });
  }
}

async function runTransfer(root: string, nodes: ClusterNode[], step: Step): Promise<void> {
  const binary = resolveServerBinary();
  const dotnetRoot = resolveDotnetRoot();
  const secretsDir = path.join(root, "secrets");
  fs.mkdirSync(secretsDir, { recursive: true });
  const writeSecret = (name: string, value: string): string => {
    const file = path.join(secretsDir, name);
    fs.writeFileSync(file, `${value}\n`, { mode: 0o600 });
    return file;
  };
  const [p1, i1, p2, i2] = (await reservePorts(4)).ports;
  ok(p1 !== undefined && i1 !== undefined && p2 !== undefined && i2 !== undefined, "four reserved ports");
  const peersFile = path.join(root, "peers.json");
  fs.writeFileSync(peersFile, JSON.stringify([
    { nodeId: "gru-1", region: "gru", host: "127.0.0.1", internalHttpPort: i1 },
    { nodeId: "fra-1", region: "fra", host: "127.0.0.1", internalHttpPort: i2 },
  ]));
  const mailDir = path.join(root, "mail");
  fs.mkdirSync(mailDir);
  const sharedEnv: Record<string, string> = {
    TS_STRIPE_WEBHOOK_SECRET: serverLimits.stripeWebhookSecret,
    TS_STRIPE_PRICE_PRO: serverLimits.stripeProPriceId,
    TS_STRIPE_PRICE_ENTERPRISE: serverLimits.stripeEnterprisePriceId,
    TS_MASTER_KEY_FILE: writeSecret("master_key", `xfer-master-${randomBytes(24).toString("hex")}`),
    TS_PEER_SECRET_FILE: writeSecret("peer_secret", `xfer-peer-${randomBytes(24).toString("hex")}`),
    TS_REPLICATION_INTERVAL_MS: "250",
    TS_INTERNAL_BIND: "127.0.0.1",
    TS_PEERS_FILE: peersFile,
    TS_OIDC_ISSUER: "http://transfer-cluster.test",
    TS_PLATFORM_OWNER_EMAIL: PLATFORM_OWNER_EMAIL,
    TS_SMTP_CAPTURE_DIR: mailDir,
    TS_AUTH_RATE_LIMIT_PER_MINUTE: "6000",
    TS_PLATFORM_SPLIT: "true",
    TS_TENANCY_AUTHORITY_NODE: "gru-1",
    TS_TRANSFER_TEST_HOLD_SECONDS: String(holdSeconds),
    TS_TRANSFER_TEST_RETRY_SECONDS: "4",
    TS_METRICS_FLUSH_INTERVAL_SECONDS: "1",
    TS_REALTIME_REAUTH_SECONDS: "5",
  };
  const dirs = new Map<string, string>();
  const makeNode = (name: string, region: string, port: number, internalPort: number, extra: Record<string, string> = {}): ClusterNode => {
    const dataDir = dirs.get(name) ?? path.join(root, `${name}-data`);
    dirs.set(name, dataDir);
    fs.mkdirSync(dataDir, { recursive: true });
    const node = new ClusterNode(binary, dotnetRoot, { name, region, port, internalPort, dataDir, env: { ...sharedEnv, ...extra, TS_INTERNAL_PORT: String(internalPort) } });
    nodes.push(node);
    return node;
  };
  let n1 = makeNode("gru-1", "gru", p1, i1);
  let n2 = makeNode("fra-1", "fra", p2, i2);
  const h1 = new HttpClient(n1.url);
  const h2 = new HttpClient(n2.url);
  const seen = new Set<string>();
  const startGru = async (extra: Record<string, string>): Promise<void> => {
    n1 = makeNode("gru-1", "gru", p1, i1, extra);
    n1.start();
    await n1.waitReady(startLimitMs);
  };
  const restartFra = async (extra: Record<string, string>): Promise<void> => {
    await n2.stop();
    n2 = makeNode("fra-1", "fra", p2, i2, extra);
    n2.start();
    await n2.waitReady(startLimitMs);
  };

  const register = async (http: HttpClient, label: string): Promise<Account> => {
    const email = `xfer-${label}-${randomBytes(4).toString("hex")}@example.com`;
    const reg = expectJson(await http.post("/auth/register", { email, password, name: label }), 201, `register ${label}`);
    const token = str(reg["token"], "token");
    const mail = await waitForMail(mailDir, email, "Verify", seen);
    const verify = new RegExp("/verify-email\\?token=([A-Za-z0-9_-]+)").exec(mail.text)?.[1];
    ok(verify !== undefined, `${label} verify link`);
    if (http !== h1) {
      await eventually(`${label} session on gru-1`, 10_000, async () => expectStatus(await h1.get("/auth/me", { token }), 200, `${label} authenticated on gru-1`));
    }
    await eventually(`${label} verified on gru-1`, 10_000, async () => expectStatus(await h1.post("/auth/verify-email", { token: verify }, { token }), 200, `verify ${label}`));
    return { email, token, id: str(obj(reg["user"], "user")["id"], "user.id") };
  };

  await step("boot a 2-node cluster with gru-1 deciding project changes", async () => {
    n1.start();
    n2.start();
    await Promise.all([n1.waitReady(startLimitMs), n2.waitReady(startLimitMs)]);
  });

  let sender: Account | undefined;
  let receiver: Account | undefined;
  let stranger: Account | undefined;
  let accomplice: Account | undefined;
  let accompliceInvite = "";
  let projectId = "";
  let senderKey = "";
  const inheritedKeys = new Map<string, { readonly id: string; readonly secret: string }>();
  const raced: { readonly id: string; readonly secret: string }[] = [];
  const racedKeys = 64;

  await step("projects are created and renamed through gru-1 from either node", async () => {
    sender = await register(h1, "sender");
    receiver = await register(h2, "receiver");
    stranger = await register(h2, "stranger");
    accomplice = await register(h1, "accomplice");
    for (const account of [sender, receiver]) {
      expectJson(await h1.post("/projects", { name: "personal" }, { token: account.token }), 201, "personal project");
      await upgradeToPro(h1, account.id, account === sender ? serverLimits.stripeEnterprisePriceId : serverLimits.stripeProPriceId);
    }

    const created = expectJson(await h2.post("/projects", { name: "shop" }, { token: sender.token }), 201, "create on fra-1 goes to gru-1");
    projectId = str(created["id"], "project.id");
    await eventually("project visible on gru-1", 10_000, async () => expectJson(await h1.get(`/projects/${projectId}`, { token: sender?.token ?? "" }), 200, "project on gru-1"));
    expectStatus(await h2.post("/projects", { name: "shop" }, { token: sender.token }), 409, "duplicate name refused by gru-1");
    expectJson(await h2.post(`/projects/${projectId}/databases`, { name: "main" }, { token: sender.token }), 201, "database");
    expectJson(await h2.post(`/projects/${projectId}/databases/main/collections`, { name: "orders", mode: "Schemaless" }, { token: sender.token }), 201, "collection");
    const key = expectJson(await h2.post(`/projects/${projectId}/keys`, { name: "worker", scopes: ["db:read", "db:write"] }, { token: sender.token }), 201, "sender key");
    senderKey = str(key["secret"], "key.secret");
    for (const name of ["kept-after-all", "ends-later", "ends-now-after-all"]) {
      const made = expectJson(await h2.post(`/projects/${projectId}/keys`, { name, scopes: ["db:read"] }, { token: sender.token }), 201, `key ${name}`);
      inheritedKeys.set(name, { id: str(obj(made["key"], "key")["id"], "key.id"), secret: str(made["secret"], "key.secret") });
    }
    for (let i = 0; i < racedKeys; i++) {
      const made = expectJson(await h2.post(`/projects/${projectId}/keys`, { name: `raced-${i}`, scopes: ["db:read"] }, { token: sender.token }), 201, `raced key ${i}`);
      raced.push({ id: str(obj(made["key"], "key")["id"], "key.id"), secret: str(made["secret"], "key.secret") });
    }
    expectJson(await h2.post(`/projects/${projectId}/members/invite`, { email: `invitee-${randomBytes(3).toString("hex")}@example.com`, role: "member" }, { token: sender.token }), 201, "pending invite");
    const helper = expectJson(await h1.post(`/projects/${projectId}/members/invite`, { email: (accomplice ?? fail("accomplice")).email, role: "admin" }, { token: sender.token }), 201, "admin invite to a second account");
    accompliceInvite = str(helper["token"], "invite.token");
  });

  await step("a stranger cannot offer, rename, delete or accept someone else's project", async () => {
    const thief = stranger ?? fail("stranger");
    expectStatus(await h1.post("/ownership-transfers", { projectId, toEmail: thief.email, confirmName: "shop", password }, { token: thief.token }), 403, "stranger cannot offer");
    expectStatus(await h2.send("PATCH", `/projects/${projectId}`, { token: thief.token, json: { name: "mine" } }), 403, "stranger cannot rename");
    expectStatus(await h2.delete(`/projects/${projectId}`, { token: thief.token }), 403, "stranger cannot delete");
    expectStatus(await h2.post("/ownership-transfers/cancel-link", { token: "tsxc_not-a-real-token" }), 404, "unknown cancel token");
    expectStatus(await h2.post("/ownership-transfers/0000000000000000000000000/accept", { confirmName: "shop", password }, { token: thief.token }), 404, "unknown transfer");
    expectStatus(await h1.post("/ownership-transfers", { projectId, toEmail: thief.email, confirmName: "shop" }, { token: sender?.token ?? "" }), 403, "offer needs the password");
  });

  await step("usage before the switch stays with the sender", async () => {
    for (let i = 0; i < 30; i++) {
      expectStatus(await h2.post(`/projects/${projectId}/databases/main/collections/orders/query`, { limit: 1 }, { token: senderKey }), 200, `query ${i}`);
    }

    await eventually("sender usage counted", 20_000, async () => {
      const usage = expectJson(await h1.get("/billing/usage", { token: sender?.token ?? "" }), 200, "sender usage");
      ok(num(usage["monthlyRequests"], "monthlyRequests") >= 30, `sender has ${String(usage["monthlyRequests"])} requests`);
    });
  });

  let transferId = "";
  await step("the receiver reviews counts only, and an old build on any node blocks accepting", async () => {
    const from = sender ?? fail("sender");
    const to = receiver ?? fail("receiver");
    const offer = expectJson(await h1.post("/ownership-transfers", { projectId, toEmail: to.email, confirmName: "shop", note: "Here is the shop.", password }, { token: from.token }), 201, "offer");
    transferId = str(offer["id"], "transfer.id");
    equal(offer["state"], "pending", "offer pending");
    expectStatus(await h1.post("/ownership-transfers", { projectId, toEmail: to.email, confirmName: "shop", note: "see https://example.com", password }, { token: from.token }), 400, "links in the note are refused");
    await waitForMail(mailDir, to.email, "wants to give you", seen, 10_000);
    await waitForMail(mailDir, from.email, "You offered", seen, 10_000);

    const thief = stranger ?? fail("stranger");
    expectStatus(await h2.get(`/ownership-transfers/${transferId}/review`, { token: thief.token }), 404, "stranger cannot see the offer");
    expectStatus(await h2.get(`/ownership-transfers/${transferId}`, { token: thief.token }), 404, "stranger cannot see the transfer");
    expectStatus(await h2.post(`/ownership-transfers/${transferId}/accept`, { confirmName: "shop", password }, { token: thief.token }), 404, "stranger cannot accept");

    const reviewRes = await eventually("review on fra-1", 10_000, async () => expectJson(await h2.get(`/ownership-transfers/${transferId}/review`, { token: to.token }), 200, "review"));
    const contents = obj(reviewRes["contents"], "review.contents");
    equal(contents["pendingInvites"], 2, "both pending invites counted");
    equal(contents["pendingInvitesFromSender"], 2, "both invites are counted as the sender's");
    ok(num(contents["apiKeys"], "contents.apiKeys") >= 1, "keys counted");
    ok(!JSON.stringify(reviewRes).includes("invitee-"), "review shows no invitee address");
    equal(obj(reviewRes["fit"], "review.fit")["fits"], true, "project fits the receiver's plan");

    await restartFra({ TS_PROJECT_AUTHORITY_CAPABILITY: "none" });
    const refused = await h1.post(`/ownership-transfers/${transferId}/accept`, { confirmName: "shop", password }, { token: to.token });
    expectStatus(refused, 409, "old build blocks accepting");
    equal(str(obj(refused.body, "refused")["code"], "code"), "transfer_nodes_not_ready", "refusal code");
    equal(expectJson(await h1.get(`/projects/${projectId}`, { token: from.token }), 200, "still the sender's")["role"], "owner", "sender still owns");
    await restartFra({});
  });

  await step("a rollback during the hold moves the switch, the fence holds, and the switch finishes when every node confirms", async () => {
    const from = sender ?? fail("sender");
    const to = receiver ?? fail("receiver");
    expectStatus(await h2.post(`/ownership-transfers/${transferId}/accept`, { confirmName: "shop" }, { token: to.token }), 403, "accept needs the password");
    const accepted = await eventually("accept", 15_000, async () => expectJson(await h2.post(`/ownership-transfers/${transferId}/accept`, { confirmName: "shop", password }, { token: to.token }), 200, "accept"));
    equal(accepted["state"], "scheduled", "scheduled");
    const fenceStart = Date.parse(str(accepted["fenceStart"], "fenceStart"));
    expectStatus(await h1.send("PATCH", `/projects/${projectId}`, { token: from.token, json: { name: "renamed" } }), 409, "no rename during the hold");
    expectStatus(await h1.post("/projects/invites/accept", { token: accompliceInvite }, { token: (accomplice ?? fail("accomplice")).token }), 409, "an invite from the sender cannot be accepted during the hold");
    const watch = await SseStream.open(n1.url, `/projects/${projectId}/databases/main/collections/orders/events`, { token: from.token });
    const full = expectJson(await h1.get(`/ownership-transfers/${transferId}/review`, { token: to.token }), 200, "review after accepting");
    ok(JSON.stringify(obj(full["details"], "review.details")).includes("invitee-"), "after accepting the receiver sees who is invited");

    await restartFra({ TS_PROJECT_AUTHORITY_CAPABILITY: "none" });
    await delay(Math.max(0, fenceStart - Date.now() + 500));
    for (const http of [h1, new HttpClient(n2.url)]) {
      const blocked = await http.post(`/projects/${projectId}/keys`, { name: "late", scopes: ["db:read"] }, { token: from.token });
      expectStatus(blocked, 409, "sender cannot add keys in the fence");
      equal(str(obj(blocked.body, "blocked")["code"], "code"), "ownership_switching", "fence code");
      expectStatus(await http.get(`/projects/${projectId}`, { token: from.token }), 409, "the sender's session cannot read the project in the fence");
      expectStatus(await http.post(`/projects/${projectId}/webhooks`, { url: "https://example.com/hook", events: ["document.created"] }, { token: from.token }), 409, "a webhook in the fence is refused with 409, not 500");
      expectStatus(await http.get(`/projects/${projectId}/databases/main/collections/orders/events`, { token: from.token }), 409, "the sender cannot open a new event stream in the fence");
    }
    expectStatus(await h2.post(`/projects/${projectId}/databases/main/collections/orders/query`, { limit: 1 }, { token: senderKey }), 200, "data keys keep working");

    const moved = await eventually("switch moved", 40_000, async () => {
      const view = expectJson(await h1.get(`/ownership-transfers/${transferId}`, { token: from.token }), 200, "sender view");
      ok(num(view["reschedules"], "reschedules") >= 1, `reschedules ${String(view["reschedules"])}`);
      return view;
    });
    equal(moved["state"], "scheduled", "still scheduled after the move");
    const stillMine = arr(expectJson(await h1.get("/projects", { token: from.token }), 200, "sender projects")["items"], "projects").map((item) => obj(item, "project")).find((project) => project["id"] === projectId);
    equal(obj(stillMine, "the project in the sender's list")["role"], "owner", "owner unchanged");

    try {
      await watch.json("the sender's open event stream ends in the fence, before any switch", "revoked", () => true, 20_000);
      equal(expectJson(await h1.get(`/ownership-transfers/${transferId}`, { token: to.token }), 200, "receiver view")["state"], "scheduled", "the stream ended while the switch had not happened");
    } finally {
      watch.close();
    }

    await restartFra({});
    await eventually("switch completed", 60_000, async () => {
      const view = expectJson(await h1.get(`/ownership-transfers/${transferId}`, { token: from.token }), 200, "sender view");
      equal(view["state"], "completed", "completed");
    });
  });

  await step("after the switch the receiver owns the project on both nodes and the sender is out", async () => {
    const from = sender ?? fail("sender");
    const to = receiver ?? fail("receiver");
    const h2Now = new HttpClient(n2.url);
    for (const http of [h1, h2Now]) {
      await eventually("receiver owns", 10_000, async () => equal(expectJson(await http.get(`/projects/${projectId}`, { token: to.token }), 200, "receiver view")["role"], "owner", "receiver is owner"));
      await eventually("sender out", 10_000, async () => expectStatus(await http.get(`/projects/${projectId}`, { token: from.token }), 403, "sender has no access"));
    }
    expectStatus(await h2Now.send("PATCH", `/projects/${projectId}`, { token: from.token, json: { name: "renamed" } }), 403, "sender cannot rename");
    expectJson(await h2Now.send("PATCH", `/projects/${projectId}`, { token: to.token, json: { name: "store" } }), 200, "receiver renames through gru-1");
    const yours = await waitForMail(mailDir, to.email, "is now yours", seen, 10_000);
    ok(!yours.text.includes("had not confirmed the switch"), "no server is reported behind when both confirmed");
    await waitForMail(mailDir, from.email, "now belongs to", seen, 10_000);
    const moved = expectJson(await h1.get(`/ownership-transfers/${transferId}`, { token: to.token }), 200, "transfer after the switch");
    equal(JSON.stringify(moved["laggingRegions"]), "[]", "every server has the switch");
    ok(typeof moved["caughtUpAt"] === "string", "the time every server had the new owner is shown");
    const audit = expectJson(await h1.get(`/projects/${projectId}/audit?action=transfer.completed`, { token: to.token }), 200, "audit");
    ok(JSON.stringify(audit).includes("transfer.completed"), "switch is in the audit log");
    expectStatus(await h1.post("/projects/invites/accept", { token: accompliceInvite }, { token: (accomplice ?? fail("accomplice")).token }), 404, "the sender's invite is gone after the switch");
    const inherited = expectJson(await h1.get(`/ownership-transfers/${transferId}/inherited-access`, { token: to.token }), 200, "inherited access");
    const workerKey = arr(inherited["items"], "inherited items").map((item) => obj(item, "item")).find((item) => item["kind"] === "api_key" && item["name"] === "worker");
    equal(obj(workerKey, "the sender's key is listed")["fromPreviousOwner"], true, "the sender's key is marked as known to the previous owner");
    expectStatus(await h1.get(`/ownership-transfers/${transferId}/inherited-access`, { token: from.token }), 404, "the previous owner cannot list inherited access");
    const personal = expectJson(await h1.get("/projects", { token: from.token }), 200, "sender projects");
    ok(JSON.stringify(personal).includes("personal"), "sender keeps the Personal Project");
  });

  await step("usage after the switch goes to the receiver and earlier usage stays with the sender", async () => {
    const from = sender ?? fail("sender");
    const to = receiver ?? fail("receiver");
    const h2Now = new HttpClient(n2.url);
    const key = expectJson(await h2Now.post(`/projects/${projectId}/keys`, { name: "new", scopes: ["db:read"] }, { token: to.token }), 201, "receiver key");
    const secret = str(key["secret"], "secret");
    for (let i = 0; i < 3; i++) {
      expectStatus(await h2Now.post(`/projects/${projectId}/databases/main/collections/orders/query`, { limit: 1 }, { token: secret }), 200, `receiver query ${i}`);
    }

    await eventually("receiver usage counted", 20_000, async () => {
      const usage = expectJson(await h1.get("/billing/usage", { token: to.token }), 200, "receiver usage");
      const requests = num(usage["monthlyRequests"], "monthlyRequests");
      ok(requests >= 3, `receiver has ${requests}`);
      ok(requests < 30, `receiver is not charged for the sender's ${requests} earlier requests`);
    });
    const senderUsage = expectJson(await h1.get("/billing/usage", { token: from.token }), 200, "sender usage");
    ok(num(senderUsage["monthlyRequests"], "monthlyRequests") >= 30, "sender keeps the earlier requests");
  });

  await step("the newest decision about an inherited key counts: a key that is kept after all stays, and one that ends by its schedule is in the audit log", async () => {
    const to = receiver ?? fail("receiver");
    const fra = new HttpClient(n2.url);
    const keyOf = (name: string) => inheritedKeys.get(name) ?? fail(name);
    const decide = async (name: string, decision: string, revokeAt?: string): Promise<void> => {
      const body = { kind: "api_key", id: keyOf(name).id, decision, ...(revokeAt === undefined ? {} : { revokeAt }) };
      expectJson(await fra.post(`/ownership-transfers/${transferId}/inherited-access`, body, { token: to.token }), 200, `${decision} ${name}`);
    };
    const answers = async (http: HttpClient, name: string): Promise<number> =>
      (await http.post(`/projects/${projectId}/databases/main/collections/orders/query`, { limit: 1 }, { token: keyOf(name).secret })).status;
    const soon = new Date(Date.now() + 3_000).toISOString();
    for (const name of inheritedKeys.keys()) await decide(name, "revoke_later", soon);
    await decide("kept-after-all", "keep");
    await decide("ends-now-after-all", "revoke");
    equal(await answers(fra, "ends-now-after-all"), 401, "revoke now ends the key at once");
    for (const http of [h1, fra]) await eventually("the scheduled key ends", 50_000, async () => equal(await answers(http, "ends-later"), 401, "ends-later"));
    for (const http of [h1, fra]) equal(await answers(http, "kept-after-all"), 200, "a key that is kept after all still works after its old schedule was due");
    const reasons = await eventually("both endings are in the audit log", 10_000, async () => {
      const listed = arr(expectJson(await h1.get(`/projects/${projectId}/audit?action=api_key.revoked`, { token: to.token }), 200, "audit")["items"], "audit items").map((item) => obj(item, "entry"));
      equal(listed.length, 2, "one entry for each key that ended");
      return new Map(listed.map((entry) => [str(entry["targetId"], "targetId"), str(obj(entry["metadata"], "metadata")["reason"], "reason")]));
    });
    equal(reasons.get(keyOf("ends-later").id), "inherited_access_schedule", "reason of the scheduled ending");
    equal(reasons.get(keyOf("ends-now-after-all").id), "inherited_access_review", "reason of the ending at once");
  });

  await step("keep and revoke later for one key at the same moment: a key whose saved decision is revoke later ends on its date", async () => {
    const to = receiver ?? fail("receiver");
    const fra = new HttpClient(n2.url);
    const path = `/ownership-transfers/${transferId}/inherited-access`;
    const revokeAt = new Date(Date.now() + 15_000).toISOString();
    const waiting = raced.entries();
    const decide = async (): Promise<void> => {
      for (const [i, key] of waiting) {
        const item = { kind: "api_key", id: key.id };
        const keep = fra.post(path, { ...item, decision: "keep" }, { token: to.token });
        await delay(i % 8);
        const later = fra.post(path, { ...item, decision: "revoke_later", revokeAt }, { token: to.token });
        for (const answer of await Promise.all([keep, later])) expectStatus(answer, 200, `decision about raced key ${i}`);
      }
    };
    await Promise.all([decide(), decide()]);
    const listed = arr(expectJson(await fra.get(path, { token: to.token }), 200, "decisions")["items"], "items").map((item) => obj(item, "item"));
    const decisions = new Map(listed.filter((item) => item["kind"] === "api_key").map((item) => [item["id"], item["decision"]]));
    const ending = raced.filter((key) => decisions.get(key.id) === "revoke_later");
    ok(ending.length > 0, "some keys end later");
    await delay(Math.max(0, Date.parse(revokeAt) - Date.now()));
    const working = async (keys: typeof raced): Promise<number> =>
      (await Promise.all(keys.map(async (key) => (await fra.post(`/projects/${projectId}/databases/main/collections/orders/query`, { limit: 1 }, { token: key.secret })).status === 200))).filter(Boolean).length;
    await eventually("every key with revoke later has ended", 50_000, async () => equal(await working(ending), 0, `of ${ending.length} keys with revoke later still work after their date`));
    const kept = raced.filter((key) => decisions.get(key.id) === "keep");
    equal(await working(kept), kept.length, "every key with keep still works");
  });

  await step("mail links cancel without signing in and block further offers", async () => {
    const owner = receiver ?? fail("receiver");
    const nobody = `xfer-nobody-${randomBytes(4).toString("hex")}@example.com`;
    const offer = expectJson(await h1.post("/ownership-transfers", { projectId, toEmail: nobody, confirmName: "store", password }, { token: owner.token }), 201, "offer to an address without account");
    const offerMail = await waitForMail(mailDir, nobody, "offered to you", seen, 10_000);
    ok(!offerMail.text.includes("store"), "the mail to an unknown address does not name the project");
    const senderMail = await waitForMail(mailDir, owner.email, "You offered", seen, 10_000);
    expectJson(await h2.post("/ownership-transfers/block-link", { token: mailToken(offerMail, "/transfers/block") }), 200, "block further offers");
    const blockedOffer = expectJson(await h1.post("/ownership-transfers", { projectId, toEmail: nobody, confirmName: "store", password }, { token: owner.token }), 201, "offer is accepted but not mailed");
    await delay(1_500);
    ok(!fs.readdirSync(mailDir).some((file) => !seen.has(file) && (JSON.parse(fs.readFileSync(path.join(mailDir, file), "utf8")) as JsonObject)["to"] === nobody), "no mail to a blocked address");
    const secondSender = await waitForMail(mailDir, owner.email, "You offered", seen, 10_000);
    const cancelToken = mailToken(secondSender, "/transfers/cancel");
    const page = await h2.get(`/transfers/cancel?token=${encodeURIComponent(cancelToken)}`);
    expectStatus(page, 200, "the cancel page opens without signing in");
    equal(expectJson(await h1.get(`/ownership-transfers/${str(blockedOffer["id"], "id")}`, { token: owner.token }), 200, "still open")["state"], "pending", "opening the link alone cancels nothing");
    const cancelled = expectJson(await h2.post("/ownership-transfers/cancel-link", { token: cancelToken }), 200, "cancel by link");
    equal(cancelled["state"], "cancelled", "cancelled by link");
    equal(str(blockedOffer["id"], "id"), str(cancelled["transferId"], "transferId"), "the link cancels its own offer");
    ok(str(offer["id"], "id").length > 0 && senderMail.subject.length > 0, "first offer mailed");
  });

  await step("past the daily notice limit an offer to an unknown address answers the same and sends nothing", async () => {
    const owner = receiver ?? fail("receiver");
    const third = `xfer-third-${randomBytes(4).toString("hex")}@example.com`;
    const noticed = expectJson(await h1.post("/ownership-transfers", { projectId, toEmail: third, confirmName: "store", password }, { token: owner.token }), 201, "third unknown address");
    await waitForMail(mailDir, third, "offered to you", seen, 10_000);
    expectJson(await h1.post(`/ownership-transfers/${str(noticed["id"], "id")}/cancel`, {}, { token: owner.token }), 200, "cancel the third offer");
    const fourth = `xfer-fourth-${randomBytes(4).toString("hex")}@example.com`;
    const quiet = expectJson(await h1.post("/ownership-transfers", { projectId, toEmail: fourth, confirmName: "store", password }, { token: owner.token }), 201, "an offer past the limit is created like any other");
    equal(quiet["state"], "pending", "the quiet offer is open");
    await delay(1_500);
    ok(!fs.readdirSync(mailDir).some((file) => !seen.has(file) && (JSON.parse(fs.readFileSync(path.join(mailDir, file), "utf8")) as JsonObject)["to"] === fourth), "no notice past the limit");
    expectJson(await h1.post(`/ownership-transfers/${str(quiet["id"], "id")}/cancel`, {}, { token: owner.token }), 200, "cancel the quiet offer");
  });

  await step("an account that has not verified the address sees nothing of an offer to it and cannot decline it", async () => {
    const owner = receiver ?? fail("receiver");
    const squat = `xfer-squat-${randomBytes(4).toString("hex")}@example.com`;
    const offer = expectJson(await h1.post("/ownership-transfers", { projectId, toEmail: squat, confirmName: "store", password }, { token: owner.token }), 201, "offer to an address without an account");
    const offerId = str(offer["id"], "id");
    const squatter = str(expectJson(await h2.post("/auth/register", { email: squat, password, name: "squat" }), 201, "register the address without verifying")["token"], "token");
    const listed = expectJson(await h2.get("/ownership-transfers", { token: squatter }), 200, "unverified list");
    ok(!JSON.stringify(listed["incoming"]).includes(offerId), "the offer is not listed before the address is verified");
    expectStatus(await h2.get(`/ownership-transfers/${offerId}`, { token: squatter }), 404, "the offer is hidden before the address is verified");
    expectStatus(await h2.get(`/ownership-transfers/${offerId}/review`, { token: squatter }), 404, "the review is hidden before the address is verified");
    expectStatus(await h2.post(`/ownership-transfers/${offerId}/decline`, {}, { token: squatter }), 404, "an unverified account cannot decline");
    equal(expectJson(await h1.get(`/ownership-transfers/${offerId}`, { token: owner.token }), 200, "sender view")["state"], "pending", "the offer stays open for the real mailbox owner");
    expectJson(await h1.post(`/ownership-transfers/${offerId}/cancel`, {}, { token: owner.token }), 200, "cancel the offer");
  });

  await step("only the platform owner starts a support transfer, and the current owner cannot cancel it", async () => {
    const owner = receiver ?? fail("receiver");
    const target = stranger ?? fail("stranger");
    const reason = "The customer lost access to the owning account; verified by support.";
    const request = { projectId, toEmail: target.email, reason, proof: "case-4711", password };
    const refused = await h1.post("/admin/ownership-transfers", request, { token: target.token });
    expectStatus(refused, 403, "a customer cannot start a support transfer");
    equal(str(obj(refused.body, "error body")["code"], "code"), "platform_owner_only", "refusal code");
    const email = PLATFORM_OWNER_EMAIL;
    expectStatus(await h1.post("/auth/login/code", { email }), 202, "platform owner code");
    const codeMail = await waitForMail(mailDir, email, "sign-in code", seen, 10_000);
    const code = str(/Sign-in code:\s*([0-9]{6})/.exec(codeMail.text)?.[1], "sign-in code");
    const signedIn = await h1.post("/auth/login/code/verify", { email, code });
    const admin = str(expectJson(signedIn, 200, "platform owner login")["token"], "admin token");
    const seenSignIn = { "x-terrascale-bookmark": str(signedIn.headers.get("x-terrascale-bookmark"), "platform owner bookmark") };
    expectStatus(await h2.post("/admin/ownership-transfers", { ...request, reason: "too short" }, { token: admin, headers: seenSignIn }), 400, "a reason is required");
    const started = expectJson(await h2.post("/admin/ownership-transfers", request, { token: admin }), 201, "support transfer through gru-1");
    equal(started["kind"], "admin", "support kind");
    equal(started["holdHours"], 72, "support hold");
    const ownerMail = await waitForMail(mailDir, owner.email, "support is moving", seen, 10_000);
    ok(ownerMail.text.includes(reason) && !ownerMail.text.includes("/transfers/cancel"), "the owner sees the reason and gets no cancel link");
    ok(!ownerMail.text.includes("case-4711"), "the proof stays out of the mail");
    const transferId = str(started["id"], "transfer id");
    const marks = expectJson(await h1.get("/projects/00000000000000000000000001/audit?action=transfer.invoice_review", { token: admin }), 200, "platform audit");
    ok(JSON.stringify(marks).includes(projectId), "the Enterprise sender's usage up to the switch is marked for invoice review");
    const ownerCancel = await h1.post(`/ownership-transfers/${transferId}/cancel`, {}, { token: owner.token });
    expectStatus(ownerCancel, 403, "the current owner cannot cancel a support transfer");
    equal(str(obj(ownerCancel.body, "error body")["code"], "code"), "admin_transfer", "owner cancel code");
    const renamed = await h1.send("PATCH", `/projects/${projectId}`, { token: owner.token, json: { name: "escaped" } });
    expectStatus(renamed, 409, "the owner cannot rename the project during a support transfer");
    equal(str(obj(renamed.body, "error body")["code"], "code"), "ownership_switching", "support hold code");
    expectStatus(await h1.send("DELETE", `/projects/${projectId}`, { token: owner.token }), 409, "the owner cannot delete the project during a support transfer");
    expectStatus(await h1.post(`/projects/${projectId}/keys`, { name: "escape", scopes: ["db:read"] }, { token: owner.token }), 409, "the owner cannot add keys during a support transfer");
    expectStatus(await h1.get(`/projects/${projectId}`, { token: owner.token }), 200, "reads keep working during a support transfer");
    const audit = expectJson(await h1.get(`/projects/${projectId}/audit?action=transfer.offered`, { token: owner.token }), 200, "project audit");
    ok(!JSON.stringify(audit).includes("case-4711"), "the project audit log does not show the proof");
    const kept = await h2.send("DELETE", "/auth/me", { token: owner.token, json: { password } });
    expectStatus(kept, 409, "the owner cannot delete the account to escape a support transfer");
    equal(str(obj(kept.body, "error body")["code"], "code"), "support_transfer_open", "account deletion refusal code");
    expectStatus(await h1.get(`/projects/${projectId}`, { token: owner.token }), 200, "the refused deletion keeps the account and project");
    const ended = expectJson(await h2.post(`/admin/ownership-transfers/${transferId}/cancel`, {}, { token: admin }), 200, "platform owner cancels");
    equal(ended["state"], "cancelled", "support transfer cancelled");
  });

  await step("the transfer page forms post like a browser, with the session cookie and the page's own origin", async () => {
    const owner = receiver ?? fail("receiver");
    const target = stranger ?? fail("stranger");
    const offer = expectJson(await h1.post("/ownership-transfers", { projectId, toEmail: target.email, confirmName: "store", password }, { token: owner.token }), 201, "offer for the page");
    const offerId = str(offer["id"], "id");
    await waitForMail(mailDir, owner.email, "You offered", seen, 10_000);
    const session = { cookie: `ts_session=${target.token}` };
    const page = await eventually("offer page on fra-1", 10_000, async () => {
      const response = await h2.get(`/transfers/${offerId}`, { headers: session });
      expectStatus(response, 200, "the receiver opens the offer page");
      return response;
    });
    equal(page.headers.get("referrer-policy"), "same-origin", "the page lets the browser send its origin with the form");
    ok(page.text.includes("transfer-decline-form"), "the page shows the decline form");
    const declined = await h2.form(`/transfers/${offerId}`, { intent: "decline" }, { headers: { ...session, origin: h2.baseUrl } });
    expectStatus(declined, 200, "the decline form posted like a browser is accepted");
    ok(!declined.text.includes("csrf_blocked"), "the form is not refused as cross-site");
    equal(expectJson(await h1.get(`/ownership-transfers/${offerId}`, { token: owner.token }), 200, "declined transfer")["state"], "declined", "the form declined the offer");
  });

  await step("deleting the receiving account cancels the open transfer and tells the sender", async () => {
    const owner = receiver ?? fail("receiver");
    const target = stranger ?? fail("stranger");
    const offer = expectJson(await h1.post("/ownership-transfers", { projectId, toEmail: target.email, confirmName: "store", password }, { token: owner.token }), 201, "offer to an account");
    await waitForMail(mailDir, owner.email, "You offered", seen, 10_000);
    expectJson(await h2.send("DELETE", "/auth/me", { token: target.token, json: { password } }), 200, "the receiver deletes the account");
    equal(expectJson(await h1.get(`/ownership-transfers/${str(offer["id"], "id")}`, { token: owner.token }), 200, "transfer after deletion")["state"], "cancelled", "the open transfer is cancelled");
    let notice = await waitForMail(mailDir, owner.email, "was cancelled", seen, 10_000);
    while (!notice.text.includes("was offered to was deleted")) {
      notice = await waitForMail(mailDir, owner.email, "was cancelled", seen, 10_000);
    }
    ok(notice.subject.includes("store"), "the sender learns why the transfer ended");
    expectStatus(await h1.get(`/projects/${projectId}`, { token: owner.token }), 200, "the project stays with the sender");
  });

  await step("a cancellation saved while gru-1 is down wins over the switch", async () => {
    const owner = receiver ?? fail("receiver");
    const target = sender ?? fail("sender");
    const offer = expectJson(await h1.post("/ownership-transfers", { projectId, toEmail: target.email, confirmName: "store", password }, { token: owner.token }), 201, "offer back");
    const id = str(offer["id"], "id");
    await waitForMail(mailDir, owner.email, "You offered", seen, 10_000);
    const accepted = await eventually("accept", 15_000, async () => expectJson(await h2.post(`/ownership-transfers/${id}/accept`, { confirmName: "store", password }, { token: target.token }), 200, "accept"));
    const switchAt = Date.parse(str(accepted["switchAt"], "switchAt"));
    await n1.stop();
    const saved = expectJson(await h2.post(`/ownership-transfers/${id}/cancel`, {}, { token: owner.token }), 202, "cancel while gru-1 is down");
    equal(saved["state"], "cancel_saved", "the cancellation is saved on fra-1");
    await delay(Math.max(0, switchAt - Date.now() + 2_000));
    await startGru({});
    await eventually("saved cancellation applied", 60_000, async () => equal(expectJson(await h1.get(`/ownership-transfers/${id}`, { token: owner.token }), 200, "transfer")["state"], "cancelled", "cancelled"));
    equal(expectJson(await h1.get(`/projects/${projectId}`, { token: owner.token }), 200, "project")["role"], "owner", "the project stays with the sender");
  });

  await step("a switch more than a minute late moves ahead and mails the sender the cancel link again", async () => {
    const owner = receiver ?? fail("receiver");
    const target = sender ?? fail("sender");
    const offer = expectJson(await h1.post("/ownership-transfers", { projectId, toEmail: target.email, confirmName: "store", password }, { token: owner.token }), 201, "offer back");
    const id = str(offer["id"], "id");
    await waitForMail(mailDir, owner.email, "You offered", seen, 10_000);
    const accepted = await eventually("accept", 15_000, async () => expectJson(await h2.post(`/ownership-transfers/${id}/accept`, { confirmName: "store", password }, { token: target.token }), 200, "accept"));
    const switchAt = Date.parse(str(accepted["switchAt"], "switchAt"));
    await n1.stop();
    await delay(Math.max(0, switchAt - Date.now() + 65_000));
    await startGru({});
    let late = await waitForMail(mailDir, owner.email, "moves on", seen, 60_000);
    while (!late.text.includes("did not happen at the planned time")) {
      late = await waitForMail(mailDir, owner.email, "moves on", seen, 60_000);
    }
    ok(late.text.includes("/transfers/cancel"), "the late notice carries the cancel link");
    const done = await eventually("late switch completes", 60_000, async () => {
      const view = expectJson(await h1.get(`/ownership-transfers/${id}`, { token: owner.token }), 200, "transfer");
      equal(view["state"], "completed", "completed");
      return view;
    });
    equal(done["rescheduleReason"], "authority_was_down", "the switch was moved because it was late");
  });

  await step("a project that grew during the hold goes back to the receiver to accept again", async () => {
    const from = sender ?? fail("sender");
    const to = receiver ?? fail("receiver");
    const offer = expectJson(await h1.post("/ownership-transfers", { projectId, toEmail: to.email, confirmName: "store", password }, { token: from.token }), 201, "offer");
    const id = str(offer["id"], "id");
    const review = await eventually("review", 15_000, async () => expectJson(await h1.get(`/ownership-transfers/${id}/review`, { token: to.token }), 200, "review"));
    const storage = arr(obj(review["fit"], "fit")["limits"], "limits").map((row) => obj(row, "row")).find((row) => row["resource"] === "storage_bytes");
    const after = num(obj(storage, "storage row")["after"], "storage after");
    await n1.stop();
    await startGru({ TS_TRANSFER_TEST_STORAGE_LIMIT_BYTES: String(after + 1_000_000) });
    const accepted = await eventually("accept", 30_000, async () => expectJson(await h1.post(`/ownership-transfers/${id}/accept`, { confirmName: "store", password }, { token: to.token }), 200, "accept"));
    ok(!JSON.stringify(obj(accepted, "accepted")).includes("storage_overage"), "no extra storage when accepting");
    for (let i = 0; i < 60; i++) {
      const filler = randomBytes(30_000).toString("base64");
      expectStatus(await h2.post(`/projects/${projectId}/databases/main/collections/orders/documents`, { filler, i }, { token: senderKey }), 201, `grow ${i}`);
    }
    await eventually("asked again", 90_000, async () => {
      const view = expectJson(await h1.get(`/ownership-transfers/${id}`, { token: to.token }), 200, "transfer");
      equal(view["state"], "pending", "pending again");
      ok(str(view["rescheduleReason"], "rescheduleReason").startsWith("grew:"), "reason says the project grew");
    });
    const asked = await waitForMail(mailDir, to.email, "accept again", seen, 10_000);
    ok(asked.text.includes("costs you more"), "the receiver learns what changed");
    equal(expectJson(await h1.get(`/projects/${projectId}`, { token: from.token }), 200, "project")["role"], "owner", "the project stays with the sender");
    expectJson(await h1.post(`/ownership-transfers/${id}/cancel`, {}, { token: from.token }), 200, "cancel");
  });

  await step("a switch waiting for room leaves the sender in the project and goes ahead once the sender removes what does not fit", async () => {
    const from = sender ?? fail("sender");
    const to = receiver ?? fail("receiver");
    const offer = expectJson(await h1.post("/ownership-transfers", { projectId, toEmail: to.email, confirmName: "store", password }, { token: from.token }), 201, "offer");
    const id = str(offer["id"], "id");
    await eventually("accept", 30_000, async () => expectJson(await h1.post(`/ownership-transfers/${id}/accept`, { confirmName: "store", password }, { token: to.token }), 200, "accept"));
    for (let i = 0; i <= 20; i++) {
      expectJson(await h1.post(`/projects/${projectId}/buckets`, { name: `crate${i}` }, { token: from.token }), 201, `bucket ${i}`);
    }
    await eventually("waiting for room", 90_000, async () => equal(expectJson(await h1.get(`/ownership-transfers/${id}`, { token: from.token }), 200, "transfer")["rescheduleReason"], "no_room:transfer_plan_limit", "the switch waits for room"));
    for (let i = 0; i < 4; i++) {
      expectStatus(await h1.get(`/projects/${projectId}`, { token: from.token }), 200, `the sender keeps using the project while the switch waits (${i})`);
      await delay(holdSeconds * 250);
    }
    const removed = await h1.delete(`/projects/${projectId}/buckets/crate20`, { token: from.token });
    ok(removed.status < 300, `the sender can remove what does not fit (${removed.status})`);
    let fenced = false;
    await eventually("switch after room", 90_000, async () => {
      const probe = await h1.get(`/projects/${projectId}`, { token: from.token });
      fenced ||= probe.status === 409 && str(obj(probe.body, "fence body")["code"], "code") === "ownership_switching";
      equal(expectJson(await h1.get(`/ownership-transfers/${id}`, { token: to.token }), 200, "transfer")["state"], "completed", "completed once it fits");
    });
    ok(fenced, "once room is found the sender is locked out for the usual lead before the switch");
  });
}
