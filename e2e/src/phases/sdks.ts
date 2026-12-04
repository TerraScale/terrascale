import { spawnSync } from "node:child_process";
import { createHash, randomUUID } from "node:crypto";
import fs from "node:fs";
import path from "node:path";
import { pathToFileURL } from "node:url";
import { equal, fail, isObject, ok, str } from "../assert.ts";
import type { Context } from "../context.ts";
import { verifySignature, WebhookReceiver } from "../receiver.ts";
import type { Step } from "../runner.ts";
import type { CollectionChangeEvent, FetchLike, SdkResult, TerraScaleClient } from "../../../sdk/ts/dist/index.js";

type Sdk = typeof import("../../../sdk/ts/dist/index.js");

type Exchange = {
  readonly sent: string | null;
  readonly received: string | null;
};

const sdkRoot = path.resolve(import.meta.dirname, "..", "..", "..", "sdk", "ts");
const sdkEntry = path.join(sdkRoot, "dist", "index.js");

const loadSdk = async (): Promise<Sdk> => {
  if (!fs.existsSync(sdkEntry)) {
    const install = fs.existsSync(path.join(sdkRoot, "node_modules")) ? null : spawnSync("npm", ["ci"], { cwd: sdkRoot, stdio: "inherit" });
    ok(install === null || install.status === 0, "npm ci in sdk/ts failed");
    const build = spawnSync("npm", ["run", "build"], { cwd: sdkRoot, stdio: "inherit" });
    ok(build.status === 0, "npm run build in sdk/ts failed");
  }
  const loaded: Sdk = await import(pathToFileURL(sdkEntry).href);
  return loaded;
};

const must = <T>(result: SdkResult<T>, label: string): T => {
  if (!result.ok) {
    fail(`${label}: ${result.error.code} ${result.error.message} (HTTP ${String(result.error.status)})`);
  }
  return result.data;
};

const delay = (ms: number): Promise<void> => new Promise((resolve) => setTimeout(resolve, ms));

export async function sdksPhase(ctx: Context, step: Step): Promise<void> {
  const exchanges: Exchange[] = [];
  let sdk: Sdk | undefined;
  let client: TerraScaleClient | undefined;
  let projectId = "";
  const use = (): { sdk: Sdk; client: TerraScaleClient } => {
    ok(sdk !== undefined && client !== undefined, "sdk bootstrap did not complete");
    return { sdk, client };
  };
  const db = () => use().client.db(projectId, "sdkdb");

  await step("import @terrascale/sdk from sdk/ts/dist and register through client.auth", async () => {
    sdk = await loadSdk();
    const header = sdk.BOOKMARK_HEADER;
    const recording: FetchLike = async (input, init) => {
      const sent = new Headers(init?.headers).get(header);
      const response = await fetch(input, init);
      exchanges.push({ sent, received: response.headers.get(header) });
      return response;
    };
    client = sdk.createClient({ url: ctx.http.baseUrl, fetch: recording });
    const email = `sdk-${randomUUID().slice(0, 8)}@example.com`;
    const auth = must(await client.auth.register({ email, password: "sdk-horse-battery-staple", name: "SDK Runner" }), "auth.register");
    equal(auth.user.email, email, "auth.user.email");
    equal(client.token, auth.token, "client persisted the session token");
    equal(must(await client.auth.me(), "auth.me").email, email, "auth.me email");
  });

  await step("projects.create and projects.createDatabase", async () => {
    const project = must(await use().client.projects.create("sdk_journey"), "projects.create");
    projectId = project.id;
    equal(must(await use().client.projects.createDatabase(projectId, "sdkdb"), "createDatabase").name, "sdkdb", "database.name");
  });

  await step("schema-full collections + addRelation + get({ include }) resolves the related row", async () => {
    const { sdk: s } = use();
    const authors = s.defineCollection({
      name: "authors",
      mode: "schema",
      fields: { name: s.field.text({ required: true }), country: s.field.text() },
    });
    const books = s.defineCollection({
      name: "books",
      mode: "schema",
      fields: { title: s.field.text({ required: true }), author_id: s.field.ref("authors", { required: true }), pages: s.field.whole() },
    });
    equal(must(await db().createCollection(authors), "create authors").mode, "Schema", "authors.mode");
    must(await db().createCollection(books), "create books");
    const relation = must(await db().addRelation("books", "author", { targetCollection: "authors", localField: "author_id" }), "addRelation");
    ok((relation.relations ?? []).some((r) => r.name === "author"), "books must expose the author relation");
    const author = must(await db().collection(authors).insert({ id: "auth_le_guin", name: "Ursula K. Le Guin", country: "US" }), "insert author");
    must(await db().collection(books).insert({ id: "book_dispossessed", title: "The Dispossessed", author_id: author.id, pages: 387 }), "insert book");
    const book = must(await db().collection("books").get("book_dispossessed", { include: ["author"] }), "get book include author");
    const included = book.data["author"];
    ok(isObject(included), `included author must be an object, got ${JSON.stringify(included)}`);
    equal(included["id"], "auth_le_guin", "included author id");
    equal(included["name"], "Ursula K. Le Guin", "included author name");
  });

  await step("schemaless collection stores arbitrary JSON", async () => {
    const { sdk: s } = use();
    must(await db().createCollection(s.defineCollection({ name: "activity", mode: "schemaless" })), "create activity");
    const doc = must(await db().collection("activity").insert({ id: "act_1", kind: "signup", meta: { plan: "pro", seats: 3 } }), "insert activity");
    equal(must(await db().collection("activity").get(doc.id), "get activity").data, { kind: "signup", meta: { plan: "pro", seats: 3 } }, "activity data");
  });

  await step("files: createBucket, put and get round-trip exact bytes", async () => {
    const files = use().client.files(projectId);
    must(await files.createBucket("sdkfiles"), "createBucket");
    const payload = `SDK upload ${randomUUID()}\n`;
    const info = must(await files.bucket("sdkfiles").put("notes/hello.txt", payload, { contentType: "text/plain" }), "bucket.put");
    equal(info.sizeBytes, Buffer.byteLength(payload), "object.sizeBytes");
    const downloaded = must(await files.bucket("sdkfiles").get("notes/hello.txt"), "bucket.get");
    equal(must(await downloaded.text(), "download text"), payload, "downloaded payload");
  });

  await step("tiering: getStorage hot -> evict cold -> read hydrates back to hot", async () => {
    equal(must(await db().getStorage(), "getStorage").tier, "hot", "tier before evict");
    const evicted = must(await db().evict(), "evict");
    equal(evicted.tier, "cold", "evict.tier");
    ok(evicted.compressedBytes < evicted.rawBytes, `compressed ${evicted.compressedBytes} must be < raw ${evicted.rawBytes}`);
    equal(must(await db().getStorage(), "getStorage cold").tier, "cold", "tier after evict");
    equal(must(await db().collection("activity").get("act_1"), "get after evict").data["kind"], "signup", "hydrated read");
    equal(must(await db().getStorage(), "getStorage hydrated").tier, "hot", "tier after hydrate");
  });

  await step("backups: create, list, download (sha256), restore and delete", async () => {
    const backup = must(await db().createBackup({ label: "sdk-journey" }), "createBackup");
    ok(must(await db().listBackups(), "listBackups").some((b) => b.id === backup.id), "listBackups must include the backup");
    const download = must(await db().downloadBackup(backup.id), "downloadBackup");
    const bytes = must(await download.bytes(), "backup bytes");
    equal(download.sha256, createHash("sha256").update(bytes).digest("hex"), "download sha256");
    must(await db().collection("activity").delete("act_1"), "delete act_1");
    const restored = must(await db().restoreBackup(backup.id), "restoreBackup");
    ok(restored.restoreEpoch >= 1, `restoreEpoch must be >= 1, got ${restored.restoreEpoch}`);
    equal(must(await db().collection("activity").get("act_1"), "get act_1 after restore").data["kind"], "signup", "restored document");
    equal(must(await db().deleteBackup(backup.id), "deleteBackup").deleted, true, "deleteBackup.deleted");
  });

  await step("analytics: getAnalytics reports flushed requests", async () => {
    await delay(1_500);
    let requests = 0;
    const deadline = Date.now() + 15_000;
    while (requests === 0 && Date.now() < deadline) {
      requests = must(await use().client.analytics.getAnalytics(projectId, { range: "1h" }), "getAnalytics").totals.requests;
      if (requests === 0) {
        await delay(500);
      }
    }
    ok(requests > 0, "getAnalytics totals.requests must be > 0");
  });

  await step("webhooks: create, test (signed), listDeliveries and delete", async () => {
    const receiver = await WebhookReceiver.start();
    try {
      const hooks = use().client.webhooks(projectId);
      const created = must(await hooks.create({ url: receiver.url, events: ["document.created"] }), "webhooks.create");
      ok(created.secret.startsWith("whsec_"), "webhook secret prefix");
      const tested = must(await hooks.test(created.id), "webhooks.test");
      equal([tested.attemptCount, tested.maxAttempts, tested.lastStatusCode], [1, 1, 200], "test delivery");
      const ping = await receiver.waitFor((h) => h.headers["x-terrascale-event"] === "webhook.ping", 5_000, "sdk ping");
      ok(verifySignature(created.secret, ping.headers["x-terrascale-signature"], ping.body), "sdk ping signature");
      equal(must(await hooks.listDeliveries(created.id, { limit: 1 }), "listDeliveries").length, 1, "listDeliveries limit 1");
      must(await hooks.delete(created.id), "webhooks.delete");
    } finally {
      await receiver.close();
    }
  });

  await step("realtime: subscribe() receives a live insert event", async () => {
    const cursor = must(await db().getStorage(), "getStorage cursor").lastSeq;
    const subscription = db().collection("activity").subscribe({ afterSeq: cursor, reconnect: false });
    const iterator = subscription[Symbol.asyncIterator]();
    try {
      const next = iterator.next();
      await delay(300);
      must(await db().collection("activity").insert({ id: "act_live", kind: "live" }), "insert live");
      let timer: ReturnType<typeof setTimeout> | undefined;
      const timeout = new Promise<never>((_, reject) => {
        timer = setTimeout(() => reject(new Error("subscribe() did not deliver the insert within 10s")), 10_000);
      });
      const result = await Promise.race([next, timeout]).finally(() => {
        if (timer !== undefined) clearTimeout(timer);
      });
      ok(result.done !== true, `subscription ended early: ${JSON.stringify(subscription.error)}`);
      const event: CollectionChangeEvent = result.value;
      equal([event.eventType, event.documentId], ["insert", "act_live"], "live event");
      equal(event.document, { kind: "live" }, "live event document");
      ok(/^[0-9]+:[0-9]+$/.test(str(event.eventId, "eventId")), "eventId must be {seq}:{hlc}");
    } finally {
      subscription.close();
    }
  });

  await step("bookmarks: X-TerraScale-Bookmark is captured from writes and forwarded on later requests", async () => {
    const { client: c, sdk: s } = use();
    const received = exchanges.map((e) => e.received).filter((b): b is string => b !== null);
    ok(received.length > 0, "writes must return X-TerraScale-Bookmark");
    const current = str(c.getBookmark(), "client bookmark");
    ok(s.parseBookmark(current) !== null, `client bookmark must parse: ${current}`);
    ok(received.includes(current), "client bookmark must come from a response header");
    const before = exchanges.length;
    must(await db().collection("activity").get("act_live"), "read with bookmark");
    equal(exchanges[before]?.sent, c.getBookmark(), "next request must forward the captured bookmark");
    const forwarded = exchanges.filter((e) => e.sent !== null).length;
    ok(forwarded > 1, `bookmark must be forwarded on multiple requests, got ${forwarded}`);
  });
}
