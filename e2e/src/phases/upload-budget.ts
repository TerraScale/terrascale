import { createHash, randomBytes } from "node:crypto";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { arr, equal, num, obj, ok, str, type JsonObject } from "../assert.ts";
import { ClusterNode } from "../cluster.ts";
import type { Context } from "../context.ts";
import { expectJson, expectStatus, HttpClient } from "../http.ts";
import { ObjectStoreCapture } from "../object-store.ts";
import type { Step } from "../runner.ts";
import { reservePorts, resolveDotnetRoot, resolveServerBinary, startLimitMs } from "../server.ts";
import { createTenant } from "../tenant.ts";

type LedgerHour = { Hour: number; Bytes: number };

const slotBytes = 8_192;
const checksumChars = 64;
const heldEvent = '"EventId":7460,';

function editLedger(file: string, edit: (hours: LedgerHour[]) => void): void {
  const raw = fs.readFileSync(file, "latin1");
  const slots = [0, slotBytes].map((at) => raw.slice(at + checksumChars, at + slotBytes).trim()).filter((body) => body.length > 0);
  const states = slots.map((body) => obj(JSON.parse(body), "ledger")).sort((a, b) => num(b["Sequence"], "sequence") - num(a["Sequence"], "sequence"));
  const newest = states[0];
  if (newest === undefined) throw new Error("upload ledger is empty");
  edit(arr(newest["Hours"], "ledger hours") as unknown as LedgerHour[]);
  const body = JSON.stringify(newest).padEnd(slotBytes - checksumChars, " ");
  const slot = createHash("sha256").update(body, "latin1").digest("hex") + body;
  fs.writeFileSync(file, slot + slot, "latin1");
}

export async function uploadBudgetPhase(_ctx: Context, step: Step): Promise<void> {
  await step("upload budget: background uploads stop at the limit, customer writes continue, and a crash does not reset it", async () => {
    const root = fs.mkdtempSync(path.join(os.tmpdir(), "terrascale-uploads-e2e-"));
    const store = await ObjectStoreCapture.start();
    const [port, internalPort] = (await reservePorts(2)).ports;
    ok(port !== undefined && internalPort !== undefined, "two reserved ports");
    const peerSecret = `uploads-peer-${randomBytes(24).toString("hex")}`;
    const secretFile = path.join(root, "peer_secret");
    fs.writeFileSync(secretFile, peerSecret, { mode: 0o600 });
    const dataDir = path.join(root, "data");
    fs.mkdirSync(dataDir);
    const node = new ClusterNode(resolveServerBinary(), resolveDotnetRoot(), {
      name: "uploads-1", region: "local", port, internalPort, dataDir,
      env: {
        TS_INTERNAL_PORT: String(internalPort), TS_INTERNAL_BIND: "127.0.0.1", TS_PEER_SECRET_FILE: secretFile,
        TS_S3_ENDPOINT: store.url, TS_S3_BUCKET: "e2e", TS_S3_ACCESS_KEY: "e2e", TS_S3_SECRET_KEY: "e2e-secret",
      },
    });
    const http = new HttpClient(node.url);
    const internal = new HttpClient(str(node.internalUrl, "internal url"));
    const boot = async (): Promise<void> => {
      node.start();
      await node.waitReady(startLimitMs);
    };
    const metrics = async (): Promise<JsonObject> => expectJson(await internal.get("/internal/metrics", { headers: { "x-terrascale-peer-secret": peerSecret } }), 200, "metrics");
    const uploads = async (): Promise<JsonObject> => obj((await metrics())["objectUploads"], "objectUploads");
    const ledger = path.join(dataDir, "object-uploads.ledger");
    try {
      await boot();
      const { projectId, key: token } = await createTenant(http, "uploads", "main");
      const base = `/projects/${projectId}/databases/main`;
      expectJson(await http.post(`${base}/collections`, { name: "notes", mode: "Schemaless" }, { token }), 201, "create notes");
      const write = async (id: string): Promise<void> => {
        expectJson(await http.post(`${base}/collections/notes/documents`, { id, text: randomBytes(100_000).toString("hex") }, { token }), 201, `write ${id}`);
      };
      const backup = (): ReturnType<HttpClient["post"]> => http.post(`${base}/backups`, {}, { token });
      const evict = (): ReturnType<HttpClient["post"]> => http.post(`${base}/evict`, {}, { token });
      await write("first");
      store.failNextUpload = true;
      const firstBackup = expectJson(await backup(), 201, "backup after one failed attempt");
      const compressedBytes = num(firstBackup["compressedBytes"], "compressedBytes");
      const counted = await uploads();
      ok(store.background.requests >= 2, "the failed attempt was sent again");
      equal([counted["windowPuts"], counted["windowBytes"]], [store.background.requests, store.background.bytes], "every attempt is counted, failed ones too");
      const budgetBytes = num(counted["budgetBytes"], "budgetBytes");
      equal([budgetBytes, counted["exhausted"]], [4 * 1024 ** 3, false], "a small node gets the floor");

      await node.stop();
      const seeded = budgetBytes - Math.max(compressedBytes + 16_384, Math.round(compressedBytes * 1.35));
      editLedger(ledger, (hours) => hours.forEach((hour, i) => (hour.Bytes = i === 0 ? seeded : 0)));
      await boot();
      expectJson(await evict(), 200, "the last eviction that fits");
      await write("second");
      const sent = { ...store.background };
      for (const refused of [await evict(), await backup(), await evict()]) {
        expectStatus(refused, 503, "background upload over the limit");
        equal(obj(refused.body, "refusal")["code"], "upload_budget_exhausted", "typed refusal");
        ok(Number(refused.headers.get("retry-after")) > 0, "Retry-After on a refusal");
      }
      equal(store.background, sent, "a refused upload sends nothing");
      equal(expectJson(await http.get(`${base}/storage`, { token }), 200, "storage")["tier"], "hot", "a refused eviction keeps the local database");
      await write("third");
      const bucket = `/projects/${projectId}/buckets/files`;
      expectJson(await http.post(`/projects/${projectId}/buckets`, { name: "files" }, { token }), 201, "create bucket");
      const file = randomBytes(9 * 1024 * 1024);
      expectJson(await http.send("PUT", `${bucket}/objects/a.bin`, { token, body: file }), 200, "customer upload over the limit");
      ok((await http.binary(`${bucket}/objects/a.bin`, token)).bytes.equals(file), "customer file round trip");
      equal(node.logs.dump().split(heldEvent).length - 1, 1, "one error for the whole hold");
      const before = await metrics();
      const held = obj(before["objectUploads"], "objectUploads");
      ok(held["exhausted"] === true && num(held["windowBytes"], "windowBytes") <= budgetBytes && num(held["refusedTotal"], "refusedTotal") >= 3, `held within the limit (${JSON.stringify(held)})`);
      const customer = obj(before["objectStorage"], "objectStorage");
      equal([customer["customerUploadPuts"], customer["customerUploadBytes"]], [store.customer.requests, store.customer.bytes], "customer uploads are counted");

      await node.kill();
      await boot();
      const after = await uploads();
      equal([after["windowBytes"], after["windowPuts"], after["exhausted"]], [held["windowBytes"], held["windowPuts"], true], "a crash keeps the window");
      expectStatus(await backup(), 503, "still held after the crash");
      equal(store.background, sent, "nothing was sent after the crash");

      await node.stop();
      editLedger(ledger, (hours) => hours.forEach((hour) => (hour.Hour -= 30)));
      await boot();
      expectJson(await backup(), 201, "uploads resume once the window moved");
      equal((await uploads())["exhausted"], false, "no longer held");
      equal(arr(expectJson(await http.post(`${base}/collections/notes/query`, { select: ["id"] }, { token }), 200, "notes")["items"], "notes").length, 3, "every write survived");
    } catch (error) {
      throw new Error(`${error instanceof Error ? error.message : String(error)}\n${node.logs.dump()}`);
    } finally {
      await node.stop();
      await store.close();
      fs.rmSync(root, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 });
    }
  });
}
