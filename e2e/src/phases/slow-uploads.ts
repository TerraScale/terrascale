import fs from "node:fs";
import http from "node:http";
import os from "node:os";
import path from "node:path";
import { equal, ok, str } from "../assert.ts";
import { ClusterNode } from "../cluster.ts";
import type { Context } from "../context.ts";
import { expectJson, HttpClient } from "../http.ts";
import type { Step } from "../runner.ts";
import { reservePorts, resolveDotnetRoot, resolveServerBinary, startLimitMs } from "../server.ts";
import { createTenant } from "../tenant.ts";

const delay = (ms: number): Promise<void> => new Promise((resolve) => setTimeout(resolve, ms));
const count = (logs: string, event: number): number => logs.split(`"EventId":${event},`).length - 1;

export async function slowUploadsPhase(_ctx: Context, step: Step): Promise<void> {
  await step("slow uploads that are still arriving after 30 s log a warning each and raise no alert", async () => {
    const root = fs.mkdtempSync(path.join(os.tmpdir(), "terrascale-slow-uploads-e2e-"));
    const [port] = (await reservePorts(1)).ports;
    ok(port !== undefined, "one reserved port");
    const dataDir = path.join(root, "data");
    fs.mkdirSync(dataDir);
    const node = new ClusterNode(resolveServerBinary(), resolveDotnetRoot(), { name: "slow-1", region: "local", port, internalPort: undefined, dataDir, env: { TS_S3_LOCAL_DIR: path.join(root, "s3") } });
    const requests: http.ClientRequest[] = [];
    const timers: NodeJS.Timeout[] = [];
    try {
      node.start();
      await node.waitReady(startLimitMs);
      const api = new HttpClient(node.url);
      const { projectId, key: token } = await createTenant(api, "slow", "main");
      const documents = `/projects/${projectId}/databases/main/collections/notes/documents`;
      expectJson(await api.post(`/projects/${projectId}/databases/main/collections`, { name: "notes", mode: "Schemaless" }, { token }), 201, "create notes");
      const body = Buffer.from(JSON.stringify({ text: "x".repeat(59_989) }));
      equal(body.length, 60_000, "a 60000 byte document");
      for (let i = 0; i < 8; i += 1) {
        const req = http.request(`${node.url}${documents}`, { method: "POST", headers: { authorization: `Bearer ${str(token, "token")}`, "content-type": "application/json", "content-length": String(body.length) } });
        req.on("error", () => undefined);
        requests.push(req);
        let sent = 0;
        timers.push(setInterval(() => {
          if (sent < body.length) {
            req.write(body.subarray(sent, sent + 60));
            sent += 60;
          }
        }, 100));
      }
      const started = Date.now();
      while (count(node.logs.dump(), 9021) < 8) {
        ok(Date.now() - started < 60_000, `each slow upload logs warning 9021 within 60 s (seen ${count(node.logs.dump(), 9021)})`);
        await delay(1_000);
      }
      equal(count(node.logs.dump(), 9020), 0, "no slow upload raises alert 9020");
    } catch (error) {
      throw new Error(`${error instanceof Error ? error.message : String(error)}\n${node.logs.dump()}`);
    } finally {
      timers.forEach(clearInterval);
      requests.forEach((req) => req.destroy());
      await node.stop();
      fs.rmSync(root, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 });
    }
  });
}
