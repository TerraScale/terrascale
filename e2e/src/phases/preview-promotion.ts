import { setTimeout as sleep } from "node:timers/promises";
import { equal, obj, ok, str, type JsonObject } from "../assert.ts";
import { expectJson, expectStatus, type HttpClient } from "../http.ts";
import { parseJsonReply, RawWebSocket, sendToApp } from "../wasm-fixtures.ts";

export async function previewPromotion(http: HttpClient, token: string, project: string, live: URL, manifest: JsonObject, module: string): Promise<void> {
  const base = `/projects/${project}`;
  const path = `${base}/apps/${manifest["name"]}/previews`;
  const request = { key: "pr-12", data: "copy", manifest: { ...manifest, limits: { memoryMb: 128, timeoutMs: 14000, concurrency: 8 } } };
  expectStatus(await http.post(`${base}/databases/appdb/collections`, { name: "notes", mode: "Schemaless" }, { token }), 201, "create preview source");
  const write = async (origin: URL, id: string) => {
    const body = JSON.stringify({ collection: "notes", id, data: { title: id } });
    equal((await sendToApp(http.baseUrl, origin, "POST", "/db", { body, headers: { "Content-Type": "application/json" } })).status, 200, id);
  };
  const read = async (origin: URL, id: string) => parseJsonReply(await sendToApp(http.baseUrl, origin, "GET", `/db?id=${id}`), 200, id)["result"] !== null;
  await write(live, "before");
  for (let attempt = 0; ; attempt++) {
    const copy = expectJson(await http.post(`${path}/data`, request, { token }), 202, "prepare preview");
    if (copy["state"] === "ready") break;
    ok(copy["state"] === "copying" && attempt < 15, "preview copy completes");
    await sleep(2000);
  }
  const preview = expectJson(await http.post(path, { ...request, module }, { token }), 200, "create copied preview");
  const address = new URL(str(preview["url"], "preview URL"));
  equal(await read(address, "before"), true, "preview contains production documents");
  const room = "preview-isolation";
  const production = await RawWebSocket.connect(http.baseUrl, live, "/ws?room=" + room);
  const isolated = await RawWebSocket.connect(http.baseUrl, address, "/ws?room=" + room);
  try {
    const publish = async (origin: URL, text: string) => {
      const body = JSON.stringify({ room, event: "notice", data: { text } });
      parseJsonReply(await sendToApp(http.baseUrl, origin, "POST", "/realtime/publish", { body, headers: { "Content-Type": "application/json" } }), 200, text);
    };
    await publish(live, "production-only");
    await publish(address, "preview-only");
    ok((await isolated.nextMessage("preview room")).includes("preview-only"), "production messages stay out of the preview");
    ok((await production.nextMessage("production room")).includes("production-only"), "production receives its own message");
    production.sendText("probe");
    equal(await production.nextMessage("production probe"), "ack:probe", "preview messages stay out of production");
    isolated.sendText("probe");
    equal(await isolated.nextMessage("preview probe"), "ack:probe", "preview socket uses its own release");
  } finally {
    production.close();
    isolated.close();
  }
  await write(address, "private");
  await write(live, "after");
  equal(await read(address, "after"), false, "preview does not see later production writes");
  expectStatus(await http.post(`${path}/${preview["version"]}/promote`, {}, { token }), 200, "promote preview");
  expectStatus(await http.delete(`${path}/keys/pr-12`, { token }), 200, "delete promoted preview by key");
  equal(await read(live, "private"), false, "promotion leaves private writes out of production");
  equal(await read(live, "after"), true, "promotion preserves the live database");
}

export async function previewPermissions(http: HttpClient, token: string, project: string, manifest: JsonObject, module: string): Promise<void> {
  const base = `/projects/${project}`;
  const app = `${base}/apps/${manifest["name"]}`;
  const key = expectJson(await http.post(`${base}/keys`, { name: "preview-test", scopes: ["apps:preview"] }, { token }), 201, "create preview key");
  const previewToken = str(key["secret"], "preview credential");
  const secret = `${app}/secrets/PREVIEW_PROBE`;
  try {
    expectStatus(await http.send("PUT", secret, { token, json: { kind: "text", value: "production" } }), 200, "set production secret");
    const request = { key: "pr-19", data: "live", manifest, module };
    const preview = expectJson(await http.post(`${app}/previews`, request, { token: previewToken }), 200, "create restricted preview");
    const url = new URL(str(preview["url"], "preview address"));
    const read = () => sendToApp(http.baseUrl, url, "GET", "/secrets?name=PREVIEW_PROBE");
    equal((await read()).status, 404, "production secret is unavailable");
    expectStatus(await http.send("PUT", app + "/preview-secrets/PREVIEW_PROBE", { token, json: { kind: "text", value: "preview" } }), 200, "set preview secret");
    equal(obj(parseJsonReply(await read(), 200, "read preview secret")["result"], "secret")["value"], "preview", "preview reads its own value");
    equal((await sendToApp(http.baseUrl, url, "POST", "/preview-job")).status, 200, "preview scheduling succeeds");
    equal(expectJson(await http.get(`${app}/jobs`, { token }), 200, "list production jobs")["items"], [], "preview cannot schedule production jobs");
  } finally {
    await http.delete(`${app}/previews/keys/pr-19`, { token });
    await http.delete(app + "/preview-secrets/PREVIEW_PROBE", { token });
    await http.delete(secret, { token });
    await http.delete(`${base}/keys/${str(obj(key["key"], "preview key")["id"], "preview key ID")}`, { token });
  }
}
