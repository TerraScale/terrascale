import http from "node:http";
import { equal, ok, str } from "./assert.ts";
import { expectStatus, type HttpClient } from "./http.ts";

export async function insertThroughConsole(h1: HttpClient, h2: HttpClient, token: string, projectId: string): Promise<string> {
  const warm = (tab: string) =>
    h2.get(`/app/_/navigate?to=${encodeURIComponent(`/app/${tab}?projectId=${projectId}`)}`, {
      headers: { cookie: `ts_session=${token}`, accept: "text/event-stream", "datastar-request": "true" },
    });
  await Promise.all([warm("keys"), warm("overview")]);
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
  const [keys, overview, dbList, dbDetail] = await Promise.all([
    navigate("keys", cookie),
    navigate("overview", `ts_bookmark=${encodeURIComponent(bookmark)}`),
    h2.get(`/app/_/tabs/databases?projectId=${projectId}`, { headers: { cookie: `ts_session=${token}; ${cookie}`, "datastar-request": "true" } }),
    h2.get(`/app/_/tabs/databases?projectId=${projectId}&db=main`, { headers: { cookie: `ts_session=${token}; ${cookie}`, "datastar-request": "true" } }),
  ]);
  ok(keys.includes(`[data-tab='keys'][data-project='${projectId}'] #ts-tab`), "keys render in the selected project");
  ok(overview.includes("data: selector #ts-tab\n") && !overview.includes("/app/_/tabs/overview"), "legacy cookies allow a single-request overview");
  expectStatus(dbList, 200, "databases directory renders on fra-1");
  expectStatus(dbDetail, 200, "database detail renders on fra-1");
  for (const [label, html] of [["databases directory", dbList.text], ["database detail", dbDetail.text]] as const) {
    ok(!/Primary region|Read replicas|· primary|>Replica</i.test(html), `${label} never labels regions as primary or replica`);
  }
  ok(dbDetail.text.includes("Multi-write &amp; multi-read in every active region"), "database regions panel describes multi-write and multi-read access");
  ok(dbDetail.text.includes("Read &amp; write"), "database regions render as read & write");
  return bookmark;
}

export async function slowWriteThroughOtherRegion(url: string, path: string, token: string, owner: HttpClient): Promise<void> {
  const body = JSON.stringify({ id: "slow_1", note: "x".repeat(3000) });
  const started = performance.now();
  const status = await new Promise<number>((resolve, reject) => {
    const req = http.request(`${url}${path}/collections/records/documents`, { method: "POST", headers: { authorization: `Bearer ${token}`, "content-type": "application/json", "content-length": String(body.length) } }, (res) => {
      res.resume();
      res.on("end", () => resolve(res.statusCode ?? 0));
    });
    req.on("error", reject);
    const chunks = body.match(/[\s\S]{1,150}/g) ?? [];
    const send = (i: number): void => {
      if (i === chunks.length) {
        req.end();
        return;
      }
      req.write(chunks[i]);
      setTimeout(() => send(i + 1), 300);
    };
    send(0);
  });
  equal(status, 201, "a write whose body takes longer than the forwarding read limit still lands");
  ok(performance.now() - started > 4500, "the slow body took longer than the 4 s read limit");
  expectStatus(await owner.get(`${path}/collections/records/documents/slow_1`, { token }), 200, "the slow write is stored on gru-1");
}
