import { spawnSync } from "node:child_process";
import { randomBytes } from "node:crypto";
import fs from "node:fs";
import net from "node:net";
import os from "node:os";
import path from "node:path";
import { arr, equal, obj, ok, str, type JsonObject } from "../assert.ts";
import { ClusterNode } from "../cluster.ts";
import type { Context } from "../context.ts";
import { expectJson, expectStatus, HttpClient, type HttpResponse } from "../http.ts";
import { linkToken, waitForMail } from "../mail.ts";
import type { Step } from "../runner.ts";
import { reservePorts, resolveDotnetRoot, resolveServerBinary, serverLimits, startLimitMs } from "../server.ts";
import { upgradeToPro } from "./files-billing.ts";

const maxOperations = 10_000;
const sessionCookie = "ts_session";

async function onOneCore<T>(pid: number | undefined, run: () => Promise<T>): Promise<T> {
  const allowed = /Cpus_allowed_list:\s*(\S+)/.exec(fs.readFileSync("/proc/self/status", "utf8"))?.[1];
  const core = allowed?.split(/[,-]/).at(-1);
  ok(pid !== undefined && allowed !== undefined && core !== undefined, "a running server and a core for it");
  const pin = (cores: string): void => equal(spawnSync("taskset", ["-a", "-c", "-p", cores, String(pid)]).status, 0, `run on cores ${cores}`);
  pin(core);
  try {
    return await run();
  } finally {
    pin(allowed);
  }
}

function sendChunked(url: string, target: string, body: string, chunk: number, everyMs: number, token?: string): Promise<string> {
  const { hostname, port } = new URL(url);
  return new Promise((resolve, reject) => {
    const socket = net.connect(Number(port), hostname, () => {
      socket.write(`POST ${target} HTTP/1.1\r\nHost: ${hostname}\r\nConnection: close\r\nContent-Type: application/json\r\n${token === undefined ? "" : `Authorization: Bearer ${token}\r\n`}Transfer-Encoding: chunked\r\n\r\n`);
      let sent = 0;
      const timer = setInterval(() => {
        const part = body.slice(sent, sent + chunk);
        sent += part.length;
        socket.write(part.length === 0 ? "0\r\n\r\n" : `${part.length.toString(16)}\r\n${part}\r\n`);
        if (part.length === 0) clearInterval(timer);
      }, everyMs);
      socket.once("close", () => clearInterval(timer));
    });
    socket.once("data", (data) => {
      socket.destroy();
      resolve(data.toString("latin1").split("\r\n")[0] ?? "");
    });
    socket.once("error", reject);
  });
}

function answerWhileSending(url: string, target: string, contentLength: number): Promise<string> {
  const { hostname, port } = new URL(url);
  return new Promise((resolve, reject) => {
    const socket = net.connect(Number(port), hostname, () => socket.write(`POST ${target} HTTP/1.1\r\nHost: ${hostname}\r\nContent-Type: application/json\r\nContent-Length: ${contentLength}\r\n\r\n{"operations":[`));
    socket.setTimeout(3_000, () => {
      socket.destroy();
      resolve("no answer while the body was still arriving");
    });
    socket.once("data", (chunk) => {
      socket.destroy();
      resolve(chunk.toString("latin1").split("\r\n")[0] ?? "");
    });
    socket.once("error", reject);
  });
}

export async function largeTransactionsPhase(_ctx: Context, step: Step): Promise<void> {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), "terrascale-large-tx-e2e-"));
  const nodes: ClusterNode[] = [];
  try {
    await runLargeTransactions(root, nodes, step);
  } finally {
    await Promise.all(nodes.map((node) => node.stop()));
    fs.rmSync(root, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 });
  }
}

async function runLargeTransactions(root: string, nodes: ClusterNode[], step: Step): Promise<void> {
  const mailDir = path.join(root, "mail");
  fs.mkdirSync(mailDir, { recursive: true });
  const writeSecret = (name: string, value: string): string => {
    const file = path.join(root, name);
    fs.writeFileSync(file, `${value}\n`, { mode: 0o600 });
    return file;
  };
  const [port, internalPort] = (await reservePorts(2)).ports;
  ok(port !== undefined && internalPort !== undefined, "two reserved ports");
  const peersFile = path.join(root, "peers.json");
  fs.writeFileSync(peersFile, JSON.stringify([{ nodeId: "gru-1", region: "gru", host: "127.0.0.1", internalHttpPort: internalPort }]));
  const dataDir = path.join(root, "gru-1-data");
  fs.mkdirSync(dataDir, { recursive: true });
  const env: Record<string, string> = {
    TS_MASTER_KEY_FILE: writeSecret("master_key", `large-tx-master-${randomBytes(24).toString("hex")}`),
    TS_PEER_SECRET_FILE: writeSecret("peer_secret", `large-tx-peer-${randomBytes(24).toString("hex")}`),
    TS_STRIPE_WEBHOOK_SECRET: serverLimits.stripeWebhookSecret,
    TS_STRIPE_PRICE_PRO: serverLimits.stripeProPriceId,
    TS_INTERNAL_BIND: "127.0.0.1",
    TS_INTERNAL_PORT: String(internalPort),
    TS_PEERS_FILE: peersFile,
    TS_OIDC_ISSUER: "http://large-tx.test",
    TS_SMTP_CAPTURE_DIR: mailDir,
    TS_PLATFORM_SPLIT: "true",
    TS_TENANCY_AUTHORITY_NODE: "gru-1",
    TS_CONTAINERS_AUTHORITY_NODE: "gru-1",
    DOTNET_PROCESSOR_COUNT: "1",
  };
  const makeNode = (extra: Record<string, string>): ClusterNode => {
    const node = new ClusterNode(resolveServerBinary(), resolveDotnetRoot(), { name: "gru-1", region: "gru", port, internalPort, dataDir, env: { ...env, ...extra } });
    nodes.push(node);
    return node;
  };
  let node = makeNode({});
  const http = new HttpClient(node.url);
  let token = "";
  let dbBase = "";

  const transaction = (operations: JsonObject[]): Promise<HttpResponse> => http.post(`${dbBase}/transactions`, { operations }, { token });
  const creates = (prefix: string, count: number): JsonObject[] =>
    Array.from({ length: count }, (_, i) => ({ op: "Create", collection: "items", id: `${prefix}${i}`, data: { sku: `${prefix}-${i}`, qty: i } }));
  const failedAt = (res: HttpResponse, status: number, code: string, index: number, label: string): JsonObject => {
    const body = obj(res.body, `${label} body`);
    equal([res.status, body["code"], obj(body["operation"], `${label} operation`)["index"]], [status, code, index], label);
    return body;
  };
  const absent = async (id: string, label: string): Promise<void> => {
    expectStatus(await http.get(`${dbBase}/collections/items/documents/${id}`, { token }), 404, label);
  };

  await step("boot one node with a project and an items collection", async () => {
    node.start();
    await node.waitReady(startLimitMs);
    const email = `large-tx-${randomBytes(4).toString("hex")}@example.com`;
    const registered = expectJson(await http.post("/auth/register", { email, password: "correct-horse-battery-staple", name: "Large" }), 201, "register");
    token = str(registered["token"], "token");
    const mail = await waitForMail(mailDir, email, "Verify", new Set<string>(), 15_000);
    expectStatus(await http.post("/auth/verify-email", { token: linkToken(mail, "/verify-email") }, { token }), 200, "verify");
    await upgradeToPro(http, str(obj(registered["user"], "user")["id"], "user id"));
    const projectId = str(expectJson(await http.post("/projects", { name: "large" }, { token }), 201, "project")["id"], "project id");
    dbBase = `/projects/${projectId}/databases/main`;
    expectJson(await http.post(`/projects/${projectId}/databases`, { name: "main" }, { token }), 201, "main");
    expectJson(await http.post(`${dbBase}/collections`, {
      name: "items", mode: "Schema", fields: [{ name: "sku", type: "Text", required: true }, { name: "qty", type: "Whole", required: true }],
      indexes: [{ name: "sku_unique", fields: ["sku"], unique: true }],
    }, { token }), 201, "items");
  });

  await step("a transaction of 10,000 operations commits all of them, and each operation sees the earlier ones", async () => {
    const operations = [...creates("a", maxOperations - 1), { op: "Update", collection: "items", id: "a0", data: { qty: 999 } }];
    const started = performance.now();
    const res = await transaction(operations);
    const elapsed = Math.round(performance.now() - started);
    const body = expectJson(res, 200, "10,000 operations");
    equal(arr(body["results"], "results").length, maxOperations, "one result per operation");
    equal(obj(expectJson(await http.get(`${dbBase}/collections/items/documents/a0`, { token }), 200, "a0")["data"], "a0 data")["qty"], 999, "the update saw the create before it");
    expectJson(await http.get(`${dbBase}/collections/items/documents/a9998`, { token }), 200, "last create");
    console.log(`    10,000 operations in one transaction: ${elapsed} ms round trip, body ${JSON.stringify({ operations }).length} bytes`);
  });

  await step("a failing operation is named and nothing of the transaction is written", async () => {
    const duplicate = creates("b", 6_000);
    duplicate[4_321] = { op: "Create", collection: "items", id: "b4321", data: { sku: "a-5", qty: 1 } };
    failedAt(await transaction(duplicate), 409, "unique_violation", 4_321, "unique clash inside a run of creates");
    await absent("b0", "the first create of the failed transaction was rolled back");
    const mixed: JsonObject[] = [...creates("c", 10), { op: "Update", collection: "items", id: "missing", data: { qty: 1 } }];
    failedAt(await transaction(mixed), 404, "document_not_found", 10, "update of a missing document");
    await absent("c0", "nothing of the mixed transaction was written");
    const invalid = creates("d", 3_000);
    invalid[2_500] = { op: "Create", collection: "items", id: "d2500", data: { sku: "x" } };
    failedAt(await transaction(invalid), 400, "validation_error", 2_500, "a document that misses a required field");
    await absent("d0", "nothing of the invalid transaction was written");
  });

  await step("bulk insert takes 10,000 documents and names the failing one", async () => {
    const documents = Array.from({ length: maxOperations }, (_, i) => ({ id: `e${i}`, sku: `e-${i}`, qty: i }));
    expectJson(await http.post(`${dbBase}/collections/items/bulk/insert`, { documents }, { token }), 201, "bulk insert of 10,000");
    const clash = Array.from({ length: 500 }, (_, i) => ({ id: `f${i}`, sku: i === 123 ? "e-7" : `f-${i}`, qty: i }));
    failedAt(await http.post(`${dbBase}/collections/items/bulk/insert`, { documents: clash }, { token }), 409, "unique_violation", 123, "bulk insert clash");
    await absent("f0", "nothing of the failed bulk insert was written");
  });

  await step("limits: more than 10,000 operations and bodies over 32 MiB are refused before anything runs", async () => {
    const tooMany = await transaction(creates("g", maxOperations + 1));
    equal([tooMany.status, obj(tooMany.body, "too many")["code"]], [400, "validation_error"], "10,001 operations");
    const huge = JSON.stringify({ operations: [{ op: "Create", collection: "items", id: "h0", data: { sku: "h", qty: 1, pad: "x".repeat(33 * 1024 * 1024) } }] });
    const tooLarge = await http.send("POST", `${dbBase}/transactions`, { token, body: huge, contentType: "application/json", headers: { connection: "close" } });
    expectStatus(tooLarge, 413, "a body over 32 MiB");
    await absent("g0", "nothing was written");
  });

  await step("internal batches keep their own limit, so the server never logs a query limit error", async () => {
    const log = node.logs.dump();
    ok(!log.includes("Limit must be between"), `an internal query asked for more rows than queries allow:\n${log}`);
  });

  await step("only a signed-in caller can hold memory for a large body, and only the large write routes take 32 MiB", async () => {
    const padded = (prefix: string, count: number): string => JSON.stringify({ operations: Array.from({ length: count }, (_, i) => ({ op: "Create", collection: "items", id: `${prefix}${i}`, data: { sku: `${prefix}-${i}-${"p".repeat(1_500)}`, qty: i } })) });
    const anonymous = await http.send("POST", `${dbBase}/transactions`, { body: padded("k", 2_000), contentType: "application/json" });
    expectStatus(anonymous, 401, "a large body without a login is refused before it is read");
    ok((await answerWhileSending(node.url, `${dbBase}/transactions`, 32 * 1024 * 1024)).includes(" 401 "), "a caller without a login is refused before the body has arrived");
    await absent("k0", "nothing of the anonymous transaction was written");
    const signedIn = await http.send("POST", `${dbBase}/transactions`, { token, body: padded("m", 2_000), contentType: "application/json" });
    expectJson(signedIn, 200, "a signed-in 3 MB transaction passes the memory admission");
    const patch = await http.send("PATCH", `${dbBase}/collections/items/documents/transactions`, { token, body: JSON.stringify({ note: "q".repeat(3 * 1024 * 1024) }), contentType: "application/json", headers: { connection: "close" } });
    expectStatus(patch, 413, "a document named transactions keeps the normal body limit");
  });

  await step("a request body is read only once the login is known", async () => {
    const privateMegabytes = (): number => Number(/RssAnon:\s+(\d+)/.exec(fs.readFileSync(`/proc/${node.pid}/status`, "utf8"))?.[1] ?? 0) / 1_024;
    const { hostname, port } = new URL(node.url);
    const length = 1_900_000;
    const before = privateMegabytes();
    let most = before;
    const watch = setInterval(() => { most = Math.max(most, privateMegabytes()); }, 50);
    const answers = await Promise.all(Array.from({ length: 150 }, () => new Promise<string>((resolve) => {
      const socket = net.connect(Number(port), hostname, () => {
        socket.write(`POST ${dbBase}/transactions HTTP/1.1\r\nHost: ${hostname}\r\nContent-Type: application/json\r\nContent-Length: ${length}\r\n\r\n{"operations":[{"op":"Create","collection":"`);
        socket.write("z".repeat(length - 1_000));
      });
      socket.setTimeout(6_000, () => { socket.destroy(); resolve("no answer"); });
      socket.once("data", (data) => resolve(data.toString("latin1").split("\r\n")[0] ?? ""));
      socket.once("error", (error) => resolve(error.message));
    })));
    clearInterval(watch);
    equal(answers.filter((answer) => !answer.includes(" 401 ")), [], "every caller is told at once to sign in");
    ok(most - before < 100, `private memory rose by ${(most - before).toFixed(0)} MB`);
  });

  await step("bodies of more than 16 KiB belong to a login, with and without a stated length, and open routes take small ones", async () => {
    const project = dbBase.split("/databases/")[0] ?? "";
    const filler = JSON.stringify({ name: "x".repeat(100_000) });
    const routes: readonly (readonly [string, string])[] = [
      ["POST", `${dbBase}/transactions`],
      ["POST", `${dbBase}/collections`],
      ["POST", `${dbBase}/collections/items/documents`],
      ["PATCH", `${dbBase}/collections/items/documents/k0`],
      ["POST", `${dbBase}/collections/items/bulk/insert`],
      ["POST", `${dbBase}/collections/items/query`],
      ["POST", `${dbBase}/queues/work/send`],
      ["POST", `${project}/databases`],
      ["POST", `${project}/schema-templates`],
      ["POST", "/projects"],
      ["POST", "/mcp"],
    ];
    for (const [method, route] of routes) {
      expectStatus(await http.send(method, route, { body: filler, contentType: "application/json" }), 401, `${method} ${route} without a login`);
      const wrongKey = await http.send(method, route, { token: "ts_key_nobody", body: filler, contentType: "application/json" });
      expectStatus(wrongKey, 401, `${method} ${route} with a key that does not exist`);
    }
    const chunks = "x".repeat(40_000);
    const unannounced = (route: string, body: string, bearer?: string): Promise<string> => sendChunked(node.url, route, body, 8_000, 5, bearer);
    ok((await unannounced("/projects", JSON.stringify({ name: chunks }))).includes(" 401 "), "a body without a length ends where the free part ends");
    ok((await unannounced("/auth/login", JSON.stringify({ email: "nobody@example.com", password: "wrong-wrong-wrong" }))).includes(" 401 "), "a small body without a length still reaches an open route");
    ok((await unannounced(`${dbBase}/collections/items/documents`, JSON.stringify({ sku: chunks, qty: 2 }), token)).includes(" 201 "), "a signed-in caller needs no length");
    const session = await http.send("POST", `${dbBase}/collections/items/documents`, { headers: { cookie: `${sessionCookie}=${token}` }, body: JSON.stringify({ sku: "w".repeat(50_000), qty: 3 }), contentType: "application/json" });
    ok(session.status !== 401, `a session cookie counts as a login: ${session.status}`);
    expectStatus(await http.send("POST", "/ownership-transfers/cancel-link", { body: filler, contentType: "application/json" }), 413, "a route that is open to everybody takes small bodies only");
    expectStatus(await http.send("POST", "/ownership-transfers/cancel-link", { token, body: filler, contentType: "application/json" }), 400, "a signed-in caller sends more to an open route, which then judges the body itself");
    expectStatus(await http.send("POST", `${dbBase}/collections/items/documents`, { token, body: JSON.stringify({ sku: "y".repeat(100_000), qty: 1 }), contentType: "application/json" }), 201, "a signed-in caller sends as much as before");
  });

  await step("a body without Content-Length counts as large only once more than 2 MiB have arrived", async () => {
    const slow = JSON.stringify({ operations: Array.from({ length: 200 }, (_, i) => ({ op: "Create", collection: "items", id: `slow${i}`, data: { sku: `slow-${i}-${"s".repeat(680)}`, qty: i } })) });
    ok(slow.length > 145_000 && slow.length < 170_000, `about 150 KiB: ${slow.length}`);
    const long = JSON.stringify({ operations: Array.from({ length: 2_000 }, (_, i) => ({ op: "Create", collection: "items", id: `chunked${i}`, data: { sku: `chunked-${i}-${"c".repeat(1_500)}`, qty: i } })) });
    const target = `${dbBase}/transactions`;
    const [small, large, anonymous] = await Promise.all([
      sendChunked(node.url, target, slow, 1_536, 100, token),
      sendChunked(node.url, target, long, 256 * 1024, 5, token),
      sendChunked(node.url, target, long, 256 * 1024, 5),
    ]);
    ok(small.includes(" 200 "), `a slow small request is answered as before: ${small}`);
    ok(large.includes(" 200 "), `a large one is accepted: ${large}`);
    ok(anonymous.includes(" 401 "), `a large one without a login is refused: ${anonymous}`);
  });

  await step("a large body that stops arriving, or only drips, gives its place back after about 10 seconds", async () => {
    const stalled = (drip: boolean): Promise<[string, number]> => {
      const { hostname, port } = new URL(node.url);
      return new Promise((resolve, reject) => {
        let sentAt = 0;
        let timer: ReturnType<typeof setInterval> | undefined;
        const socket = net.connect(Number(port), hostname, () => {
          socket.write(`POST ${dbBase}/transactions HTTP/1.1\r\nHost: ${hostname}\r\nAuthorization: Bearer ${token}\r\nContent-Type: application/json\r\nContent-Length: ${31 * 1024 * 1024}\r\n\r\n{"operations":[`);
          socket.write(" ".repeat(12 * 1024 * 1024), () => {
            sentAt = performance.now();
            if (drip) timer = setInterval(() => socket.write(" "), 1_000);
          });
        });
        socket.setTimeout(40_000, () => socket.destroy(new Error("a stalled body was never refused")));
        socket.once("data", (data) => {
          socket.destroy();
          resolve([data.toString("latin1").split("\r\n")[0] ?? "", performance.now() - sentAt]);
        });
        socket.once("close", () => clearInterval(timer));
        socket.once("error", reject);
      });
    };
    for (const [answer, waited] of await Promise.all([stalled(false), stalled(true)])) {
      ok(answer.includes(" 408 ") && waited > 5_000 && waited < 25_000, `${answer} after ${Math.round(waited)} ms`);
    }
    expectJson(await transaction(creates("after", 3_000)), 200, "a large write after the stalled ones");
  });

  await step("prepare 250 parents with 40 children each", async () => {
    expectJson(await http.post(`${dbBase}/collections`, { name: "parents", mode: "Schema", fields: [{ name: "n", type: "Whole" }] }, { token }), 201, "parents");
    expectJson(await http.post(`${dbBase}/collections`, { name: "children", mode: "Schema", fields: [{ name: "parent", type: "Ref", refCollection: "parents", onDelete: "Cascade" }] }, { token }), 201, "children");
    expectJson(await transaction(Array.from({ length: 250 }, (_, i) => ({ op: "Create", collection: "parents", id: `p${i}`, data: { n: i } }))), 200, "250 parents");
    expectJson(await transaction(Array.from({ length: maxOperations }, (_, i) => ({ op: "Create", collection: "children", id: `c${i}`, data: { parent: `p${i % 250}` } }))), 200, "10,000 children");
  });

  await step("on one core, ten large transactions at once in their own databases run one after another and commit or are told to wait", async () => {
    const projectId = dbBase.split("/")[2] ?? "";
    const bases = await Promise.all(Array.from({ length: 10 }, async (_, n) => {
      const base = `/projects/${projectId}/databases/many${n}`;
      expectJson(await http.post(`/projects/${projectId}/databases`, { name: `many${n}` }, { token }), 201, `many${n}`);
      expectJson(await http.post(`${base}/collections`, { name: "items", mode: "Schema", fields: [{ name: "sku", type: "Text", required: true }, { name: "qty", type: "Whole", required: true }] }, { token }), 201, `many${n} items`);
      return base;
    }));
    const finished: number[] = [];
    const started = performance.now();
    const answers = await onOneCore(node.pid, () => Promise.all(bases.map(async (base) => {
      const res = await http.post(`${base}/transactions`, { operations: creates("w", maxOperations) }, { token });
      finished.push(performance.now() - started);
      return res;
    })));
    const statuses = answers.map((res) => res.status);
    ok(Math.min(...finished) < Math.max(...finished) / 2, `they run one after another, not all at once: finished after ${finished.map(Math.round).join(" ")} ms`);
    ok(statuses.every((status) => status === 200 || status === 429), `every large transaction commits or is told to wait: ${JSON.stringify(answers.filter((res) => res.status !== 200).map((res) => res.body))}`);
    for (const res of answers.filter((answer) => answer.status === 429)) {
      equal([obj(res.body, "busy")["code"], res.headers.get("retry-after")], ["large_write_busy", "2"], "a large write that waited too long is told to repeat");
    }
    console.log(`    ten 10,000-operation transactions at once: ${statuses.filter((status) => status === 200).length} committed, ${statuses.filter((status) => status === 429).length} told to wait, ${Math.round(performance.now() - started)} ms`);
  });

  await step("near the writer time limit a transaction commits whole or answers 422 transaction_timeout without Retry-After, never 500", async () => {
    await node.stop();
    node = makeNode({ TS_TRANSACTION_WRITER_BUDGET_MS: "15" });
    node.start();
    await node.waitReady(startLimitMs);
    const statuses: number[] = [];
    for (const [i, size] of [100, 500, 1_000, 1_500, 2_000, 2_500, 3_000, 3_500, 4_000, 5_000, 6_000, 7_000, 8_000, maxOperations].flatMap((count) => [count, count]).entries()) {
      const res = await transaction(creates(`t${i}_`, size));
      statuses.push(res.status);
      if (res.status !== 200) {
        equal([res.status, obj(res.body, "timeout body")["code"], res.headers.get("retry-after")], [422, "transaction_timeout", null], `${size} operations out of writer time`);
      }
      for (const id of [`t${i}_0`, `t${i}_${size - 1}`]) {
        expectStatus(await http.get(`${dbBase}/collections/items/documents/${id}`, { token }), res.status === 200 ? 200 : 404, `${size} operations answered ${res.status}: ${id}`);
      }
    }
    ok(statuses.includes(200) && statuses.includes(422), `both sides of the limit were reached: ${statuses.join(" ")}`);
    console.log(`    around a 15 ms limit: ${statuses.filter((status) => status === 200).length} committed, ${statuses.filter((status) => status === 422).length} out of time`);
    expectJson(await transaction(Array.from({ length: 250 }, (_, i) => ({ op: "Delete", collection: "parents", id: `p${i}` }))), 200, "250 deletes that take 10,000 children along have no time limit");
    expectStatus(await http.get(`${dbBase}/collections/children/documents/c9999`, { token }), 404, "the children are gone");
    const heavy = await transaction(Array.from({ length: 200 }, (_, i) => ({ op: "Create", collection: "items", id: `heavy${i}`, data: { sku: `heavy-${i}-${"h".repeat(100_000)}`, qty: i } })));
    equal([heavy.status, obj(heavy.body, "heavy")["code"]], [422, "transaction_timeout"], "200 operations in a body over 2 MiB have the limit");
    const bulk = await http.post(`${dbBase}/collections/items/bulk/insert`, { documents: Array.from({ length: maxOperations }, (_, i) => ({ id: `u${i}`, sku: `u-${i}`, qty: i })) }, { token });
    equal([bulk.status, obj(bulk.body, "bulk timeout")["code"]], [422, "transaction_timeout"], "bulk insert out of writer time");
    await absent("u0", "nothing of the timed-out bulk insert was written");
  });
}
