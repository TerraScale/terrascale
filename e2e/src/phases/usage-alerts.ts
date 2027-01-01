import { randomBytes } from "node:crypto";
import fs from "node:fs";
import { createServer } from "node:http";
import type { AddressInfo } from "node:net";
import os from "node:os";
import path from "node:path";
import { arr, equal, num, obj, ok, str, type JsonObject } from "../assert.ts";
import { ClusterNode } from "../cluster.ts";
import type { Context } from "../context.ts";
import { expectJson, expectStatus, HttpClient } from "../http.ts";
import { linkToken, waitForMail } from "../mail.ts";
import type { Step } from "../runner.ts";
import { PLATFORM_OWNER_EMAIL, reservePorts, resolveDotnetRoot, resolveServerBinary, serverLimits, startLimitMs } from "../server.ts";
import { upgradeToPro } from "./files-billing.ts";

type UsageAlertsCluster = {
  readonly nodes: readonly HttpClient[];
  readonly ownerToken: string;
  readonly customerToken: string;
  readonly customerEmail: string;
  readonly mailDir: string;
};

type Alert = { readonly resource: string; readonly percent: number; readonly assignedPlan: boolean };

const delay = (ms: number): Promise<void> => new Promise((resolve) => setTimeout(resolve, ms));
const platform = "/projects/00000000000000000000000001/databases/system/collections";

async function until<T>(label: string, timeoutMs: number, probe: () => Promise<T | undefined>): Promise<T> {
  const deadline = Date.now() + timeoutMs;
  while (Date.now() < deadline) {
    const value = await probe();
    if (value !== undefined) {
      return value;
    }
    await delay(250);
  }
  throw new Error(`${label}: not reached within ${timeoutMs}ms`);
}

const restsAfterMs = 11_000;

export async function usageAlertsPhase(_ctx: Context, step: Step): Promise<void> {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), "terrascale-alerts-e2e-"));
  const nodes: ClusterNode[] = [];
  try {
    const [p1, i1, p2, i2] = (await reservePorts(4)).ports;
    ok(p1 !== undefined && i1 !== undefined && p2 !== undefined && i2 !== undefined, "four reserved ports");
    const writeFile = (name: string, content: string): string => {
      const file = path.join(root, name);
      fs.writeFileSync(file, content, { mode: 0o600 });
      return file;
    };
    const mailDir = path.join(root, "mail");
    fs.mkdirSync(mailDir);
    const env = {
      TS_STRIPE_WEBHOOK_SECRET: serverLimits.stripeWebhookSecret,
      TS_STRIPE_PRICE_PRO: serverLimits.stripeProPriceId,
      TS_MASTER_KEY_FILE: writeFile("master_key", `alerts-master-${randomBytes(24).toString("hex")}`),
      TS_PEER_SECRET_FILE: writeFile("peer_secret", `alerts-peer-${randomBytes(24).toString("hex")}`),
      TS_PEERS_FILE: writeFile("peers.json", JSON.stringify([
        { nodeId: "gru-1", region: "gru", host: "127.0.0.1", internalHttpPort: i1 },
        { nodeId: "fra-1", region: "fra", host: "127.0.0.1", internalHttpPort: i2 },
      ])),
      TS_REPLICATION_INTERVAL_MS: "250",
      TS_INTERNAL_BIND: "127.0.0.1",
      TS_OIDC_ISSUER: "http://alerts-cluster.test",
      TS_PLATFORM_OWNER_EMAIL: PLATFORM_OWNER_EMAIL,
      TS_SMTP_CAPTURE_DIR: mailDir,
      TS_AUTH_RATE_LIMIT_PER_MINUTE: "6000",
      TS_PLATFORM_SPLIT: "true",
      TS_TENANCY_AUTHORITY_NODE: "gru-1",
      TS_METRICS_FLUSH_INTERVAL_SECONDS: "1",
      TS_USAGE_ALERT_INTERVAL_SECONDS: "1",
      TS_WEBHOOKS_ALLOW_LOOPBACK: "true",
    };
    for (const [region, port, internalPort] of [["gru", p1, i1], ["fra", p2, i2]] as const) {
      const dataDir = path.join(root, `${region}-data`);
      fs.mkdirSync(dataDir);
      nodes.push(new ClusterNode(resolveServerBinary(), resolveDotnetRoot(), { name: `${region}-1`, region, port, internalPort, dataDir, env: { ...env, TS_INTERNAL_PORT: String(internalPort) } }));
    }
    const clients = nodes.map((node) => new HttpClient(node.url));
    const [gru] = clients;
    ok(gru !== undefined, "gru-1");
    const customerEmail = `alerts-${randomBytes(4).toString("hex")}@example.com`;
    let ownerToken = "";
    let customerToken = "";

    await step("boot two regions with a Pro customer and the platform owner", async () => {
      await Promise.all(nodes.map(async (node) => {
        node.start();
        await node.waitReady(startLimitMs);
      }));
      const customer = expectJson(await gru.post("/auth/register", { email: customerEmail, password: "correct-horse-battery-staple", name: "Alerts" }), 201, "register customer");
      customerToken = str(customer["token"], "customer token");
      const verification = await waitForMail(mailDir, customerEmail, "Verify", new Set<string>(), 15_000);
      expectStatus(await gru.post("/auth/verify-email", { token: linkToken(verification, "/verify-email") }, { token: customerToken }), 200, "verify customer");
      expectJson(await gru.post("/projects", { name: "personal" }, { token: customerToken }), 201, "personal project");
      await upgradeToPro(gru, str(obj(customer["user"], "user")["id"], "customer id"));
      expectStatus(await gru.post("/auth/login/code", { email: PLATFORM_OWNER_EMAIL }), 202, "request platform owner code");
      const signIn = await waitForMail(mailDir, PLATFORM_OWNER_EMAIL, "sign-in code", new Set<string>(), 15_000);
      const code = str(/Sign-in code:\s*([0-9]{6})/.exec(signIn.text)?.[1], "owner sign-in code");
      ownerToken = str(expectJson(await gru.post("/auth/login/code/verify", { email: PLATFORM_OWNER_EMAIL, code }), 200, "owner code login")["token"], "owner token");
    });
    await usageAlertsStep(step, { nodes: clients, ownerToken, customerToken, customerEmail, mailDir });
  } finally {
    await Promise.all(nodes.map((node) => node.stop()));
    fs.rmSync(root, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 });
  }
}

async function usageAlertsStep(step: Step, cluster: UsageAlertsCluster): Promise<void> {
  await step("usage alerts send one mail and one webhook per new level, only the highest, while two servers check at the same time", async () => {
    const [h1, h2] = cluster.nodes;
    ok(h1 !== undefined && h2 !== undefined, "two nodes");
    const owner = { token: cluster.ownerToken };
    const customer = { token: cluster.customerToken };
    const hooks: JsonObject[] = [];
    const receiver = createServer((req, res) => {
      const chunks: Buffer[] = [];
      req.on("data", (chunk: Buffer) => chunks.push(chunk));
      req.on("end", () => {
        hooks.push(obj(JSON.parse(Buffer.concat(chunks).toString("utf8")), "webhook body"));
        res.writeHead(200).end();
      });
    });
    await new Promise<void>((resolve) => receiver.listen(0, "127.0.0.1", resolve));
    const plans = arr(expectJson(await h1.post(`${platform}/plans/query`, { where: { op: "Eq", field: "slug", value: "hobby" } }, owner), 200, "hobby plan")["items"], "plans");
    const hobbyDoc = obj(plans[0], "hobby plan doc");
    const hobby = typeof hobbyDoc["data"] === "object" && hobbyDoc["data"] !== null ? obj(hobbyDoc["data"], "hobby fields") : hobbyDoc;
    const planDoc = `${platform}/plans/documents/${str(hobbyDoc["id"], "hobby id")}`;
    const [requestLimit, storageLimit] = [200, 4_000_000];
    ok(typeof hobby["max_monthly_requests"] === "number" && typeof hobby["max_storage_bytes"] === "number", "hobby limits to restore");
    try {
      expectStatus(await h1.send("PATCH", planDoc, { ...owner, json: { max_monthly_requests: requestLimit, max_storage_bytes: storageLimit } }), 200, "small hobby limits");
      const projectId = str(expectJson(await h1.post("/projects", { name: "alerts" }, customer), 201, "customer team project")["id"], "alerts project");
      expectJson(await h1.send("PUT", `/billing/project-plans/${projectId}`, { ...owner, json: { planSlug: "hobby", note: "e2e alerts" } }), 200, "assign hobby");
      const usage = async (http: HttpClient): Promise<JsonObject> => expectJson(await http.get(`/projects/${projectId}/usage`, customer), 200, "project usage");
      for (const http of [h1, h2]) {
        await until("both servers apply the small assigned plan", 20_000, async () =>
          num(obj((await usage(http))["limits"], "limits")["maxMonthlyRequests"], "max requests") === requestLimit ? true : undefined);
      }
      const { port } = receiver.address() as AddressInfo;
      expectJson(await h1.post(`/projects/${projectId}/webhooks`, { url: `http://127.0.0.1:${port}/hook`, events: ["usage.threshold"] }, customer), 201, "usage webhook");
      const db = `/projects/${projectId}/databases/main`;
      equal(expectJson(await h2.post(`/projects/${projectId}/databases`, { name: "main", regions: ["fra"] }, customer), 201, "database")["regions"], ["fra"], "database on fra-1, the node that checks alerts");
      expectJson(await h2.post(`${db}/collections`, { name: "notes", mode: "Schemaless" }, customer), 201, "collection");
      let sent = 0;
      const query = async (): Promise<number> => {
        sent += 1;
        return (await (sent % 2 === 0 ? h1 : h2).post(`${db}/collections/notes/query`, {}, customer)).status;
      };
      const state = async (resource: string): Promise<JsonObject | undefined> => {
        const res = await h2.get(`${platform}/request_alerts/documents/usage_${resource}_${projectId}`, owner);
        return res.status === 200 ? obj(obj(res.body, "alert state")["data"], "alert state data") : undefined;
      };
      expectStatus(await h1.post(`/projects/${projectId}/buckets`, { name: "blobs" }, customer), 201, "bucket");
      expectStatus(await h1.send("PUT", `/projects/${projectId}/buckets/blobs/objects/seed.bin`, { ...customer, body: new Uint8Array(2_000_000) }), 200, "50% upload");
      const baseline = await until("first check records the present levels", 90_000, async () => {
        await query();
        await delay(1_500);
        const [ops, storage] = [await state("ops"), await state("storage")];
        return ops !== undefined && storage !== undefined ? [ops, storage] : undefined;
      });
      equal(baseline.map((doc) => doc["threshold"]), [0, 0], "first check is silent below 80%");

      const alerts = (): Alert[] => {
        const seen = new Map<string, Alert>();
        for (const hook of hooks.filter((body) => body["type"] === "usage.threshold")) {
          const data = obj(hook["data"], "usage.threshold data");
          seen.set(str(hook["id"], "event id"), { resource: str(data["resource"], "resource"), percent: num(data["percent"], "percent"), assignedPlan: data["assignedPlan"] === true });
        }
        return [...seen.values()];
      };
      const mails = (): string[] => fs.readdirSync(cluster.mailDir).filter((file) => file.endsWith(".json"))
        .map((file) => obj(JSON.parse(fs.readFileSync(path.join(cluster.mailDir, file), "utf8")), "mail"))
        .filter((mail) => mail["to"] === cluster.customerEmail && str(mail["subject"], "subject").includes("% of your TerraScale"))
        .map((mail) => str(mail["subject"], "subject"));
      const expectAlerts = async (label: string, expected: Alert[], subjects: string[]): Promise<void> => {
        await until(label, 90_000, async () => (alerts().length >= expected.length && mails().length >= subjects.length ? true : undefined));
        equal(alerts(), expected, `${label}: webhooks`);
        equal(mails().sort(), [...subjects].sort(), `${label}: mails`);
      };

      await delay(restsAfterMs);
      const before = num((await usage(h2))["storageBytes"], "stored bytes");
      const topObject = `/projects/${projectId}/buckets/blobs/objects/top.bin`;
      const top = Math.floor(storageLimit * 0.93) - before;
      ok(before < storageLimit * 0.8 && top > 0, "below 80% before the 93% upload");
      expectStatus(await h2.send("PUT", topObject, { ...customer, body: new Uint8Array(top) }), 200, "93% upload");
      const storage90 = { resource: "storage", percent: 90, assignedPlan: true };
      const storageMail = "You've reached 90% of your TerraScale storage allowance";
      await until("storage alert", 90_000, async () => {
        await query();
        await delay(1_500);
        return alerts().length > 0 ? true : undefined;
      });
      await expectAlerts("a jump from 50% to 93% sends only 90%", [storage90], [storageMail]);

      for (let i = 0; i < 2; i += 1) {
        for (const [level, change] of [
          [0, () => h2.delete(topObject, customer)],
          [90, () => h2.send("PUT", topObject, { ...customer, body: new Uint8Array(top) })],
        ] as const) {
          ok([200, 204].includes((await change()).status), `storage change towards ${level}%`);
          await until(`storage state ${level}`, 90_000, async () => {
            await query();
            await delay(1_500);
            return obj(await state("storage"), "storage state")["threshold"] === level ? true : undefined;
          });
        }
      }
      await until("one webhook for each time over the level", 90_000, async () => (alerts().length === 3 ? true : undefined));
      await expectAlerts("storage goes over 90% three times, one mail", [storage90, storage90, storage90], [storageMail]);

      const storage100 = { resource: "storage", percent: 100, assignedPlan: true };
      const fullMail = "You've reached 100% of your TerraScale storage allowance";
      const levelAt = async (limit: number, level: number): Promise<void> => {
        expectStatus(await h1.send("PATCH", planDoc, { ...owner, json: { max_storage_bytes: limit } }), 200, `storage limit for ${level}%`);
        await until(`storage state ${level}`, 90_000, async () => {
          await query();
          await delay(1_500);
          return obj(await state("storage"), "storage state")["threshold"] === level ? true : undefined;
        });
      };
      const expected: Alert[] = [storage90, storage90, storage90];
      const subjects = [storageMail];
      for (const [hoursAgo, mailed] of [[undefined, true], [23, false], [25, true]] as const) {
        if (hoursAgo !== undefined) {
          await levelAt(storageLimit * 2, 0);
          const mark = `100@${Math.floor(Date.now() / 1_000) - hoursAgo * 3_600}`;
          expectStatus(await h2.send("PATCH", `${platform}/request_alerts/documents/usage_storage_${projectId}`, { ...owner, json: { mailed: mark } }), 200, `the mail was sent ${hoursAgo} hours ago`);
        }
        await levelAt(storageLimit * 0.9, 100);
        expected.push(storage100);
        if (mailed) subjects.push(fullMail);
        await expectAlerts(`100% again, last mail ${hoursAgo ?? "never"} hours ago`, expected, subjects);
      }
      await levelAt(storageLimit, 90);

      const opsMail = (percent: number): string => `You've reached ${String(percent)}% of your TerraScale database operation allowance`;
      const settled = (least: number): Promise<number> => {
        let [count, since] = [-1, 0];
        return until("operation count settles", 30_000, async () => {
          const now = num((await usage(h1))["monthlyRequests"], "requests");
          if (now !== count) {
            [count, since] = [now, Date.now()];
          }
          return count >= least && Date.now() - since >= 2_000 ? count : undefined;
        });
      };
      let counted = await settled(0);
      for (const percent of [80, 90]) {
        const target = (requestLimit * percent) / 100;
        while (counted < target) {
          for (let i = counted; i < target; i += 1) {
            ok((await query()) !== 402, "queries pass below the limit");
          }
          counted = await settled(0);
        }
        ok(counted < target + requestLimit / 10, `still below the next level at ${String(percent)}%`);
        expected.push({ resource: "operations", percent, assignedPlan: true });
        subjects.push(opsMail(percent));
        await expectAlerts(`operations reach ${String(percent)}%`, expected, subjects);
        ok((await query()) !== 402, "one more query triggers another check");
        counted = await settled(counted + 1);
        await expectAlerts(`no repeat after ${String(percent)}%`, expected, subjects);
      }
      await until("operations reach the limit", 60_000, async () => {
        for (let i = 0; i < 5; i += 1) {
          if ((await query()) === 402) {
            return true;
          }
        }
        return undefined;
      });
      expected.push({ resource: "operations", percent: 100, assignedPlan: true });
      subjects.push(opsMail(100));
      await expectAlerts("operations reach 100%", expected, subjects);
      await delay(3_000);
      await expectAlerts("nothing more follows", expected, subjects);
      equal(obj(await state("ops"), "ops state")["threshold"], 100, "state holds the highest level");
      equal(obj(await state("storage"), "storage state")["threshold"], 90, "storage state holds 90");
      expectStatus(await h1.delete(`/billing/project-plans/${projectId}`, owner), 204, "clear assigned plan");
      expectStatus(await h1.delete(`/projects/${projectId}`, customer), 200, "delete alerts project");
    } finally {
      receiver.close();
      await h1.send("PATCH", planDoc, { ...owner, json: { max_monthly_requests: hobby["max_monthly_requests"], max_storage_bytes: hobby["max_storage_bytes"] } });
    }
  });
}
