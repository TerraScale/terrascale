import type { ChildProcess } from "node:child_process";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { arr, equal, num, obj, ok, str, type JsonObject } from "../assert.ts";
import type { ClusterNode } from "../cluster.ts";
import type { Context } from "../context.ts";
import type { HttpResponse } from "../http.ts";
import type { Step } from "../runner.ts";
import { type Cluster, start } from "./queue-follow.ts";
import { delay, stopProcess, waitFor } from "./queue-owner.ts";
import { findDatabaseFile, sqliteQuery } from "./queue-replication.ts";

type Call = (method: string, route: string, json?: object) => Promise<HttpResponse>;

export async function queueFeaturesPhase(_ctx: Context, step: Step): Promise<void> {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), "terrascale-queue-features-"));
  const nodes: ClusterNode[] = [];
  const brokers: ChildProcess[] = [];
  try {
    const cluster = await start(root, nodes, brokers);
    const on = (site: Cluster["gru1"], database = "work"): Call => (method, route, json) =>
      site.http.send(method, `${cluster.databases}/${database}/${route}`, { token: cluster.token, timeoutMs: 30_000, ...(json === undefined ? {} : { json }) });
    const call = on(cluster.gru1);
    await step("one publish puts a copy into every queue whose filter matches, in one commit, also inside a transaction", () => fanOut(call));
    await step("duplicates are found by id, by content and for the time that the queue sets, and a newer message can replace a waiting one", () => deduplicate(call));
    await step("priority, expiry, pause, cancelling and both limits decide what a worker gets", () => deliver(call));
    await step("a receive acknowledges the messages before it and leases up to 250 new ones in one call", () => exchange(call));
    await step("released messages are ready again and use up no attempt", () => release(call));
    await step("the first receive upgrades the queue tables of an older server for good, also when it finds nothing", () => upgradeTables(cluster, on(cluster.gru1, "older")));
    await step("an export takes topics, settings, priorities and expiry to another database", () => exportAndImport(cluster, call, on(cluster.gru1, "copy")));
    await step("another server takes over topics, settings, priorities and expiry", () => takeOver(cluster, call, on(cluster.gru2)));
  } finally {
    await Promise.all(nodes.map((node) => node.stop()));
    await Promise.all(brokers.map((broker) => stopProcess(broker)));
    fs.rmSync(root, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 });
  }
}

async function done(answer: Promise<HttpResponse>, label: string, status = 200): Promise<JsonObject> {
  const response = await answer;
  ok(response.status === status, `${label}: expected ${status} but got ${response.status} ${response.text.slice(0, 200)}`);
  return obj(response.body, label);
}

const refused = async (answer: Promise<HttpResponse>, status: number, label: string): Promise<string> => str((await done(answer, label, status))["code"], label);

type Message = { readonly id: string; readonly lease: string; readonly n: unknown };

async function take(call: Call, queue: string, json: object = {}): Promise<Message[]> {
  const answer = await done(call("POST", `queues/${queue}/receive`, { limit: 100, ...json }), `receive from ${queue}`);
  return arr(answer["messages"], "messages").map((item) => {
    const message = obj(item, "message");
    const body = message["body"];
    return { id: str(message["id"], "id"), lease: str(message["lease"], "lease"), n: typeof body === "object" && body !== null ? (body as JsonObject)["n"] : body };
  });
}

const numbers = async (call: Call, queue: string, json: object = {}): Promise<unknown[]> => (await take(call, queue, json)).map((message) => message.n);

const send = async (call: Call, queue: string, json: object): Promise<JsonObject> => await done(call("POST", `queues/${queue}/send`, json), `send to ${queue}`);

async function fanOut(call: Call): Promise<void> {
  await done(call("PUT", "topics/orders/queues/all", {}), "a queue for everything");
  await done(call("PUT", "topics/orders/queues/large", { filter: { type: ["paid", "refunded"], "total.amount": { gte: 100 } } }), "a queue with a filter");
  await done(call("PUT", "topics/orders/queues/eu", { filter: { region: { prefix: "eu-" }, test: { exists: false } } }), "another filter");
  equal(await refused(call("PUT", "topics/orders/queues/bad", { filter: { a: { near: 1 } } }), 400, "an unknown condition"), "validation_error", "code");
  const publish = async (json: object): Promise<string[]> =>
    arr((await done(call("POST", "topics/orders/publish", json), "publish"))["queues"], "queues").map((queue) => str(obj(queue, "queue")["queue"], "name"));
  equal(await publish({ body: { n: 1, type: "paid", total: { amount: 250 }, region: "eu-west" } }), ["all", "eu", "large"], "every filter matches");
  equal(await publish({ body: { n: 2, type: "paid", total: { amount: 99 }, region: "eu-west", test: true } }), ["all"], "only the queue without a filter");
  equal(await publish({ body: { n: 3, type: "refunded", total: { amount: 100 } } }), ["all", "large"], "a list and a border value");
  const batch = await done(call("POST", "topics/orders/batch", { messages: [{ body: { n: 4 } }, { body: { n: 5, region: "eu-north" } }] }), "a batch");
  equal(arr(batch["messages"], "messages").map((message) => arr(obj(message, "message")["queues"], "queues").length), [1, 2], "queues of each message");
  equal(await refused(call("POST", "topics/orders/batch", { messages: [{ body: { n: 6 } }, { body: 1, delayMs: -1 }] }), 400, "a bad message in a batch"), "validation_error", "code");
  const transaction = { operations: [{ op: "Create", collection: "notes", id: "a", data: { text: "x" } }, { op: "Publish", collection: "orders", data: { body: { n: 7, region: "eu-1" } } }] };
  await done(call("POST", "collections", { name: "notes", mode: "Schemaless" }), "a collection", 201);
  await done(call("POST", "transactions", transaction), "publish with a document");
  equal((await call("POST", "transactions", transaction)).status, 409, "the document exists, so nothing is published either");
  equal([await numbers(call, "all"), await numbers(call, "large"), await numbers(call, "eu")], [[1, 2, 3, 4, 5, 7], [1, 3], [1, 5, 7]], "what each queue got");
  ok((await done(call("GET", "queues/eu"), "stats of a subscribed queue"))["topics"] !== undefined, "the queue names its topic");
  await done(call("DELETE", "topics/orders/queues/eu"), "remove a queue");
  equal((await done(call("GET", "queues/eu"), "stats after the removal"))["topics"], undefined, "topics right after the removal");
  equal(await refused(call("DELETE", "topics/orders/queues/eu"), 404, "remove it twice"), "subscription_not_found", "code");
  equal(await publish({ body: { n: 8, region: "eu-west" } }), ["all"], "after the removal");
  const label = "store-42";
  const labeled = { body: { n: 9 }, tenant: label };
  const receipt = await send(call, "labeled", labeled);
  equal((await done(call("GET", `queues/labeled/messages/${receipt["id"]}`), "inspect"))["tenant"], label, "label on inspection");
  await done(call("POST", "transactions", { operations: [
    { op: "Enqueue", collection: "labeled", data: labeled },
    { op: "Publish", collection: "orders", data: labeled },
  ] }), "labeled transaction");
  await publish(labeled);
  equal(await refused(call("POST", "transactions", { operations: [
    { op: "Enqueue", collection: "labeled", data: labeled },
    { op: "Publish", collection: "orders", data: { ...labeled, tenant: "" } },
  ] }), 400, "invalid label rolls back the transaction"), "validation_error", "code");
  for (const queue of ["labeled", "all"]) {
    const deliveries = await done(call("POST", `queues/${queue}/receive`, { limit: 10 }), "labeled deliveries");
    equal(arr(deliveries["messages"], "messages").map((item) => obj(item, "message")["tenant"] ?? null), queue === "all" ? [null, label, label] : [label, label], "labels on delivery");
  }
  const topics = arr((await done(call("GET", "topics"), "topics"))["topics"], "topics").map((topic) => obj(topic, "topic"));
  equal(topics.map((topic) => [topic["topic"], arr(topic["queues"], "queues").map((queue) => obj(queue, "queue")["queue"])]), [["orders", ["all", "large"]]], "the list of topics");
  equal((await done(call("POST", "topics/nobody/publish", { body: 1 }), "a topic without queues"))["queues"], [], "no queue");
}

async function deduplicate(call: Call): Promise<void> {
  await done(call("PATCH", "queues/unique", { contentDeduplication: true, deduplicationSeconds: 2 }), "settings");
  const first = await send(call, "unique", { body: { n: 1 } });
  equal(await send(call, "unique", { body: { n: 1 } }), { id: first["id"], duplicate: true }, "the same body");
  equal((await send(call, "unique", { body: { n: 1 }, group: "g" }))["duplicate"], false, "another group");
  equal((await send(call, "unique", { body: { n: 2 } }))["duplicate"], false, "another body");
  await delay(2_100);
  equal((await send(call, "unique", { body: { n: 1 } }))["duplicate"], false, "after the time of the queue");
  const old = await send(call, "latest", { body: { n: 1 }, deduplicationId: "cart", delayMs: 60_000 });
  equal((await send(call, "latest", { body: { n: 2 }, deduplicationId: "cart" }))["duplicate"], true, "ignored by default");
  const next = await send(call, "latest", { body: { n: 3 }, deduplicationId: "cart", onDuplicate: "replace" });
  equal([next["duplicate"], next["replaced"]], [false, old["id"]], "the waiting message is replaced");
  equal(await numbers(call, "latest"), [3], "only the newest");
  equal((await send(call, "latest", { body: { n: 4 }, deduplicationId: "cart", onDuplicate: "replace" }))["replaced"], undefined, "a message at work is not replaced");
  equal(await numbers(call, "latest"), [4], "the newer one is delivered too");
}

async function deliver(call: Call): Promise<void> {
  for (const [n, priority] of [[1, 0], [2, 5], [3, 9], [4, 0], [5, 5]] as const) await send(call, "urgent", { body: { n }, priority });
  await send(call, "urgent", { body: { n: 6 }, group: "g" });
  equal(await refused(call("POST", "queues/urgent/send", { body: 1, group: "g", priority: 1 }), 400, "priority in a group"), "validation_error", "code");
  equal([await numbers(call, "urgent", { limit: 2 }), await numbers(call, "urgent")], [[3, 2], [5, 1, 4, 6]], "high priority first, then by age");

  await send(call, "short", { body: { n: 1 }, expiresInMs: 1_000 });
  await send(call, "short", { body: { n: 2 }, expiresInMs: 60_000 });
  await delay(1_100);
  equal(await numbers(call, "short"), [2], "an expired message is not delivered");
  const dead = arr((await done(call("GET", "queues/short/messages?state=dead"), "dead letters"))["messages"], "messages").map((message) => obj(message, "message"));
  equal(dead.map((message) => [obj(message["body"], "body")["n"], message["deadReason"]]), [[1, "expired"]], "it is kept as a dead letter");

  await done(call("PATCH", "queues/held", { paused: true }), "pause");
  await send(call, "held", { body: { n: 1 } });
  equal(await numbers(call, "held", { waitMs: 300 }), [], "a paused queue delivers nothing");
  const waiting = numbers(call, "held", { waitMs: 20_000 });
  await delay(300);
  const resumed = Date.now();
  await done(call("PATCH", "queues/held", { paused: false }), "resume");
  equal(await waiting, [1], "a waiting worker gets the message");
  ok(Date.now() - resumed < 2_000, "at once");

  const reminder = str((await send(call, "remind", { body: { n: 1 }, delayMs: 60_000 }))["id"], "id");
  await done(call("DELETE", `queues/remind/messages/${reminder}`), "cancel");
  equal(await refused(call("DELETE", `queues/remind/messages/${reminder}`), 404, "cancel it twice"), "message_not_found", "code");
  await send(call, "remind", { body: { n: 2 } });
  const [busy] = await take(call, "remind");
  equal(await refused(call("DELETE", `queues/remind/messages/${busy?.id}`), 409, "cancel at work"), "message_in_flight", "code");
  const counts = await done(call("GET", "queues/remind"), "counts");
  equal([counts["ready"], counts["delayed"], counts["inFlight"], counts["dead"]], [0, 0, 1, 0], "the counts are right");

  await done(call("PATCH", "queues/few", { maxInFlight: 2 }), "at most two");
  await done(call("POST", "queues/few/batch", { messages: [1, 2, 3].map((n) => ({ body: { n } })) }), "three messages");
  const held = await take(call, "few");
  equal([held.map((message) => message.n), await numbers(call, "few")], [[1, 2], []], "two at work, no third");
  const third = numbers(call, "few", { waitMs: 20_000 });
  await delay(200);
  await done(call("POST", "queues/few/ack", { id: held[0]?.id, lease: held[0]?.lease }), "acknowledge one");
  equal(await third, [3], "then the third");

  await done(call("PATCH", "queues/slow", { rateLimit: { messages: 2, seconds: 2 } }), "two in two seconds");
  await done(call("POST", "queues/slow/batch", { messages: [1, 2, 3, 4].map((n) => ({ body: { n } })) }), "four messages");
  const started = Date.now();
  const paced = [await numbers(call, "slow"), await numbers(call, "slow"), await numbers(call, "slow", { waitMs: 10_000 })];
  equal(paced, [[1, 2], [], [3, 4]], "two, none, two");
  ok(Date.now() - started >= 1_900, `the second two came after ${Date.now() - started} ms`);
}

async function exchange(call: Call): Promise<void> {
  for (const from of [0, 250]) {
    const messages = Array.from({ length: 250 }, (_, i) => ({
      body: { n: from + i },
      ...(from === 250 && i % 2 === 1 ? { tenant: "store-42", expiresInMs: 600_000 } : {}),
    }));
    await done(call("POST", "queues/pipe/batch", { messages }), "a full batch");
  }
  const first = await take(call, "pipe", { limit: 250 });
  equal(first.length, 250, "250 messages at once");
  const ack = first.map(({ id, lease }) => ({ id, lease }));
  const second = await done(call("POST", "queues/pipe/receive", { limit: 250, ack: [...ack.slice(1), { id: first[0]?.id, lease: "0".repeat(32) }] }), "acknowledge and receive");
  equal([second["acknowledged"], second["lost"]], [249, [first[0]?.id]], "what was acknowledged");
  const delivered = arr(second["messages"], "messages");
  equal(delivered.length, 250, "the next messages");
  equal(delivered.map((item) => obj(item, "delivery")["tenant"] ?? null), Array.from({ length: 250 }, (_, i) => i % 2 === 1 ? "store-42" : null), "labels stay on their batch entries");
  const counts = await done(call("GET", "queues/pipe"), "counts");
  equal([counts["ready"], counts["inFlight"], counts["acknowledged"]], [0, 251, 249], "the counts are right");
  equal(await refused(call("POST", "queues/pipe/receive", { limit: 251 }), 400, "too many"), "validation_error", "code");
}

async function release(call: Call): Promise<void> {
  await done(call("PATCH", "queues/given", { maxAttempts: 2 }), "two attempts");
  await done(call("POST", "queues/given/batch", { messages: [{ body: { n: 1 } }, { body: { n: 2 } }] }), "two messages");
  for (let round = 0; round < 3; round++) {
    const answer = await done(call("POST", "queues/given/receive", { limit: 250 }), "receive");
    const messages = arr(answer["messages"], "messages").map((item) => obj(item, "message"));
    equal(messages.map((message) => message["attempt"]), [1, 1], `attempts after ${round} releases`);
    const refs = messages.map((message) => ({ id: message["id"], lease: message["lease"] }));
    const freed = await done(call("POST", "queues/given/release", { messages: [...refs, { id: refs[0]?.id, lease: "0".repeat(32) }] }), "release");
    equal([freed["released"], freed["lost"]], [2, [refs[0]?.id]], "what was released");
  }
  const stats = await done(call("GET", "queues/given"), "stats");
  equal([stats["ready"], stats["inFlight"], stats["dead"]], [2, 0, 0], "ready again at once");
}

const olderTables = `PRAGMA busy_timeout = 5000;
CREATE TABLE _ts_queues (name TEXT PRIMARY KEY, version INTEGER NOT NULL, attempts INTEGER NOT NULL, visibility INTEGER NOT NULL, enqueued INTEGER NOT NULL, acknowledged INTEGER NOT NULL, deleted INTEGER NOT NULL DEFAULT 0, jobs INTEGER NOT NULL DEFAULT 0, dead INTEGER NOT NULL DEFAULT 0, leased INTEGER NOT NULL DEFAULT 0) WITHOUT ROWID;
CREATE TABLE _ts_jobs (seq INTEGER PRIMARY KEY AUTOINCREMENT, queue TEXT NOT NULL, id TEXT NOT NULL, body TEXT NOT NULL, created INTEGER NOT NULL, due INTEGER NOT NULL, lane TEXT, attempt INTEGER NOT NULL, lease TEXT, dead INTEGER NOT NULL, last_error TEXT, dead_reason TEXT, tenant TEXT NOT NULL DEFAULT '', attempt_limit INTEGER, traceparent TEXT, guest_key TEXT);
CREATE TABLE _ts_job_keys (queue TEXT NOT NULL, token TEXT NOT NULL, id TEXT NOT NULL, expires INTEGER NOT NULL, PRIMARY KEY(queue,token)) WITHOUT ROWID;
INSERT INTO _ts_queues(name, version, attempts, visibility, enqueued, acknowledged) VALUES ('calm', 3, 5, 30, 1, 1);`;

async function upgradeTables(cluster: Cluster, call: Call): Promise<void> {
  await done(cluster.gru1.http.post(cluster.databases, { name: "older" }, { token: cluster.token }), "a database", 201);
  const file = findDatabaseFile(cluster.gru1.node.spec.dataDir, "_older.db");
  sqliteQuery(file, olderTables);
  const version = (): string => sqliteQuery(file, "PRAGMA schema_version;");
  const older = version();
  equal(await numbers(call, "calm"), [], "nothing to receive");
  const upgraded = version();
  ok(upgraded !== older, `the tables stayed at version ${older}`);
  for (let round = 0; round < 5; round++) { equal(await numbers(call, "calm", { waitMs: 50 }), [], "still nothing"); }
  equal(version(), upgraded, "table version after more receives");
  await send(call, "calm", { body: { n: 1 }, priority: 3, expiresInMs: 60_000 });
  equal(await numbers(call, "calm"), [1], "the message");
}

async function exportAndImport(cluster: Cluster, call: Call, copy: Call): Promise<void> {
  await done(call("PATCH", "queues/large", { maxInFlight: 7, contentDeduplication: true }), "settings before the export");
  await send(call, "large", { body: { n: "first" }, priority: 9 });
  const { http } = cluster.gru1;
  const exported = await http.get(`${cluster.databases}/work/export?includeQueues=true`, { token: cluster.token });
  equal(exported.status, 200, "export");
  const only = await http.get(`${cluster.databases}/work/export/queues`, { token: cluster.token });
  equal(only.status, 200, "queue export");
  const records = (text: string) => text.trimEnd().split("\n").map((line) => obj(JSON.parse(line), "export record"));
  const full = records(exported.text);
  const queues = records(only.text);
  ok(full.some((line) => line["collection"] === "notes"), "the full export has the document");
  const end = queues.pop();
  equal(end, { ...full.at(-1), documents: 0 }, "the queue export has a complete end record");
  ok(queues.every((line) => ["queue", "queueMessage", "queueDedup"].includes(str(line["type"], "queue record"))), "only queue records");
  await done(http.post(cluster.databases, { name: "copy" }, { token: cluster.token }), "another database", 201);
  const answer = await fetch(`${http.baseUrl}${cluster.databases}/copy/queues/import`, {
    method: "POST",
    headers: { authorization: `Bearer ${cluster.token}`, "content-type": "application/x-ndjson" },
    body: only.text,
  });
  ok(answer.status === 200, `import: ${answer.status} ${await answer.text()}`);
  const [before, after] = await Promise.all([call, copy].map((from) => done(from("GET", "queues/large"), "settings")));
  const settings = (stats: JsonObject | undefined): unknown[] => ["topics", "maxInFlight", "contentDeduplication", "deduplicationSeconds"].map((name) => stats?.[name]);
  equal(settings(after), settings(before), "settings and topics of the copy");
  equal(after?.["maxInFlight"], 7, "the limit of the copy");
  equal((await numbers(copy, "large", { limit: 1 }))[0], "first", "the priority went along");
  const published = await done(copy("POST", "topics/orders/publish", { body: { n: 10, type: "paid", total: { amount: 500 } } }), "publish in the copy");
  equal(arr(published["queues"], "queues").map((queue) => obj(queue, "queue")["queue"]), ["all", "large"], "the topic works in the copy");
}

async function takeOver(cluster: Cluster, call: Call, next: Call): Promise<void> {
  await done(call("PATCH", "queues/large", { maxInFlight: 3, rateLimit: { messages: 50, seconds: 60 }, deduplicationSeconds: 600 }), "settings");
  for (const [n, priority] of [[1, 0], [2, 9]] as const) await send(call, "moved", { body: { n }, priority });
  await send(call, "moved", { body: { n: 3 }, expiresInMs: 1_000 });
  await send(call, "moved", { body: { n: 4 }, deduplicationId: "x" });
  await cluster.gru1.node.stop();
  await waitFor("the other server serves the queues", 30_000, async () => { equal((await next("GET", "queues/moved")).status, 200, "moved"); });
  await delay(1_000);
  equal(await numbers(next, "moved"), [2, 1, 4], "priority and expiry went along");
  equal((await send(next, "moved", { body: { n: 5 }, deduplicationId: "x" }))["duplicate"], true, "deduplication too");
  const large = await done(next("GET", "queues/large"), "settings on the other server");
  equal([large["maxInFlight"], large["rateLimit"], large["deduplicationSeconds"], num(arr(large["topics"], "topics").length, "topics")], [3, { messages: 50, seconds: 60 }, 600, 1], "settings");
  const published = await done(next("POST", "topics/orders/publish", { body: { n: 9, type: "paid", total: { amount: 500 } } }), "publish on the other server");
  equal(arr(published["queues"], "queues").map((queue) => obj(queue, "queue")["queue"]), ["all", "large"], "the topic and its filter");
}
