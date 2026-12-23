import { createServer } from "node:http";
import type { AddressInfo } from "node:net";
import fs from "node:fs";
import path from "node:path";
import { arr, equal, num, obj, ok, str, type JsonObject } from "../assert.ts";
import { expectJson, expectStatus, type HttpClient } from "../http.ts";
import type { Step } from "../runner.ts";

export type UsageAlertsCluster = {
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

export async function usageAlertsStep(step: Step, cluster: UsageAlertsCluster): Promise<void> {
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
        await delay(3_000);
        equal(alerts(), expected, `${label}: webhooks`);
        equal(mails().sort(), [...subjects].sort(), `${label}: mails`);
      };

      const before = num((await usage(h2))["storageBytes"], "stored bytes");
      const top = Math.floor(storageLimit * 0.93) - before;
      ok(before < storageLimit * 0.8 && top > 0, "below 80% before the 93% upload");
      expectStatus(await h2.send("PUT", `/projects/${projectId}/buckets/blobs/objects/top.bin`, { ...customer, body: new Uint8Array(top) }), 200, "93% upload");
      const storage90 = { resource: "storage", percent: 90, assignedPlan: true };
      const storageMail = "You've reached 90% of your TerraScale storage allowance";
      await until("storage alert", 90_000, async () => {
        await query();
        await delay(1_500);
        return alerts().length > 0 ? true : undefined;
      });
      await expectAlerts("a jump from 50% to 93% sends only 90%", [storage90], [storageMail]);

      const opsMail = (percent: number): string => `You've reached ${String(percent)}% of your TerraScale database operation allowance`;
      const expected: Alert[] = [storage90];
      const subjects = [storageMail];
      const settled = (): Promise<number> => until("operation count settles", 30_000, async () => {
        const first = num((await usage(h1))["monthlyRequests"], "requests");
        await delay(2_000);
        return num((await usage(h1))["monthlyRequests"], "requests") === first ? first : undefined;
      });
      for (const percent of [80, 90]) {
        const target = (requestLimit * percent) / 100;
        for (let counted = await settled(); counted < target; counted = await settled()) {
          ok(counted < target + requestLimit / 10, `below the next level before reaching ${String(percent)}%`);
          for (let i = counted; i < target; i += 1) {
            ok((await query()) !== 402, "queries pass below the limit");
          }
        }
        ok((await settled()) < target + requestLimit / 10, `still below the next level at ${String(percent)}%`);
        expected.push({ resource: "operations", percent, assignedPlan: true });
        subjects.push(opsMail(percent));
        await expectAlerts(`operations reach ${String(percent)}%`, expected, subjects);
        ok((await query()) !== 402, "one more query triggers another check");
        await delay(4_000);
        equal(alerts().length, expected.length, `no repeat after ${String(percent)}%`);
      }
      await until("operations reach the limit", 60_000, async () => ((await query()) === 402 ? true : undefined));
      expected.push({ resource: "operations", percent: 100, assignedPlan: true });
      subjects.push(opsMail(100));
      await expectAlerts("operations reach 100%", expected, subjects);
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
