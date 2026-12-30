import { randomBytes } from "node:crypto";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { DatabaseSync } from "node:sqlite";
import { equal, obj, ok, str } from "../assert.ts";
import { ClusterNode } from "../cluster.ts";
import type { Context } from "../context.ts";
import { expectJson, HttpClient } from "../http.ts";
import type { Step } from "../runner.ts";
import { reservePorts, resolveDotnetRoot, resolveServerBinary, serverLimits, startLimitMs } from "../server.ts";
import { upgradeToPro } from "./files-billing.ts";

const names = ["gru-1", "gru-2"] as const;

const delay = (ms: number): Promise<void> => new Promise((resolve) => setTimeout(resolve, ms));

const inSystem = (node: ClusterNode, sql: string): string => {
  const db = new DatabaseSync(path.join(node.spec.dataDir, "dbs", "_system.db"), { readOnly: true });
  try {
    return JSON.stringify(db.prepare(sql).all());
  } finally {
    db.close();
  }
};

const plansOf = (node: ClusterNode): string => inSystem(node, "SELECT id, f_slug FROM col_plans ORDER BY f_slug");
const subscriptionsOf = (node: ClusterNode): string => inSystem(node, "SELECT id, f_plan_id, f_status FROM col_subscriptions ORDER BY id");
const waitingOf = (node: ClusterNode): string => inSystem(node, "SELECT collection, reason FROM _ts_deferred_ops WHERE collection IN ('plans', 'subscriptions')");

export async function newServerPhase(_ctx: Context, step: Step): Promise<void> {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), "terrascale-new-server-"));
  const nodes: ClusterNode[] = [];
  try {
    await runNewServer(root, nodes, step);
  } finally {
    await Promise.all(nodes.map((node) => node.stop()));
    fs.rmSync(root, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 });
  }
}

async function runNewServer(root: string, nodes: ClusterNode[], step: Step): Promise<void> {
  const { ports } = await reservePorts(names.length * 2);
  const port = (index: number): number => {
    const found = ports[index];
    ok(found !== undefined, `reserved port ${index}`);
    return found;
  };
  const peersFile = path.join(root, "peers.json");
  fs.writeFileSync(peersFile, JSON.stringify(names.map((nodeId, i) => ({ nodeId, region: "gru", host: "127.0.0.1", internalHttpPort: port(i * 2 + 1) }))));
  const shared = {
    TS_MASTER_KEY: randomBytes(24).toString("hex"),
    TS_PEER_SECRET: randomBytes(24).toString("hex"),
    TS_INTERNAL_BIND: "127.0.0.1",
    TS_PEERS_FILE: peersFile,
    TS_OIDC_ISSUER: "http://new-server.test",
    TS_TENANCY_AUTHORITY_NODE: "gru-1",
    TS_STRIPE_WEBHOOK_SECRET: serverLimits.stripeWebhookSecret,
    TS_STRIPE_PRICE_PRO: serverLimits.stripeProPriceId,
  };
  names.forEach((name, i) => {
    const dataDir = path.join(root, name);
    fs.mkdirSync(dataDir, { recursive: true });
    nodes.push(new ClusterNode(resolveServerBinary(), resolveDotnetRoot(), { name, region: "gru", port: port(i * 2), internalPort: port(i * 2 + 1), dataDir, env: { ...shared, TS_INTERNAL_PORT: String(port(i * 2 + 1)) } }));
  });
  const node = (index: number): ClusterNode => {
    const found = nodes[index];
    ok(found !== undefined, `node ${index}`);
    return found;
  };
  const at = (index: number): HttpClient => new HttpClient(node(index).url);
  const planOn = async (index: number, token: string): Promise<string> =>
    str(obj(expectJson(await at(index).get("/billing/subscription", { token }), 200, `billing on ${node(index).spec.name}`), "billing")["planSlug"], "plan");
  const equalSoon = async (label: string, read: (from: ClusterNode) => string): Promise<void> => {
    const deadline = Date.now() + 20_000;
    while (read(node(0)) !== read(node(1)) && Date.now() < deadline) {
      await delay(200);
    }
    equal(read(node(1)), read(node(0)), label);
  };

  await step("two servers that start for the first time at the same moment have the same plans", async () => {
    nodes.forEach((each) => each.start());
    await Promise.all(nodes.map((each) => each.waitReady(startLimitMs)));
    await equalSoon("plans of both servers", plansOf);
    nodes.forEach((each) => equal(waitingOf(each), "[]", `nothing waits on ${each.spec.name}`));
  });

  await step("a new, empty server knows the paid plan of an account and keeps its subscription", async () => {
    const registered = expectJson(await at(0).post("/auth/register", { email: `new-${randomBytes(4).toString("hex")}@example.com`, password: "correct-horse-battery-staple", name: "New" }), 201, "register");
    const token = str(registered["token"], "session");
    await upgradeToPro(at(0), str(obj(registered["user"], "user")["id"], "user id"));
    equal(await planOn(0, token), "pro", "plan on gru-1");
    await equalSoon("subscriptions of both servers", subscriptionsOf);
    const plans = plansOf(node(0));
    await node(1).stop();
    fs.rmSync(node(1).spec.dataDir, { recursive: true, force: true });
    fs.mkdirSync(node(1).spec.dataDir, { recursive: true });
    node(1).start();
    await node(1).waitReady(startLimitMs);
    equal(await planOn(1, token), "pro", "plan on the new server");
    equal(plansOf(node(1)), plans, "plans of the new server");
    await equalSoon("subscriptions of the new server", subscriptionsOf);
    equal(plansOf(node(0)), plans, "plans of gru-1 stay");
    nodes.forEach((each) => equal(waitingOf(each), "[]", `nothing waits on ${each.spec.name}`));
  });

  await step("a server is ready and answers although its check of the plans fails", async () => {
    const token = str(expectJson(await at(0).post("/auth/register", { email: `ready-${randomBytes(4).toString("hex")}@example.com`, password: "correct-horse-battery-staple", name: "Ready" }), 201, "register")["token"], "session");
    await node(0).stop();
    const db = new DatabaseSync(path.join(node(0).spec.dataDir, "dbs", "_system.db"));
    db.exec(`INSERT INTO _ts_deferred_ops (op_id, source_peer, source_seq, origin_node, hlc, kind, collection, doc_id, payload, created_at, reason, first_deferred_at, last_attempt_at, next_attempt_at)
      VALUES ('unreadable', 'gru-2', 0, 'gru-2', 1, 'doc_insert', 'plans', 'unreadable', 'unreadable', '2020-01-01', 'test', '2020-01-01', '2020-01-01', '9999-01-01')`);
    db.close();
    node(0).start();
    await node(0).waitReady(startLimitMs);
    equal(await planOn(0, token), "free", "plan while the check fails");
    const deadline = Date.now() + 10_000;
    while (!node(0).logs.dump().includes("could not be checked") && Date.now() < deadline) {
      await delay(200);
    }
    ok(node(0).logs.dump().includes("could not be checked"), "the failed check is in the log");
    expectJson(await at(0).get("/ready"), 200, "ready after the failed check");
  });
}
