import { createHmac } from "node:crypto";
import { createClient, type FetchLike } from "../../../sdk/ts/dist/index.js";
import { arr, equal, ok, str } from "../assert.ts";
import type { Context } from "../context.ts";
import { expectJson, expectStatus, type HttpClient } from "../http.ts";
import { nextFrame } from "../live-wire.ts";
import type { Step } from "../runner.ts";
import { serverFeatures } from "../server.ts";
import { SseStream } from "../sse.ts";
import { createTenant, type Tenant } from "../tenant.ts";

type RecordedCall = {
  readonly method: string;
  readonly url: URL;
  readonly authorization: string | null;
  readonly status: number;
  readonly headers: Headers;
};

const db = "cdndb";
const col = "articles";
const expectedCdnCacheControl = `max-age=${serverFeatures.readCdnTtlSeconds}, stale-while-revalidate=${serverFeatures.readCdnSwrSeconds}`;
const weakEtagPattern = /^W\/"[0-9a-f]+"$/;

function signEdgeAuth(signingKey: string, projectId: string, requestPath: string, unixSeconds: number): string {
  const payload = `edge-auth:v0\n${projectId}\n${requestPath}\n${unixSeconds}`;
  const mac = createHmac("sha256", signingKey).update(payload).digest("base64url");
  return `v0.${unixSeconds}.${mac}`;
}

function createRecorder(): { readonly fetch: FetchLike; readonly calls: RecordedCall[]; last(): RecordedCall } {
  const calls: RecordedCall[] = [];
  const fetch: FetchLike = async (input, init) => {
    const requestHeaders = new Headers(init?.headers);
    const response = await globalThis.fetch(input, init);
    calls.push({
      method: (init?.method ?? "GET").toUpperCase(),
      url: new URL(input),
      authorization: requestHeaders.get("authorization"),
      status: response.status,
      headers: response.headers,
    });
    return response;
  };
  return {
    fetch,
    calls,
    last(): RecordedCall {
      const call = calls.at(-1);
      ok(call !== undefined, "expected at least one recorded SDK HTTP call");
      return call;
    },
  };
}

function assertCacheableHeaders(headers: Headers, expectedTags: readonly string[], label: string): string {
  equal(headers.get("cache-control")?.split(/,\s*/).sort(), ["max-age=0", "must-revalidate", "public"], `${label} cache-control`);
  equal(headers.get("cloudflare-cdn-cache-control"), expectedCdnCacheControl, `${label} Cloudflare-CDN-Cache-Control`);
  const etag = str(headers.get("etag"), `${label} ETag`);
  ok(weakEtagPattern.test(etag), `${label} ETag must be weak hex digest (got ${etag})`);
  const rawTags = str(headers.get("cache-tag"), `${label} Cache-Tag`);
  const tags = rawTags.split(",").map((tag) => tag.trim());
  for (const expected of expectedTags) {
    ok(tags.includes(expected), `${label} Cache-Tag missing ${expected} (got ${rawTags})`);
  }
  return etag;
}

function assertNoStoreHeaders(headers: Headers, label: string): void {
  equal(headers.get("cache-control"), "no-store", `${label} cache-control`);
  equal(headers.get("cloudflare-cdn-cache-control"), null, `${label} must omit Cloudflare-CDN-Cache-Control`);
  equal(headers.get("cache-tag"), null, `${label} must omit Cache-Tag`);
}

export async function checkProxiedRead(http: HttpClient, project: string, collection: string, token: string): Promise<void> {
  const path = `${collection}/documents/br_1`;
  const signature = signEdgeAuth(serverFeatures.edgeReadSigningKey, project, path, Math.floor(Date.now() / 1000));
  const headers = { "x-ts-edge-auth": signature, "accept-encoding": "br", "cf-ray": "8f00000000000000-FRA" };
  const response = await http.get(path, { headers });
  const doc = expectJson(response, 200, "compressed cross-region read");
  equal(doc["id"], "br_1", "proxied document ID");
  equal(response.headers.get("vary")?.toLowerCase(), "accept-encoding", "proxy preserves encoding variants");
  const etag = assertCacheableHeaders(response.headers, [`db:${project}:gru_only`], "proxied read");
  const repeat = await http.get(path, { headers: { ...headers, "if-none-match": etag, "accept-encoding": "identity" } });
  expectStatus(repeat, 304, "same document across encodings");
  equal(repeat.text, "", "empty conditional response");
  equal(repeat.headers.get("vary")?.toLowerCase(), "accept-encoding", "304 keeps encoding variants");
  const query = { where: { country: "BR" }, limit: 1 };
  const optIn = { "x-terrascale-read-cache": "private" };
  const proxied = await http.post(`${collection}/query`, query, { token, headers: optIn });
  const result = expectJson(proxied, 200, "private cross-region query");
  equal(result["items"], [doc], "forwarded query matches document");
  equal(proxied.headers.get("cache-control"), "private, max-age=30, must-revalidate", "proxy preserves the private read policy");
  equal(proxied.headers.get("cloudflare-cdn-cache-control"), null, "private query never enters CDN");
  for (const requestHeaders of [{}, { ...optIn, cookie: "preference=1" }]) {
    const bypass = await http.post(`${collection}/query`, query, { token, headers: requestHeaders });
    equal(expectJson(bypass, 200, "cross-region bypass"), result, "bypass preserves the query result");
    ok(bypass.headers.get("cache-control")?.includes("no-store") === true, "proxied query requires a private opt-in and no cookies");
  }
}

export async function readCdnPhase(ctx: Context, step: Step): Promise<void> {
  const { http } = ctx;
  let tenant: Tenant | undefined;

  await step("public endpoints (/health, /ready, /discovery, /regions) return Cache-Control: no-store", async () => {
    const paths = ["/health", "/ready", "/discovery", "/regions"] as const;
    const responses = await Promise.all(paths.map((path) => http.get(path)));
    paths.forEach((path, index) => {
      const res = responses[index];
      ok(res !== undefined, `missing response for ${path}`);
      expectStatus(res, 200, `GET ${path}`);
      assertNoStoreHeaders(res.headers, `GET ${path}`);
    });
  });

  await step("SDK read token exchange, canonical GET CDN headers, X-TS-Edge-Auth, 304 ETag, bookmark bypass and fail-closed auth", async () => {
    tenant = await createTenant(http, "cdn", db, true);
    const token = tenant.key;
    const otherProject = expectJson(await http.post("/projects", { name: "cdn_other" }, { token: tenant.userToken }), 201, "POST other project");
    const otherProjectId = str(otherProject["id"], "otherProject.id");

    expectJson(
      await http.post(
        `/databases/${db}/collections`,
        {
          name: col,
          mode: "Schema",
          fields: [
            { name: "title", type: "Text", required: true, searchable: true },
            { name: "category", type: "Text", required: true },
          ],
        },
        { token },
      ),
      201,
      "POST articles collection",
    );

    const seedA1 = await http.post(
      `/databases/${db}/collections/${col}/documents`,
      { id: "a1", title: "Cloudflare Edge Read CDN", category: "cdn" },
      { token },
    );
    expectJson(seedA1, 201, "seed a1");
    const writeBookmark = str(seedA1.headers.get("x-terrascale-bookmark"), "seed a1 x-terrascale-bookmark");
    expectJson(
      await http.post(
        `/databases/${db}/collections/${col}/documents`,
        { id: "a2", title: "SQLite Storage Engine", category: "storage" },
        { token },
      ),
      201,
      "seed a2",
    );

    const dbTag = `db:${tenant.projectId}:${db}`;
    const colTag = `col:${tenant.projectId}:${db}:${col}`;
    const allDocsTag = `docs:${tenant.projectId}:${db}:${col}`;
    const docTag = `doc:${tenant.projectId}:${db}:${col}:a1`;

    const catalog = await createClient({ url: http.baseUrl }).billing.plans();
    ok(catalog.ok && catalog.data.length > 0, "public plan catalog from the SDK");
    for (const plan of catalog.data) {
      equal(plan.freeReadCdn?.maxAgeSeconds, serverFeatures.readCdnTtlSeconds, plan.slug + " CDN freshness window");
      equal(plan.freeReadCdn?.staleWhileRevalidateSeconds, serverFeatures.readCdnSwrSeconds, plan.slug + " CDN revalidation window");
      ok((plan.freeReadCdn?.readTokenTtlSeconds ?? 0) > 0, plan.slug + " read token lifetime");
    }

    const mainRecorder = createRecorder();
    const sdk = createClient({ url: http.baseUrl, apiKey: token, fetch: mainRecorder.fetch });
    const articles = sdk.db(db).collection(col);

    const firstDoc = await articles.get("a1");
    ok(firstDoc.ok && firstDoc.data.id === "a1", "1st SDK get(a1) must succeed");
    const firstDocCall = mainRecorder.last();
    equal(firstDocCall.method, "GET", "1st SDK get method");
    equal(firstDocCall.authorization, `Bearer ${token}`, "1st SDK get uses raw API key");
    assertNoStoreHeaders(firstDocCall.headers, "1st SDK raw-key get");
    const readToken = str(firstDocCall.headers.get("x-terrascale-read-token"), "1st SDK get X-TerraScale-Read-Token");
    ok(readToken.startsWith("v0."), `read token must start with v0. (got ${readToken.slice(0, 16)})`);

    const queryColdRecorder = createRecorder();
    const coldQuery = await createClient({ url: http.baseUrl, apiKey: token, fetch: queryColdRecorder.fetch })
      .db(db)
      .collection(col)
      .query()
      .whereEq("category", "cdn")
      .run();
    ok(coldQuery.ok && coldQuery.data.items.length === 1, "1st SDK query must succeed");
    const coldQueryCall = queryColdRecorder.last();
    equal(coldQueryCall.method, "GET", "1st SDK query method");
    equal(coldQueryCall.authorization, `Bearer ${token}`, "1st SDK query uses raw API key");
    assertNoStoreHeaders(coldQueryCall.headers, "1st SDK raw-key query");
    ok(str(coldQueryCall.headers.get("x-terrascale-read-token"), "1st SDK query read token").startsWith("v0."), "1st SDK query issues read token");

    const searchColdRecorder = createRecorder();
    const coldSearch = await createClient({ url: http.baseUrl, apiKey: token, fetch: searchColdRecorder.fetch })
      .db(db)
      .collection(col)
      .search("Cloudflare");
    ok(coldSearch.ok && coldSearch.data.items.length === 1, "1st SDK search must succeed");
    const coldSearchCall = searchColdRecorder.last();
    equal(coldSearchCall.method, "GET", "1st SDK search method");
    equal(coldSearchCall.authorization, `Bearer ${token}`, "1st SDK search uses raw API key");
    assertNoStoreHeaders(coldSearchCall.headers, "1st SDK raw-key search");
    ok(str(coldSearchCall.headers.get("x-terrascale-read-token"), "1st SDK search read token").startsWith("v0."), "1st SDK search issues read token");

    const before = mainRecorder.calls.length;
    const [cachedDoc, concurrentDoc] = await Promise.all([articles.get("a1"), articles.get("a1")]);
    ok(concurrentDoc.ok && cachedDoc.ok && concurrentDoc.data !== cachedDoc.data, "concurrent reads return independent documents");
    equal(mainRecorder.calls.length - before, 1, "identical concurrent reads share a request");
    ok(cachedDoc.ok && cachedDoc.data.id === "a1", "2nd SDK get(a1) must succeed");
    const cachedDocCall = mainRecorder.last();
    equal(cachedDocCall.method, "GET", "2nd SDK get method");
    equal(cachedDocCall.authorization, `Bearer ${readToken}`, "2nd SDK get uses cached read token");
    equal(cachedDocCall.url.pathname, `/projects/${tenant.projectId}/databases/${db}/collections/${col}/documents/a1`, "token read matches Cloudflare snippet route");
    ok(!cachedDocCall.headers.get("cache-tag")?.split(",").some(tag => tag.trim() === colTag), "unrelated writes preserve the cached document");
    const docEtag = assertCacheableHeaders(cachedDocCall.headers, [dbTag, allDocsTag, docTag], "2nd SDK get(a1)");

    const many = await articles.getMany(["a2", "missing", "a1", "a2"], { select: ["title"] });
    ok(many.ok, "one projected lookup for multiple IDs");
    equal(many.data.map(row => row?.id ?? null), ["a2", null, "a1", "a2"], "getMany preserves order and gaps");
    equal(mainRecorder.calls.length - before, 2, "getMany sends exactly one additional request");
    equal(mainRecorder.last().url.searchParams.get("includeTotal"), "false", "getMany skips totals");

    const single = await articles.getMany(["a1", "a1"], { select: ["category"] });
    ok(single.ok, "one distinct ID with a projection");
    equal(single.data.map(row => row?.data), [{ category: "cdn" }, { category: "cdn" }], "duplicate IDs return only selected fields");
    equal(mainRecorder.last().url.pathname, cachedDocCall.url.pathname, "a single distinct ID reuses the document route");
    equal(mainRecorder.last().url.search, "?select=category", "a single projection uses the same cache key as get");
    assertCacheableHeaders(mainRecorder.last().headers, [dbTag, allDocsTag, docTag], "projected lookup");
    const fields = await articles.getMany(["a1"], { select: ["title", "category"] });
    ok(fields.ok, "one ID with multiple selected fields");
    equal(fields.data[0]?.data, { title: "Cloudflare Edge Read CDN", category: "cdn" }, "selected document fields");
    equal(mainRecorder.last().url.pathname, cachedDocCall.url.pathname, "multi-field lookup uses the document route");
    equal(mainRecorder.last().url.searchParams.get("select"), "title,category", "multi-field selection");
    const missing = await articles.getMany(["missing"]);
    ok(missing.ok, "a missing document is a gap");
    equal(missing.data, [null], "one missing document preserves its position");
    const unknown = await sdk.db(db).collection("absent").getMany(["a1"]);
    ok(!unknown.ok && unknown.error.code === "collection_not_found", "a missing collection remains an error");

    const medium = await articles.getMany(["a1", ...Array.from({ length: 90 }, (_, i) => "missing_" + String(i).padStart(16, "0"))]);
    ok(medium.ok && medium.data[0]?.id === "a1", "extended query returns the matching document");
    equal(mainRecorder.last().method, "GET", "medium ID batch remains eligible for the CDN");
    ok(mainRecorder.last().url.search.length > 2048, "exercise expanded GET window");
    assertCacheableHeaders(mainRecorder.last().headers, [dbTag, colTag], "extended GET");

    const cachedQuery = await articles.query().whereEq("category", "cdn").run();
    ok(cachedQuery.ok && cachedQuery.data.items.length === 1, "2nd SDK canonical GET query must succeed");
    const cachedQueryCall = mainRecorder.last();
    equal(cachedQueryCall.method, "GET", "2nd SDK query method");
    ok(cachedQueryCall.url.pathname.endsWith(`/collections/${col}/documents`) && cachedQueryCall.url.searchParams.has("where"), "SDK query must route over canonical GET /documents?where=...");
    equal(cachedQueryCall.authorization, `Bearer ${readToken}`, "2nd SDK query uses cached read token");
    assertCacheableHeaders(cachedQueryCall.headers, [dbTag, colTag], "2nd SDK query");

    const callsBeforeRepeat = mainRecorder.calls.length;
    const repeat = await articles.query().whereEq("category", "cdn").run();
    ok(repeat.ok, "repeat query succeeds");
    equal(mainRecorder.calls.length, callsBeforeRepeat + 1, "repeat query reaches the network with local caching off");
    equal(mainRecorder.last().url.href, cachedQueryCall.url.href, "repeat reads reuse the exact CDN URL");
    assertCacheableHeaders(mainRecorder.last().headers, [dbTag, colTag], "repeat query remains cacheable");
    equal(sdk.getReadDiagnostics().counts.cfCacheHits, 0, "direct origin responses never count as CDN hits");

    const cachedSearch = await articles.search("Cloudflare");
    ok(cachedSearch.ok && cachedSearch.data.items.length === 1, "2nd SDK canonical GET search must succeed");
    const cachedSearchCall = mainRecorder.last();
    equal(cachedSearchCall.method, "GET", "2nd SDK search method");
    ok(cachedSearchCall.url.pathname.endsWith(`/collections/${col}/search`) && cachedSearchCall.url.searchParams.get("q") === "Cloudflare", "SDK search must route over canonical GET /search?q=...");
    equal(cachedSearchCall.authorization, `Bearer ${readToken}`, "2nd SDK search uses cached read token");
    assertCacheableHeaders(cachedSearchCall.headers, [dbTag, colTag], "2nd SDK search");

    const recorder = createRecorder();
    const privateClient = createClient({ url: http.baseUrl, apiKey: token, readCache: true, fetch: recorder.fetch });
    const local = privateClient.db(db).collection(col);
    const ids = ["a2", "a1", ...Array.from({ length: 498 }, (_, i) => "absent_" + i)];
    const batch = await Promise.all(ids.map(id => local.get(id)));
    equal(recorder.calls.length, 1, "500 compatible lookups use one request");
    equal(recorder.last().method, "POST", "large lookup avoids splitting the query across GET requests");
    equal(recorder.last().headers.get("cache-control"), "private, max-age=30, must-revalidate", "private cache policy");
    equal(recorder.last().headers.get("cloudflare-cdn-cache-control"), null, "POST never populates a shared cache");
    equal(batch.map(result => result.ok ? result.data.id : result.error.status), ["a2", "a1", ...ids.slice(2).map(() => 404)], "batch preserves order and missing IDs");
    const again = await local.getMany(ids);
    ok(again.ok && again.data[0]?.id === "a2", "same sorted IDs reuse the POST result");
    equal(recorder.calls.length, 1, "repeating the batch stays local");
    const projection = (limit: number) => local.runQuery({ limit, computed: [{ as: "label", expr: { field: "title" } }] });
    const [left, right] = await Promise.all([projection(1), projection(1)]);
    ok(left.ok && right.ok && left.data !== right.data, "concurrent POST reads return independent results");
    equal(recorder.calls.length, 2, "concurrent identical POST reads share one request");
    const both = await projection(2);
    ok(both.ok && both.data.items.length === 2, "different POST body cannot reuse the previous result");
    equal(recorder.calls.length, 3, "different projection limit needs another read");
    privateClient.setBookmark(writeBookmark);
    ok((await projection(2)).ok, "bookmarked POST succeeds");
    equal(recorder.calls.length, 4, "bookmark bypasses private cache");
    assertNoStoreHeaders(recorder.last().headers, "bookmarked POST");
    privateClient.setBookmark(null);
    const clock = await local.runQuery({ computed: [{ as: "current", expr: { op: "Now", args: [] } }] });
    ok(clock.ok, "clock expression succeeds");
    assertNoStoreHeaders(recorder.last().headers, "clock expression");
    ok((await projection(2)).ok, "cache projection before a write");
    ok((await local.update("a2", { title: "Updated Storage Engine" })).ok, "write through the caching client");
    privateClient.setBookmark(null);
    const afterWrite = recorder.calls.length;
    const updated = await projection(2);
    ok(updated.ok && updated.data.items.some(row => row.data["label"] === "Updated Storage Engine"), "write invalidates cached projection");
    equal(recorder.calls.length, afterWrite + 1, "write forces a fresh projection");
    const bypass = await local.runQuery({ limit: 2, computed: [{ as: "label", expr: { field: "title" } }] }, { cache: "no-store" });
    ok(bypass.ok, "no-store query succeeds");
    equal(recorder.calls.length, afterWrite + 2, "no-store bypasses the private cache");
    assertNoStoreHeaders(recorder.last().headers, "no-store projection");
    const pending = Promise.all([local.get("a1"), local.get("a2")]);
    privateClient.setToken(readToken);
    ok((await pending).every(result => !result.ok && result.error.kind === "aborted"), "changing sessions cancels pending batch lookups");
    equal(recorder.calls.length, afterWrite + 2, "a queued batch cannot send under a different credential");

    const bounded = createRecorder();
    const small = createClient({ url: http.baseUrl, apiKey: token, readCache: { maxEntries: 2, maxEntryBytes: 256 }, fetch: bounded.fetch }).db(db).collection(col);
    const literal = await small.getMany(["a1"], { select: ["title,category"] });
    ok(literal.ok, "a field containing a comma uses a query");
    const separate = await small.get("a1", { select: ["title", "category"] });
    ok(separate.ok && separate.data.data["category"] === "cdn", "a literal comma cannot populate a two-field document URL");
    const pair = await small.getMany(["a2", "a1"]);
    ok(pair.ok && JSON.stringify(pair.data).length > 256, "the group exceeds the entry limit");
    const sent = bounded.calls.length;
    const reordered = await small.getMany(["a1", "a2"]);
    ok(reordered.ok, "a complete batch can be reconstructed from unchanged documents");
    equal(reordered.data, [pair.data[1], pair.data[0]], "a cached group respects request order");
    equal(bounded.calls.length, sent, "reusing the group stays within a two-entry cache");
    ok((await small.get("a1", { cache: "reload" })).ok, "reload a member of the group");
    ok((await small.getMany(["a1", "a2"])).ok, "read the group after a member changed");
    equal(bounded.calls.length, sent + 2, "a replacement prevents mixing documents from different responses");
    const settings: { select: string[]; cache: "no-store" | "default" } = { select: ["title"], cache: "no-store" };
    const queued = Promise.all(ids.slice(0, 300).map(id => small.get(id, settings)));
    settings.select[0] = "category";
    settings.cache = "default";
    const [projected] = await queued;
    ok(projected?.ok && projected.data.data["title"] === "Updated Storage Engine", "queued lookups retain the requested fields");
    equal(bounded.last().method, "POST", "the queued lookup uses one query");
    assertNoStoreHeaders(bounded.last().headers, "queued lookups retain their cache mode");

    expectJson(
      await http.post(
        `/databases/${db}/collections`,
        {
          name: "comments",
          mode: "Schema",
          fields: [{ name: "article_id", type: "Text", required: true }],
          relations: [{ name: "article", localField: "article_id", targetCollection: col, targetField: "id" }],
        },
        { token },
      ),
      201,
      "POST comments collection",
    );
    expectJson(await http.post(`/databases/${db}/collections/comments/documents`, { id: "c1", article_id: "a2" }, { token }), 201, "seed c1");
    const aboutCdn = { op: "Relation", relationName: "article", relationFilter: { op: "Eq", field: "category", value: "cdn" } };
    const notAboutCdn = encodeURIComponent(JSON.stringify({ op: "Not", args: [aboutCdn] }));
    const relatedRead = await http.get(`/projects/${tenant.projectId}/databases/${db}/collections/comments/documents?where=${notAboutCdn}`, { token: readToken });
    equal(arr(expectJson(relatedRead, 200, "relation inside an expression")["items"], "related items").length, 1, "relation inside an expression matches the comment");
    assertCacheableHeaders(relatedRead.headers, [`col:${tenant.projectId}:${db}:comments`, colTag], "relation inside an expression");

    const nowSeconds = Math.floor(Date.now() / 1000);
    const projectDocPath = `/projects/${tenant.projectId}/databases/${db}/collections/${col}/documents/a1`;
    const projectListPath = `/projects/${tenant.projectId}/databases/${db}/collections/${col}/documents`;
    const edgeDocSig = signEdgeAuth(serverFeatures.edgeReadSigningKey, tenant.projectId, projectDocPath, nowSeconds);
    const edgeListSig = signEdgeAuth(serverFeatures.edgeReadSigningKey, tenant.projectId, projectListPath, nowSeconds);

    const [edgeDocRes, edgeListRes, notModToken, notModEdge] = await Promise.all([
      http.get(projectDocPath, { headers: { "x-ts-edge-auth": edgeDocSig } }),
      http.get(`${projectListPath}?limit=5`, { headers: { "x-ts-edge-auth": edgeListSig } }),
      http.get(projectDocPath, { token: readToken, headers: { "if-none-match": docEtag } }),
      http.get(projectDocPath, { headers: { "x-ts-edge-auth": edgeDocSig, "if-none-match": docEtag } }),
    ]);

    expectJson(edgeDocRes, 200, "X-TS-Edge-Auth GET doc");
    const edgeDocEtag = assertCacheableHeaders(edgeDocRes.headers, [dbTag, allDocsTag, docTag], "X-TS-Edge-Auth GET doc");
    equal(edgeDocEtag, docEtag, "X-TS-Edge-Auth and read-token ETags must match for identical payload");

    expectJson(edgeListRes, 200, "X-TS-Edge-Auth GET list");
    assertCacheableHeaders(edgeListRes.headers, [dbTag, colTag], "X-TS-Edge-Auth GET list");

    expectStatus(notModToken, 304, "If-None-Match with read token");
    equal(notModToken.text, "", "304 read-token body must be empty");
    equal(notModToken.headers.get("etag"), docEtag, "304 read-token preserves ETag");

    expectStatus(notModEdge, 304, "If-None-Match with X-TS-Edge-Auth");
    equal(notModEdge.text, "", "304 edge-auth body must be empty");
    equal(notModEdge.headers.get("etag"), docEtag, "304 edge-auth preserves ETag");

    const [bookmarkTokenRes, bookmarkEdgeRes] = await Promise.all([
      http.get(projectDocPath, { token: readToken, headers: { "x-terrascale-bookmark": writeBookmark } }),
      http.get(projectDocPath, { headers: { "x-ts-edge-auth": edgeDocSig, "x-terrascale-bookmark": writeBookmark } }),
    ]);
    expectJson(bookmarkTokenRes, 200, "bookmark read-token GET");
    assertNoStoreHeaders(bookmarkTokenRes.headers, "bookmark read-token GET");
    expectJson(bookmarkEdgeRes, 200, "bookmark edge-auth GET");
    assertNoStoreHeaders(bookmarkEdgeRes.headers, "bookmark edge-auth GET");

    const tokenParts = readToken.split(".");
    const forgedToken = `v0.${tokenParts[1] ?? "e30"}.${"A".repeat(43)}`;
    const wrongKeyEdgeSig = signEdgeAuth("wrong_edge_signing_key", tenant.projectId, projectDocPath, nowSeconds);
    const expiredEdgeSig = signEdgeAuth(serverFeatures.edgeReadSigningKey, tenant.projectId, projectDocPath, nowSeconds - 600);
    const crossProjectPath = `/projects/${otherProjectId}/databases/${db}/collections/${col}/documents/a1`;

    const [invalidEdgeRes, expiredEdgeRes, forgedTokenRes, crossProjectRes] = await Promise.all([
      http.get(projectDocPath, { headers: { "x-ts-edge-auth": wrongKeyEdgeSig } }),
      http.get(projectDocPath, { headers: { "x-ts-edge-auth": expiredEdgeSig } }),
      http.get(projectDocPath, { token: forgedToken }),
      http.get(crossProjectPath, { token: readToken }),
    ]);

    expectStatus(invalidEdgeRes, 401, "invalid X-TS-Edge-Auth");
    assertNoStoreHeaders(invalidEdgeRes.headers, "invalid X-TS-Edge-Auth");

    expectStatus(expiredEdgeRes, 401, "expired X-TS-Edge-Auth");
    assertNoStoreHeaders(expiredEdgeRes.headers, "expired X-TS-Edge-Auth");

    expectStatus(forgedTokenRes, 401, "forged v0. read token");
    assertNoStoreHeaders(forgedTokenRes.headers, "forged v0. read token");

    const crossProjectBody = expectJson(crossProjectRes, 403, "cross-project v0. read token");
    equal(crossProjectBody["code"], "project_mismatch", "cross-project read token error code");
    assertNoStoreHeaders(crossProjectRes.headers, "cross-project v0. read token");
  });

  await step("document write triggers Cloudflare tag purge and live SSE stream sets anti-buffering headers and flushes write", async () => {
    ok(tenant !== undefined, "tenant from previous step");
    const token = tenant.key;
    const expectedPurgePath = `/zones/${serverFeatures.cloudflareZoneId}/purge_cache`;
    const expectedPurgeAuth = `Bearer ${serverFeatures.cloudflarePurgeToken}`;
    const expectedColTag = `col:${tenant.projectId}:${db}:${col}`;
    const expectedDocTag = `doc:${tenant.projectId}:${db}:${col}:a1`;

    ctx.purgeCapture.clear();
    const stream = await SseStream.open(http.baseUrl, `/databases/${db}/live`, {
      token,
      json: { queries: { articles: { collection: col } } },
    });
    try {
      equal(stream.headers.get("cache-control"), "no-cache, no-store, no-transform", "live SSE cache-control");
      equal(stream.headers.get("x-accel-buffering"), "no", "live SSE X-Accel-Buffering");
      await nextFrame(stream, "cdn live initial");

      const updatedTitle = "Cloudflare Edge Read CDN Live Flushed";
      expectJson(
        await http.send("PATCH", `/databases/${db}/collections/${col}/documents/a1`, {
          token,
          json: { title: updatedTitle },
        }),
        200,
        "PATCH a1 for purge + SSE",
      );

      await Promise.all([
        stream.next("live write flush", (event) => event.event === "live" && event.data.includes(updatedTitle), 3_000),
        ctx.purgeCapture.waitForTags(expectedPurgePath, expectedPurgeAuth, [expectedColTag, expectedDocTag], 3_000),
      ]);
    } finally {
      stream.close();
    }
  });

}
