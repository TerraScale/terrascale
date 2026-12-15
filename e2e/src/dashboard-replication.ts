import { equal, ok, str } from "./assert.ts";
import { expectStatus, type HttpClient } from "./http.ts";

export async function insertThroughConsole(h1: HttpClient, h2: HttpClient, token: string, projectId: string): Promise<string> {
  const query = `projectId=${projectId}&db=main&col=orders`;
  const inserted = await h1.form(`/app/_/explorer/insert?${query}`, { json: JSON.stringify({ id: "o_gru", from: "gru" }) }, {
    headers: { origin: h1.baseUrl, cookie: `ts_session=${token}`, "datastar-request": "true" },
  });
  expectStatus(inserted, 200, "console insert on gru-1");
  const cookie = inserted.headers.getSetCookie().find(value => value.startsWith("ts_bookmark="))?.split(";")[0] ?? "";
  const scoped = decodeURIComponent(cookie.slice("ts_bookmark=".length)).split("|");
  equal(scoped.length, 2, "console insert scopes the bookmark to its database");
  const start = performance.now();
  const navigation = await h2.get("/app/_/navigate?to=%2Fapp%2Fkeys", { headers: { cookie: `ts_session=${token}; ${cookie}`, accept: "text/event-stream" } });
  ok(performance.now() - start < 3000, "navigation must finish before a replication wait times out");
  expectStatus(navigation, 200, "cross-region navigation after a document write");
  ok(navigation.text.includes('"_tab":"keys"'), "unrelated tab renders on fra-1");
  return str(scoped[1], "insert bookmark");
}
