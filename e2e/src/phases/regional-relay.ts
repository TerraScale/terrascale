import { randomBytes } from "node:crypto";
import { arr, equal, obj, ok, str } from "../assert.ts";
import type { ClusterNode } from "../cluster.ts";
import { expectJson, expectStatus, HttpClient } from "../http.ts";
import { reservePorts, startLimitMs } from "../server.ts";

export async function checkRegionalRelay(
  makeNode: (name: string, region: string, port: number, internal: number) => ClusterNode,
  setPeers: (content: string, count: number) => Promise<void>,
  linked: string, count: number, secret: string, source: ClusterNode, relay: ClusterNode, base: string, token: string,
): Promise<void> {
  const [port, internalHttpPort] = (await reservePorts(2)).ports;
  ok(port && internalHttpPort, "reserved relay destination ports");
  const replica = makeNode("fra-2", "fra", port, internalHttpPort);
  const origin = new HttpClient(source.url);
  const destination = new HttpClient(replica.url);
  const peer = new HttpClient(str(relay.internalUrl, "relay URL"));
  const headers = { "x-terrascale-peer-secret": secret, "x-terrascale-peer-node": "gru-1" };
  const projectId = str(base.split("/")[2], "project id");
  const databaseKey = `p_${projectId}_relaydb`;
  const db = `/projects/${projectId}/databases/relaydb`;
  const push = "/internal/replication/push";
  const stream = "/internal/replication/stream";
  expectStatus(await peer.get(stream), 401, "push stream requires a peer secret");
  expectStatus(await peer.get(stream, { headers }), 400, "push stream requires a protocol upgrade");
  const status = expectJson(await peer.get("/internal/replication/status", { headers }), 200, "stream status");
  ok(Number(obj(status["compression"], "wire metrics")["streamPushes"]) > 0, "cross-region stream applied pushes");
  const documents = `${db}/collections/relaytest/documents`;
  try {
    await setPeers(JSON.stringify([...JSON.parse(linked), { nodeId: "fra-2", region: "fra", host: "127.0.0.1", internalHttpPort }]), count + 1);
    replica.start();
    await replica.waitReady(startLimitMs);
    expectJson(await origin.post(`/projects/${projectId}/databases`, { name: "relaydb" }, { token }), 201, "relay database");
    expectJson(await origin.post(`${db}/collections`, { name: "relaytest", mode: "Schemaless" }, { token }), 201, "relay collection");
    const shared = randomBytes(6144).toString("hex");
    for (const id of ["a", "b"]) {
      expectJson(await origin.post(documents, { id, shared }, { token }), 201, "write relay document");
    }
    const deadline = Date.now() + 20000;
    while ((await destination.get(`${documents}/b`, { token })).status !== 200 && Date.now() < deadline) {
      await new Promise(resolve => setTimeout(resolve, 100));
    }
    expectJson(await destination.get(`${documents}/b`, { token }), 200, "third replica receives document");
    const writer = new HttpClient(str(source.internalUrl, "source URL"));
    const pulled = expectJson(await writer.get(`/internal/replication/pull?db=${databaseKey}&limit=1000`, { headers: { ...headers, "x-terrascale-peer-node": "fra-1" } }), 200, "read real operations");
    const request = { sourceNode: "gru-1", databaseKey, entries: arr(pulled["entries"], "entries"), relayTargets: ["fra-2"], restoreEpoch: pulled["restoreEpoch"] };
    const json = Buffer.from(JSON.stringify(request));
    const first = json.indexOf(shared);
    const second = json.indexOf(shared, first + shared.length);
    ok(first >= 0 && second > first, "two document payloads");
    const header = Buffer.alloc(20);
    header.write("TSD1");
    [json.length, second, first, shared.length].forEach((value, i) => header.writeInt32LE(value, 4 + 4 * i));
    const body = Buffer.concat([header, json.subarray(0, second), json.subarray(second + shared.length)]);
    const result = expectJson(await peer.send("POST", push, { body, headers, contentType: "application/json" }), 200, "relay binary delta");
    equal(result["relayed"], true, "downstream confirmed delivery");
    equal(Number(result["applied"]) + Number(result["duplicates"]), request.entries.length, "the relay accounts for every entry on first delivery");
    const compact = async (batch: boolean, relayed: boolean): Promise<void> => {
      const item = { databaseKey, entries: request.entries, restoreEpoch: request.restoreEpoch };
      const reply = await fetch(relay.internalUrl + push + (batch ? "/batch" : ""), {
        method: "POST",
        headers: { ...headers, "content-type": "application/json", "x-ts-ack": "1", "accept-encoding": "identity" },
        body: JSON.stringify(batch ? { sourceNode: request.sourceNode, batches: [item, item] } : request),
      });
      equal(reply.status, 200, "compact push status");
      equal(reply.headers.get("content-type"), "application/x-ts-ack", "negotiated receipt");
      const bytes = Buffer.from(await reply.arrayBuffer());
      equal(bytes[0], 1, "receipt version");
      equal(bytes[1], batch ? 2 : 0, "receipt shape");
      let offset = 3 + bytes.readUInt8(2);
      equal(bytes.toString("utf8", 3, offset), "fra-1", "receipt node");
      for (let i = 0; i < (batch ? 2 : 1); i++) {
        equal(bytes.readInt32LE(offset), 0, "duplicate delivery applied nothing");
        equal(bytes.readInt32LE(offset + 4), request.entries.length, "every entry is a duplicate on replay");
        equal(Number(bytes.readBigInt64LE(offset + 16)), result["localHighWaterSeq"], "sequence");
        equal(Number(bytes.readBigInt64LE(offset + 24)), result["maxHlc"], "clock");
        equal(bytes[offset + 32], Number(relayed), "downstream confirmation");
        const end = offset + 34 + bytes.readUInt8(offset + 33);
        equal(bytes.toString("utf8", offset + 34, end), databaseKey, "receipt database");
        offset = end;
      }
      equal(offset, bytes.length, "exact receipt length");
    };
    await compact(false, true);
    await compact(true, false);
    const mixed = expectJson(await peer.post(push + "/batch", {
      sourceNode: request.sourceNode,
      batches: [{ databaseKey, entries: request.entries, restoreEpoch: request.restoreEpoch }, { databaseKey: "/", entries: [] }],
    }, { headers: { ...headers, "x-ts-ack": "1" } }), 200, "mixed results retain JSON errors");
    const items = arr(mixed["results"], "mixed receipts");
    equal(obj(items[0], "successful item")["statusCode"], 200, "successful status");
    equal(obj(items[1], "failed item")["errorCode"], "invalid_database", "failure preserved");
    body.writeInt32LE(second + 1, 12);
    expectStatus(await peer.send("POST", push, { body, headers, contentType: "application/json" }), 400, "invalid copy offset");
    expectStatus(await peer.post(push, { ...request, relayTargets: ["gru-1"] }, { headers }), 400, "reject cross-region relay");
    await replica.stop();
    const missing = expectJson(await peer.post(push, request, { headers }), 200, "relay while downstream offline");
    equal(missing["relayed"], false, "unavailable destination never acknowledged");
    await compact(false, false);
  } finally {
    await replica.stop();
    await setPeers(linked, count);
  }
}
