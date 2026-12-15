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
  const bookmark = str(scoped[1], "insert bookmark");
  const navigate = async (tab: string, marker: string) => {
    const target = encodeURIComponent(`/app/${tab}?projectId=${projectId}`);
    const start = performance.now();
    const navigation = await h2.get(`/app/_/navigate?to=${target}`, {
      headers: { cookie: `ts_session=${token}; ${marker}`, accept: "text/event-stream", "datastar-request": "true" },
    });
    ok(performance.now() - start < 2000, `${tab} must render before a replication wait times out`);
    expectStatus(navigation, 200, "cross-region navigation after a document write");
    ok(navigation.text.includes(`"_tab":"${tab}"`), `${tab} renders on fra-1`);
    ok(navigation.text.includes('data: signals {"_tabLoading":false'), `${tab} data arrives with navigation`);
    return navigation.text;
  };
  const [keys, overview] = await Promise.all([navigate("keys", cookie), navigate("overview", `ts_bookmark=${encodeURIComponent(bookmark)}`)]);
  ok(keys.includes(`[data-tab='keys'][data-project='${projectId}'] #ts-tab`), "keys render in the selected project");
  ok(overview.includes("data: selector #ts-tab\n") && !overview.includes("/app/_/tabs/overview"), "legacy cookies allow a single-request overview");
  return bookmark;
}
