import { randomUUID } from "node:crypto";
import { arr, equal, obj, ok, str, type JsonObject } from "../assert.ts";
import { expectJson, expectStatus, HttpClient } from "../http.ts";
import { linkToken, waitForMail } from "../mail.ts";
import type { Step } from "../runner.ts";
import type { Context } from "../context.ts";
import { PLATFORM_OWNER_EMAIL, resolveServerBinary, ServerProcess, startLimitMs } from "../server.ts";
import { SseStream } from "../sse.ts";
import {
  deployWasmRelease,
  parseJsonReply,
  prepareWasmFixtures,
  RawWebSocket,
  sendToApp,
  withWasmMarker,
  type WasmFixtures,
} from "../wasm-fixtures.ts";
import { WasmServices } from "../wasm-services.ts";
import { ServerClock } from "../server-clock.ts";

function buildRealtimeManifest(name: string, streamUrl: string): JsonObject {
  return {
    abi: 2,
    name,
    wire: "json",
    instances: "long-lived",
    limits: { memoryMb: 128, timeoutMs: 30_000, concurrency: 16 },
    databases: { main: { name: "appdb", access: "write" } },
    buckets: { files: { name: "uploads", access: "write" } },
    fetch: { allow: [new URL(streamUrl).host] },
    sockets: { origins: ["http://localhost"] },
    crons: [{ name: "heartbeat", schedule: "* * * * *", timezone: "UTC", export: "on_cron" }],
    queues: [{ name: "orders", database: "main", export: "on_queue_message", maxAttempts: 3, concurrency: 2 }],
  };
}

async function requireFixtures(pending: Promise<PromiseSettledResult<WasmFixtures>>): Promise<WasmFixtures> {
  const result = await pending;
  if (result.status === "rejected") {
    throw new Error(`failed to build wasm fixtures: ${result.reason instanceof Error ? result.reason.message : String(result.reason)}`);
  }
  return result.value;
}

async function bootstrapOwner(http: HttpClient, mailDir: string): Promise<{ readonly token: string; readonly userId: string }> {
  const seen = new Set<string>();
  expectStatus(await http.post("/auth/login/magic", { email: PLATFORM_OWNER_EMAIL }), 202, "request owner magic link");
  const mail = await waitForMail(mailDir, PLATFORM_OWNER_EMAIL, "Sign in to TerraScale", seen);
  const auth = expectJson(await http.post("/auth/login/magic/verify", { token: linkToken(mail, "/login/magic") }), 200, "verify owner magic link");
  return {
    token: str(auth["token"], "owner token"),
    userId: str(obj(auth["user"], "owner user")["id"], "owner user id"),
  };
}

export async function wasmAppsRealtimePhase(_ctx: Context, step: Step, fixturePromise = prepareWasmFixtures()): Promise<void> {
  const services = await WasmServices.start();
  const server = await ServerProcess.create(resolveServerBinary());
  try {
    server.start({ ...services.env });
    await server.waitUntilReady(startLimitMs);
    const http = new HttpClient(server.baseUrl);
    const owner = await bootstrapOwner(http, server.mailDir);

    const project = expectJson(await http.post("/projects", { name: "wasm_rt" }, { token: owner.token }), 201, "create realtime project");
    const projectId = str(project["id"], "realtime project id");
    expectStatus(await http.post(`/projects/${projectId}/databases`, { name: "appdb" }, { token: owner.token }), 201, "create appdb");
    for (const name of ["notes", "queue_runs", "cron_runs"]) {
      expectStatus(await http.post(`/projects/${projectId}/databases/appdb/collections`, { name, mode: "Schemaless" }, { token: owner.token }), 201, "create app collection");
    }
    expectStatus(await http.post(`/projects/${projectId}/buckets`, { name: "uploads" }, { token: owner.token }), 201, "create uploads bucket");

    const fixtures = await requireFixtures(fixturePromise);
    const appName = "rt";
    const manifest = buildRealtimeManifest(appName, services.streamUrl);
    const deployed = await deployWasmRelease(http, owner.token, projectId, appName, fixtures.go.bytes, manifest);
    const origin = deployed.url;
    let version = deployed.version;

    await step("update live SSE page after a database write", async () => {
      const stream = await SseStream.open(http.baseUrl, "/live?room=updates", { headers: { Host: origin.host } });
      try {
        await stream.next("initial live render", (ev) => ev.data.includes("live-view"), 5_000);
        const marker = `note-${randomUUID().slice(0, 8)}`;
        parseJsonReply(
          await sendToApp(http.baseUrl, origin, "POST", "/db", {
            body: JSON.stringify({ collection: "notes", data: { title: marker } }),
            headers: { "Content-Type": "application/json" },
          }),
          200,
          "write note to trigger live update",
        );
        const updated = await stream.next("updated live render after write", (ev) => ev.data.includes(marker), 5_000);
        ok(updated.data.includes(marker), "live stream includes newly written note");
      } finally {
        stream.close();
      }
    });

    await step("stream AI proxy responses in passthrough and transform modes", async () => {
      const target = encodeURIComponent(`${services.streamUrl}/chat`);
      const passthrough = await SseStream.open(http.baseUrl, `/proxy?url=${target}`, { headers: { Host: origin.host } });
      try {
        const first = await passthrough.next("passthrough alpha", (ev) => ev.event === "delta" && ev.data === "alpha", 5_000);
        equal(first.data, "alpha", "passthrough proxy forwards alpha chunk");
        const done = await passthrough.next("passthrough done", (ev) => ev.event === "done" && ev.data === "complete", 5_000);
        equal(done.data, "complete", "passthrough proxy forwards done chunk");
      } finally {
        passthrough.close();
      }

      const transformed = await SseStream.open(http.baseUrl, `/proxy?url=${target}&transform=1`, { headers: { Host: origin.host } });
      try {
        const first = await transformed.next("transformed alpha", (ev) => ev.event === "delta" && ev.data === "tx:alpha", 5_000);
        equal(first.data, "tx:alpha", "transform proxy prefixes chunk with tx:");
      } finally {
        transformed.close();
      }
    });

    await step("broadcast messages across a WebSocket room and deliver ts_realtime.publish", async () => {
      const room = `room-${randomUUID().slice(0, 6)}`;
      const wsA = await RawWebSocket.connect(http.baseUrl, origin, `/ws?room=${room}`);
      const wsB = await RawWebSocket.connect(http.baseUrl, origin, `/ws?room=${room}`);
      try {
        wsA.sendText("ping");
        equal(await wsA.nextMessage("sender ack"), "ack:ping", "sender receives ack");
        equal(await wsB.nextMessage("room broadcast"), "room:ping", "peer receives room broadcast");

        const published = parseJsonReply(
          await sendToApp(http.baseUrl, origin, "POST", "/realtime/publish", {
            body: JSON.stringify({ room, event: "notice", data: { text: "fanout" } }),
            headers: { "Content-Type": "application/json" },
          }),
          200,
          "ts_realtime.publish",
        );
        equal(obj(published["result"], "publish result")["delivered"], "accepted", "realtime publish accepted");
        ok((await wsA.nextMessage("realtime fanout A")).includes("fanout"), "socket A receives realtime publish");
        ok((await wsB.nextMessage("realtime fanout B")).includes("fanout"), "socket B receives realtime publish");
      } finally {
        wsA.close();
        wsB.close();
      }
    });

    await step("process queued messages via on_queue_message and verify cron manifest registration", async () => {
      const sdkModule = "../../../sdk/ts/src/client.ts";
      const { createClient } = await import(sdkModule);
      const queue = createClient({ url: http.baseUrl, token: owner.token }).db(projectId, "appdb").queue("orders");
      const sdkMarker = randomUUID();
      const receipt = await queue.send({ orderId: sdkMarker });
      ok(receipt.ok, "native SDK send");
      const jobMarker = `order-${randomUUID().slice(0, 8)}`;
      const sent = parseJsonReply(
        await sendToApp(http.baseUrl, origin, "POST", "/queue/send", {
          body: JSON.stringify({ queue: "orders", payload: { orderId: jobMarker }, dedupeKey: jobMarker }),
          headers: { "Content-Type": "application/json" },
        }),
        200,
        "enqueue order message",
      );
      ok(typeof obj(sent["result"], "enqueue result")["id"] === "string", "queue send returns message id");

      const deadline = Date.now() + 8_000;
      let processed = false;
      while (Date.now() < deadline && !processed) {
        const list = parseJsonReply(await sendToApp(http.baseUrl, origin, "GET", "/queue/items"), 200, "list queue_runs");
        const items = arr(obj(list["result"], "queue_runs page")["items"], "queue_runs items");
        processed = items.some((item) => JSON.stringify(item).includes(jobMarker))
          && items.some((item) => JSON.stringify(item).includes(sdkMarker));
        if (!processed) {
          await new Promise((resolve) => setTimeout(resolve, 150));
        }
      }
      ok(processed, `on_queue_message did not process message ${jobMarker} within 8000ms`);

      const appMeta = expectJson(await http.get(`/projects/${projectId}/apps/${appName}`, { token: owner.token }), 200, "get app metadata");
      const releases = arr(appMeta["releases"], "app releases");
      const activeManifest = obj(obj(releases[0], "active release")["manifest"], "active manifest");
      equal(arr(activeManifest["crons"], "crons").length, 1, "heartbeat cron registered on active release");
    });

    await step("deploy a new release with open live streams and zero failed requests", async () => {
      const stream = await SseStream.open(http.baseUrl, "/live?room=rollout", { headers: { Host: origin.host } });
      const socket = await RawWebSocket.connect(http.baseUrl, origin, "/ws?room=rollout");
      let stopTraffic = false;
      let requests = 0;
      let failures = 0;
      const traffic = (async () => {
        while (!stopTraffic) {
          requests += 1;
          try {
            const reply = await sendToApp(http.baseUrl, origin, "GET", "/health");
            if (reply.status !== 200) {
              failures += 1;
            }
          } catch {
            failures += 1;
          }
          await new Promise((resolve) => setTimeout(resolve, 20));
        }
      })();
      try {
        await stream.next("initial rollout live render", (ev) => ev.data.includes(version), 5_000);
        socket.sendText("before");
        equal(await socket.nextMessage("before rollout"), "ack:before", "socket before deploy");
        const v2 = await deployWasmRelease(http, owner.token, projectId, appName, withWasmMarker(fixtures.go.bytes, "rollout-v2"), manifest, {
          expectedVersion: version,
        });
        version = v2.version;
        socket.sendText("after");
        equal(await socket.nextMessage("after rollout"), "ack:after", "same socket after deploy");
        parseJsonReply(
          await sendToApp(http.baseUrl, origin, "POST", "/db", {
            body: JSON.stringify({ collection: "notes", data: { title: "after-deploy" } }),
            headers: { "Content-Type": "application/json" },
          }),
          200,
          "write note after rollout",
        );
        const after = await stream.next("live stream renders new release", (ev) => ev.data.includes(v2.version), 5_000);
        ok(after.data.includes(v2.version), "open live stream switched to v2 after deploy");
      } finally {
        socket.close();
        stopTraffic = true;
        await traffic;
        stream.close();
      }
      ok(requests >= 5, `expected at least 5 concurrent requests during deploy, got ${requests}`);
      equal(failures, 0, `deploy with open streams had ${failures} failed requests out of ${requests}`);
    });

    await step("a job key is remembered after the finished job is a day old, and finished jobs without a key are deleted", async () => {
      const clock = ServerClock.create();
      try {
        await server.restart({ ...services.env, ...clock.env });
        const jobs = (request: JsonObject) =>
          sendToApp(http.baseUrl, origin, "POST", "/jobs", { body: JSON.stringify(request), headers: { "Content-Type": "application/json" } });
        const schedule = async (dedupeKey?: string): Promise<JsonObject> =>
          obj(parseJsonReply(await jobs({ op: "schedule", export: "on_job", payload: {}, ...(dedupeKey === undefined ? {} : { dedupeKey }) }), 200, "schedule a job")["result"], "scheduled");
        const stateOf = async (id: string): Promise<unknown> => {
          const reply = await jobs({ op: "get", id });
          return reply.status === 404 ? "deleted" : obj(parseJsonReply(reply, 200, "get a job")["result"], "job")["state"];
        };
        const reaches = async (id: string, state: string): Promise<void> => {
          const deadline = Date.now() + 45_000;
          while ((await stateOf(id)) !== state) {
            ok(Date.now() < deadline, `job ${id} is ${String(await stateOf(id))}, not ${state}`);
            await new Promise((resolve) => setTimeout(resolve, 150));
          }
        };
        const keyed = str((await schedule("order-1"))["id"], "keyed job");
        const plain = str((await schedule())["id"], "job without a key");
        await reaches(keyed, "succeeded");
        await reaches(plain, "succeeded");
        clock.advance(25 * 3_600);
        await reaches(str((await schedule())["id"], "job of the next day"), "succeeded");
        await reaches(plain, "deleted");
        equal(await stateOf(keyed), "succeeded", "the finished job with a key stays");
        const again = await schedule("order-1");
        equal([again["id"], again["deduplicated"]], [keyed, true], "the same key does not run again");
      } finally {
        clock.remove();
      }
    });
  } finally {
    await server.stop();
    await services.close();
  }
}
