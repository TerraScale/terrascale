import { randomBytes } from "node:crypto";
import { arr, equal, ok, str } from "../assert.ts";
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
    equal(result["relayed"], true, "downstream confirmed duplicate delivery");
    body.writeInt32LE(second + 1, 12);
    expectStatus(await peer.send("POST", push, { body, headers, contentType: "application/json" }), 400, "invalid copy offset");
    expectStatus(await peer.post(push, { ...request, relayTargets: ["gru-1"] }, { headers }), 400, "reject cross-region relay");
    await replica.stop();
    const missing = expectJson(await peer.post(push, request, { headers }), 200, "relay while downstream offline");
    equal(missing["relayed"], false, "unavailable destination never acknowledged");
  } finally {
    await replica.stop();
    await setPeers(linked, count);
  }
}
