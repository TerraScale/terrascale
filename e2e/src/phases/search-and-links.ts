import { createClient } from "../../../sdk/ts/dist/index.js";
import { arr, equal, obj, ok } from "../assert.ts";
import { expectJson, expectStatus, type HttpClient } from "../http.ts";

const items = (body: Record<string, unknown>): Record<string, unknown>[] => arr(body["items"], "items").map((item) => obj(item, "item"));

export async function checkSearchOptions(http: HttpClient, token: string, databases: string): Promise<void> {
  expectStatus(await http.post(databases, { name: "searchdb" }, { token }), 201, "create the search database");
  const base = `${databases}/searchdb`;
  const fields = [{ name: "text", type: "Text", searchable: true }, { name: "kind", type: "Text" }, { name: "emb", type: "Json" }];
  expectStatus(await http.post(`${base}/collections`, { name: "notes", mode: "Hybrid", fields }, { token }), 201, "create the search collection");
  const documents: Record<string, object> = {
    a: { text: "alfa", kind: "x", emb: [1, 0] },
    b: { text: "delta", kind: "y", emb: [0, 1] },
    both: { text: "alfa and delta inside a much longer sentence about other things", kind: "x", emb: [0.7, 0.7] },
    one: { text: "Avaliação final", kind: "x" },
    many: { text: "Avaliações jurídicas dos animais", kind: "y" },
    en: { text: "the category was running", kind: "y" },
  };
  expectStatus(await http.post(`${base}/transactions`, { returnDocuments: false, operations: Object.entries(documents).map(([id, data]) => ({ op: "Create", collection: "notes", id, data })) }, { token }), 200, "write the search documents");
  const path = `${base}/collections/notes/search`;
  const find = async (body: object): Promise<Record<string, unknown>> => expectJson(await http.post(path, body, { token }), 200, `search ${JSON.stringify(body)}`);
  const ids = async (body: object): Promise<unknown[]> => items(await find({ idsOnly: true, ...body })).map((item) => item["id"]);

  const plain = items(await find({ query: "alfa delta", select: ["kind"] }));
  equal(plain.map((item) => [item["id"], item["data"], "score" in item]), [["both", { kind: "x" }, false]], "every word by default, selected fields, no score");
  const any = items(await find({ query: "alfa delta", match: "any", select: ["kind"] }));
  equal(any.map((item) => item["id"]), ["both", "a", "b"], "documents with more of the words come first");
  equal(any.map((item) => Math.floor(Number(item["score"]))), [2, 1, 1], "the whole part of a score counts the matched words");
  const hits = await find({ query: "alfa delta", match: "any", idsOnly: true, where: { kind: "x" }, limit: 1000 });
  equal(items(hits).map((item) => Object.keys(item)), [["id", "score"], ["id", "score"]], "ids only answers hold nothing else");
  equal([hits["total"], hits["limit"]], [2, 1000], "ids only pages may hold 1000 hits");
  equal(await ids({ query: "alfa delta", match: "any", limit: 1, offset: 1 }), ["a"], "offset pages ranked hits");
  equal((await find({ query: "alfa delta", match: "any", idsOnly: true, limit: 1, offset: 9 }))["total"], 3, "total after the last page");
  equal(await ids({ query: "avaliacoes" }), ["many"], "without a language only prefixes match");
  for (const query of ["avaliacoes", "avaliação"]) {
    equal((await ids({ query, languages: ["pt"] })).sort(), ["many", "one"], `${query} finds singular and plural`);
  }
  equal(await ids({ query: "jurídico animal", languages: ["pt", "en"] }), ["many"], "gender and plural of every word");
  equal(await ids({ query: "categories runs", languages: ["en"] }), ["en"], "english forms");
  equal(await ids({ query: "sentence", vector: { field: "emb", vector: [0, 1] }, where: { kind: "x" } }), ["both", "a"], "one ranking from text and vector with one filter");
  const viaGet = expectJson(await http.get(`${path}?q=alfa%20delta&match=any&idsOnly=true&languages=pt,en`, { token }), 200, "search with a query string");
  equal(items(viaGet).map((item) => item["id"]), ["both", "a", "b"], "the query string takes the same options");
  for (const [body, label] of [
    [{ query: "a", limit: 201 }, "documents above 200"],
    [{ query: "a", idsOnly: true, limit: 1001 }, "ids above 1000"],
    [{ query: "a", idsOnly: true, select: ["kind"] }, "ids with select"],
    [{ query: "a", match: "some" }, "unknown match"],
    [{ query: "a", vector: { field: "text", vector: [1] } }, "vector on a text field"],
  ] as const) {
    equal(expectJson(await http.post(path, body, { token }), 400, label)["code"], "validation_error", label);
  }
  expectStatus(await http.post(`${base}/collections/notes/vector-search`, { field: "emb", vector: [1, 0], limit: 1000 }, { token }), 200, "vector search accepts 1000");

  const notes = createClient({ url: http.baseUrl, apiKey: token }).db("searchdb").collection("notes");
  const typed = await notes.searchIds("alfa delta", { match: "any", languages: ["pt"], where: { kind: "x" } });
  ok(typed.ok && typed.data.items.map((item) => item.id).join() === "both,a", "searchIds in the SDK");
  const joined = await notes.search("alfa", { vector: { field: "emb", vector: [0, 1] }, limit: 2 });
  ok(joined.ok && joined.data.items.every((item) => (item.score ?? 0) > 0), "search with a vector in the SDK");
}

export async function checkBrowserAccess(http: HttpClient, token: string, databases: string): Promise<void> {
  const origin = "https://shop.example";
  const base = `${databases}/searchdb`;
  const call = async (method: string, path: string, headers: Record<string, string> = {}, body?: object): Promise<Response> =>
    fetch(`${http.baseUrl}${path}`, { method, headers: { origin, ...headers }, redirect: "manual", ...(body === undefined ? {} : { body: JSON.stringify(body) }) });
  const allowed = (res: Response): unknown[] => [res.status, res.headers.get("access-control-allow-origin"), res.headers.get("access-control-allow-credentials")];
  const ask = { "access-control-request-method": "POST", "access-control-request-headers": "authorization,content-type,idempotency-key" };
  const signed = { authorization: `Bearer ${token}`, "content-type": "application/json" };
  for (const path of [`${base}/collections/notes/documents`, `${base}/queues/web/send`, `${base}/channels/ticket`, "/projects/p1/databases/d1/transactions"]) {
    const preflight = await call("OPTIONS", path, ask);
    equal(allowed(preflight), [204, "*", null], `a page of another site may ask for ${path}`);
    equal(preflight.headers.get("access-control-allow-headers")?.toLowerCase(), "authorization,content-type,idempotency-key", "its headers");
  }
  const sent = await call("POST", `${base}/queues/web/send`, signed, { body: { from: "page" } });
  equal(allowed(sent), [200, "*", null], "send a queue message from a page");
  ok(sent.headers.get("access-control-expose-headers")?.includes("Retry-After") === true, "a page can read how long to wait");
  equal(allowed(await call("GET", `${base}/collections/notes/documents/a`, signed)), [200, "*", null], "read from a page");
  equal(allowed(await call("GET", `${base}/collections/notes/documents/a`)), [401, "*", null], "a page can read the refusal without a token");
  equal(allowed(await call("GET", `${base}/collections/notes/documents/missing`, signed)), [404, "*", null], "a page can read a not found answer");
  for (const path of ["/auth/login", "/app", databases, `${base}/backups`, "/projects/p1/user-pools", "/projects/p1/auth/features", "/projects/p1/databases/d1/backups/b1/download", "/projects"]) {
    const closed = await call("OPTIONS", path, ask);
    equal(closed.headers.get("access-control-allow-origin"), null, `${path} stays closed for other sites`);
  }
}

export async function checkFileLinks(http: HttpClient, token: string): Promise<void> {
  const files = createClient({ url: http.baseUrl, apiKey: token }).files();
  const created = await files.createBucket("linked");
  ok(created.ok, "create the bucket");
  const bucket = files.bucket("linked");
  const origin = "https://app.example";
  const upload = await bucket.uploadLink("in/ação 1.txt", { contentType: "text/plain", maxBytes: 5, createOnly: true, expiresIn: 60 });
  ok(upload.ok && upload.data.method === "PUT" && upload.data.headers["Content-Type"] === "text/plain", "upload link");
  const put = (url: string, body: string, type = "text/plain"): Promise<Response> => fetch(url, { method: "PUT", body, headers: { "content-type": type, origin } });
  const preflight = await fetch(upload.data.url, { method: "OPTIONS", headers: { origin, "access-control-request-method": "PUT", "access-control-request-headers": "content-type" } });
  equal([preflight.status, preflight.headers.get("access-control-allow-origin")], [204, "*"], "a browser may use the link from any page");
  equal((await put(upload.data.url, "hello", "text/html")).status, 400, "another content type");
  equal((await put(upload.data.url, "hello!")).status, 413, "a larger body");
  const chunked = await fetch(upload.data.url, { method: "PUT", headers: { "content-type": "text/plain" }, body: new Blob(["hel", "lo!"]).stream(), duplex: "half" } as RequestInit);
  equal(chunked.status, 413, "a larger body without a length");
  equal((await fetch(upload.data.url)).status, 401, "an upload link does not download");
  equal((await put(upload.data.url.replace("linked", "others"), "hello")).status, 401, "another bucket");
  equal((await put(upload.data.url.replace("%201.txt", "%202.txt"), "hello")).status, 401, "another key");
  equal((await put(`${upload.data.url.slice(0, -2)}AA`, "hello")).status, 401, "a changed signature");
  const stored = await put(upload.data.url, "hello");
  equal([stored.status, stored.headers.get("access-control-allow-origin")], [200, "*"], "the upload");
  equal((await put(upload.data.url, "hello")).status, 412, "create only");
  const download = await bucket.downloadLink("in/ação 1.txt", { expiresIn: 1 });
  ok(download.ok, "download link");
  const read = await fetch(download.data.url, { headers: { origin } });
  equal([read.status, await read.text(), read.headers.get("access-control-allow-origin"), read.headers.get("cache-control")], [200, "hello", "*", "no-store"], "the download");
  const odd = `${"+&'<".repeat(127)}.t`;
  const oddLink = await bucket.uploadLink(odd, { contentType: "text/plain" });
  ok(oddLink.ok && (await put(oddLink.data.url, "odd")).status === 200, "a link for a long key with escaped characters");
  equal((await fetch(download.data.url, { method: "DELETE" })).status, 401, "a download link deletes nothing");
  const base = `/buckets/linked`;
  for (const body of [{ method: "DELETE", key: "a" }, { method: "GET", key: "a", expiresIn: 3601 }, { method: "GET", key: "a", maxBytes: 1 }, { method: "PUT", key: "../a" }]) {
    expectStatus(await http.post(`${base}/links`, body, { token }), 400, `refuse ${JSON.stringify(body)}`);
  }

  const etag = read.headers.get("etag") ?? "";
  const copied = await bucket.copy("in/ação 1.txt", "out/copy.txt", { ifMatch: etag, ifNoneMatch: "*" });
  ok(copied.ok && copied.data.contentType === "text/plain" && `"${copied.data.sha256}"` === etag, "copy keeps bytes and content type");
  const refused = await Promise.all([
    bucket.copy("in/ação 1.txt", "out/other.txt", { ifMatch: '"old"' }),
    bucket.copy("in/ação 1.txt", "out/copy.txt", { ifNoneMatch: "*" }),
    bucket.copy("in/ação 1.txt", "out/copy.txt", { targetIfMatch: '"old"' }),
    bucket.copy("missing", "out/other.txt"),
  ]);
  equal(refused.map((result) => (result.ok ? 200 : result.error.status)), [412, 412, 412, 404], "copy conditions");
  ok((await bucket.put("in/ação 1.txt", "changed", { ifMatch: etag })).ok, "replace the version that was read");
  const copy = await bucket.get("out/copy.txt", { ifMatch: etag });
  ok(copy.ok, "read with the current ETag");
  const text = await copy.data.text();
  ok(text.ok && text.data === "hello", "the copy keeps its own bytes");
  const stale = await Promise.all([bucket.get("in/ação 1.txt", { ifMatch: etag }), bucket.head("in/ação 1.txt", { ifMatch: etag })]);
  equal(stale.map((result) => (result.ok ? 200 : result.error.status)), [412, 412], "GET and HEAD refuse an old ETag");
  await new Promise((resolve) => setTimeout(resolve, Math.max(0, Date.parse(download.data.expiresAt) - Date.now()) + 50));
  const expired = await fetch(download.data.url);
  equal([expired.status, (await expired.json() as { code: string }).code], [401, "link_expired"], "an old link");
}
