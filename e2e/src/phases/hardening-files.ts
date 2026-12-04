import { createHash } from "node:crypto";
import { arr, equal, obj, ok, str } from "../assert.ts";
import { expectJson, expectStatus, type HttpClient, type HttpResponse } from "../http.ts";
import type { Step } from "../runner.ts";
import { serverLimits } from "../server.ts";
import { createProject, expectError, freshUser, sendOversized, type FreshUser } from "./support.ts";

const pngBytes = Buffer.from(
  "89504e470d0a1a0a0000000d49484452000000010000000108060000001f15c4890000000d49444154789c6360000002000154a24f5d0000000049454e44ae426082",
  "hex",
);

const svgBytes = Buffer.from('<svg xmlns="http://www.w3.org/2000/svg"><script>alert(1)</script></svg>', "utf8");

const text = "0123456789abcdefghijklmnopqrstuvwxyz";

const sha256 = (bytes: Buffer): string => createHash("sha256").update(bytes).digest("hex");

const keysOf = (res: HttpResponse, label: string): string[] =>
  arr(expectJson(res, 200, label)["items"], `${label}.items`).map((item, i) => str(obj(item, `${label}[${i}]`)["key"], `${label}[${i}].key`)).sort();

export async function filesHttpSteps(http: HttpClient, step: Step): Promise<void> {
  let user: FreshUser | undefined;
  let bucket = "";
  const token = (): string => {
    ok(user !== undefined, "files user bootstrap did not complete");
    return user.token;
  };
  const object = (key: string): string => `${bucket}/objects/${key}`;
  let etag = "";

  await step("files: PUT returns ETag/Last-Modified validators and HEAD mirrors them without a body", async () => {
    user = await freshUser(http, "files-http");
    const projectId = await createProject(http, user.token, "files_http");
    expectJson(await http.post(`/projects/${projectId}/buckets`, { name: "media" }, { token: token() }), 201, "POST media bucket");
    bucket = `/projects/${projectId}/buckets/media`;
    const bytes = Buffer.from(text, "utf8");
    const put = await http.send("PUT", object("docs/alpha.txt"), { token: token(), body: bytes, contentType: "text/plain" });
    const info = expectJson(put, 200, "PUT docs/alpha.txt");
    equal(info["sha256"], sha256(bytes), "PUT sha256");
    etag = str(put.headers.get("etag"), "PUT ETag");
    equal(etag, `"${sha256(bytes)}"`, "ETag is the quoted sha256");
    const head = await http.send("HEAD", object("docs/alpha.txt"), { token: token() });
    expectStatus(head, 200, "HEAD docs/alpha.txt");
    equal(head.headers.get("etag"), etag, "HEAD ETag");
    equal(head.headers.get("content-length"), String(bytes.length), "HEAD Content-Length");
    const lastModified = str(head.headers.get("last-modified"), "HEAD Last-Modified");
    ok(!Number.isNaN(Date.parse(lastModified)) && lastModified.endsWith("GMT"), `Last-Modified must be an RFC 1123 date, got ${lastModified}`);
    equal(head.headers.get("x-terrascale-sha256"), sha256(bytes), "HEAD X-TerraScale-Sha256");
    equal(head.text, "", "HEAD must not return a body");
    expectStatus(await http.send("HEAD", object("docs/missing.txt"), { token: token() }), 404, "HEAD missing object");
  });

  await step("files: GET with If-None-Match returns 304 Not Modified, a different tag returns 200", async () => {
    const cached = await http.get(object("docs/alpha.txt"), { token: token(), headers: { "if-none-match": etag } });
    expectStatus(cached, 304, "GET If-None-Match current");
    equal(cached.text, "", "304 has no body");
    equal(cached.headers.get("etag"), etag, "304 ETag");
    expectStatus(await http.get(object("docs/alpha.txt"), { token: token(), headers: { "if-none-match": `W/${etag}` } }), 304, "GET If-None-Match weak");
    const fresh = await http.get(object("docs/alpha.txt"), { token: token(), headers: { "if-none-match": '"0000"' } });
    expectStatus(fresh, 200, "GET If-None-Match stale");
    equal(fresh.text, text, "body for a stale tag");
  });

  await step("files: GET with Range bytes=0-9 returns 206 Partial Content with Content-Range", async () => {
    const partial = await http.get(object("docs/alpha.txt"), { token: token(), headers: { range: "bytes=0-9" } });
    expectStatus(partial, 206, "GET Range 0-9");
    equal(partial.text, text.slice(0, 10), "partial body");
    equal(partial.headers.get("content-range"), `bytes 0-9/${text.length}`, "Content-Range");
    equal(partial.headers.get("accept-ranges"), "bytes", "Accept-Ranges");
    const tail = await http.get(object("docs/alpha.txt"), { token: token(), headers: { range: "bytes=-6" } });
    expectStatus(tail, 206, "GET suffix range");
    equal(tail.text, text.slice(-6), "suffix range body");
    const unsatisfiable = await http.get(object("docs/alpha.txt"), { token: token(), headers: { range: "bytes=500-600" } });
    expectStatus(unsatisfiable, 416, "GET unsatisfiable range");
  });

  await step("files: PUT with If-None-Match: * returns 412 precondition_failed on an existing key and creates new keys", async () => {
    const blocked = await http.send("PUT", object("docs/alpha.txt"), { token: token(), body: "overwrite", contentType: "text/plain", headers: { "if-none-match": "*" } });
    expectError(blocked, 412, "precondition_failed", "PUT If-None-Match * existing");
    equal((await http.get(object("docs/alpha.txt"), { token: token() })).text, text, "object unchanged after 412");
    const created = await http.send("PUT", object("docs/beta.txt"), { token: token(), body: "beta", contentType: "text/plain", headers: { "if-none-match": "*" } });
    equal(expectJson(created, 200, "PUT If-None-Match * new key")["key"], "docs/beta.txt", "created key");
  });

  await step("files: ?disposition=inline serves PNG inline but keeps SVG as a sandboxed attachment", async () => {
    expectJson(await http.send("PUT", object("img/pixel.png"), { token: token(), body: pngBytes, contentType: "image/png" }), 200, "PUT pixel.png");
    expectJson(await http.send("PUT", object("img/logo.svg"), { token: token(), body: svgBytes, contentType: "image/svg+xml" }), 200, "PUT logo.svg");
    const inlinePng = await http.get(`${object("img/pixel.png")}?disposition=inline`, { token: token() });
    expectStatus(inlinePng, 200, "GET pixel.png inline");
    equal(inlinePng.headers.get("content-disposition"), 'inline; filename="pixel.png"', "PNG inline disposition");
    equal(inlinePng.headers.get("x-content-type-options"), "nosniff", "PNG nosniff");
    const defaultPng = await http.get(object("img/pixel.png"), { token: token() });
    equal(defaultPng.headers.get("content-disposition"), 'attachment; filename="pixel.png"', "PNG default disposition");
    const svg = await http.get(`${object("img/logo.svg")}?disposition=inline`, { token: token() });
    expectStatus(svg, 200, "GET logo.svg inline");
    equal(svg.headers.get("content-disposition"), 'attachment; filename="logo.svg"', "SVG stays attachment");
    equal(svg.headers.get("content-security-policy"), "sandbox", "SVG sandbox CSP");
  });

  await step("files: prefix listing is case-sensitive and backslash keys are rejected", async () => {
    expectJson(await http.send("PUT", object("Reports/q1.txt"), { token: token(), body: "upper", contentType: "text/plain" }), 200, "PUT Reports/q1.txt");
    expectJson(await http.send("PUT", object("reports/q1.txt"), { token: token(), body: "lower", contentType: "text/plain" }), 200, "PUT reports/q1.txt");
    equal(keysOf(await http.get(`${bucket}/objects?prefix=${encodeURIComponent("Reports/")}`, { token: token() }), "prefix Reports/"), ["Reports/q1.txt"], "Reports/ listing");
    equal(keysOf(await http.get(`${bucket}/objects?prefix=${encodeURIComponent("reports/")}`, { token: token() }), "prefix reports/"), ["reports/q1.txt"], "reports/ listing");
    equal((await http.get(object("Reports/q1.txt"), { token: token() })).text, "upper", "Reports/q1.txt body");
    equal((await http.get(object("reports/q1.txt"), { token: token() })).text, "lower", "reports/q1.txt body");
    expectError(await http.raw("PUT", `${bucket}/objects/reports%5Cq1.txt`, token(), "alias"), 400, "invalid_key", "PUT backslash key");
    expectError(await http.raw("PUT", `${bucket}/objects/docs%5C..%5Calpha.txt`, token(), "alias"), 400, "invalid_key", "PUT backslash traversal key");
    equal(keysOf(await http.get(`${bucket}/objects?prefix=reports`, { token: token() }), "prefix reports"), ["reports/q1.txt"], "no backslash alias stored");
  });

  await step("files: uploads bypass the 2 MiB JSON cap and hit the per-object limit instead (413 object_too_large)", async () => {
    const big = Buffer.alloc(2 * 1024 * 1024 + 4096, 7);
    const res = await sendOversized(http.baseUrl, "PUT", object("big/blob.bin"), { authorization: `Bearer ${token()}`, "content-type": "application/octet-stream" }, big);
    expectError(res, 413, "object_too_large", `PUT 2 MiB+ object with TS_MAX_OBJECT_BYTES=${serverLimits.maxObjectBytes}`);
    const fits = Buffer.alloc(serverLimits.maxObjectBytes - 1024, 9);
    equal(expectJson(await http.send("PUT", object("big/fits.bin"), { token: token(), body: fits }), 200, "PUT object under the limit")["sizeBytes"], fits.length, "fits sizeBytes");
  });

  await step("files: DELETE /buckets/{b} removes the bucket and all of its objects", async () => {
    const before = keysOf(await http.get(`${bucket}/objects`, { token: token() }), "objects before bucket delete");
    ok(before.length >= 6, `bucket must hold objects before delete, got ${before.length}`);
    equal(expectJson(await http.delete(bucket, { token: token() }), 200, "DELETE bucket"), { id: "media", deleted: true }, "bucket delete body");
    expectError(await http.get(`${bucket}/objects`, { token: token() }), 404, "bucket_not_found", "list objects after bucket delete");
    expectStatus(await http.get(object("docs/alpha.txt"), { token: token() }), 404, "GET object after bucket delete");
    expectError(await http.delete(bucket, { token: token() }), 404, "bucket_not_found", "DELETE bucket again");
    const projectPath = bucket.slice(0, bucket.lastIndexOf("/buckets/"));
    expectJson(await http.post(`${projectPath}/buckets`, { name: "media" }, { token: token() }), 201, "recreate media bucket");
    equal(keysOf(await http.get(`${bucket}/objects`, { token: token() }), "objects after recreate"), [], "recreated bucket is empty");
    expectStatus(await http.get(object("docs/alpha.txt"), { token: token() }), 404, "old object never resurrects");
  });
}

export async function limitsHeadersSteps(http: HttpClient, step: Step): Promise<void> {
  await step("limits: >2 MiB JSON body returns 413 payload_too_large and >256 KiB /billing/webhook returns 413", async () => {
    const user = await freshUser(http, "limits");
    const json = (token: string | undefined, extra: Readonly<Record<string, string>> = {}): Record<string, string> => ({
      "content-type": "application/json",
      ...(token === undefined ? {} : { authorization: `Bearer ${token}` }),
      ...extra,
    });
    const huge = Buffer.from(JSON.stringify({ name: "x".repeat(2 * 1024 * 1024 + 10) }), "utf8");
    expectError(await sendOversized(http.baseUrl, "POST", "/projects", json(user.token), huge), 413, "payload_too_large", "POST /projects 2 MiB+");
    const projectId = await createProject(http, user.token, "limits_proj");
    expectJson(await http.post(`/projects/${projectId}/databases`, { name: "limitsdb" }, { token: user.token }), 201, "POST limitsdb");
    const db = `/projects/${projectId}/databases/limitsdb`;
    expectJson(await http.post(`${db}/collections`, { name: "blobs", mode: "Schemaless" }, { token: user.token }), 201, "POST blobs collection");
    const bigDoc = Buffer.from(JSON.stringify({ id: "big", payload: "y".repeat(2 * 1024 * 1024 + 10) }), "utf8");
    expectError(await sendOversized(http.baseUrl, "POST", `${db}/collections/blobs/documents`, json(user.token), bigDoc), 413, "payload_too_large", "POST document 2 MiB+");
    expectJson(await http.post(`${db}/collections/blobs/documents`, { id: "ok", payload: "y".repeat(1024 * 1024) }, { token: user.token }), 201, "POST 1 MiB document");
    const webhook = Buffer.from(JSON.stringify({ id: "evt_big", type: "noop", data: "z".repeat(300 * 1024) }), "utf8");
    expectError(await sendOversized(http.baseUrl, "POST", "/billing/webhook", json(undefined, { "stripe-signature": "t=1,v1=00" }), webhook), 413, "payload_too_large", "POST /billing/webhook 300 KiB");
    const login = Buffer.from(JSON.stringify({ email: "a@b.c", password: "p".repeat(40 * 1024) }), "utf8");
    expectError(await sendOversized(http.baseUrl, "POST", "/auth/login", json(undefined, { "x-forwarded-for": user.address }), login), 413, "payload_too_large", "POST /auth/login 40 KiB");
  });

  await step("headers: nosniff, X-Frame-Options DENY and Cache-Control no-store on auth, keys and readiness responses", async () => {
    const user = await freshUser(http, "headers");
    const projectId = await createProject(http, user.token, "headers_proj");
    const loginRes = await http.post("/auth/login", { email: user.email, password: user.password }, { headers: { "x-forwarded-for": user.address } });
    expectStatus(loginRes, 200, "POST /auth/login");
    const meRes = await http.get("/auth/me", { token: user.token });
    expectStatus(meRes, 200, "GET /auth/me");
    const keysRes = await http.get(`/projects/${projectId}/keys`, { token: user.token });
    expectStatus(keysRes, 200, "GET /projects/{id}/keys");
    const readyRes = await http.get("/ready");
    expectStatus(readyRes, 200, "GET /ready");
    const all: ReadonlyArray<readonly [string, HttpResponse]> = [["/auth/login", loginRes], ["/auth/me", meRes], ["/projects/{id}/keys", keysRes], ["/ready", readyRes]];
    for (const [label, res] of all) {
      equal(res.headers.get("x-content-type-options"), "nosniff", `${label} X-Content-Type-Options`);
      equal(res.headers.get("cache-control"), "no-store", `${label} Cache-Control`);
      ok((res.headers.get("x-request-id") ?? "").length > 0, `${label} X-Request-ID`);
    }
    for (const [label, res] of [["/auth/login", loginRes], ["/auth/me", meRes]] as const) {
      equal(res.headers.get("x-frame-options"), "DENY", `${label} X-Frame-Options`);
      ok((res.headers.get("content-security-policy") ?? "").includes("frame-ancestors 'none'"), `${label} CSP frame-ancestors`);
      equal(res.headers.get("referrer-policy"), "no-referrer", `${label} Referrer-Policy`);
    }
    const html = await http.get("/login");
    expectStatus(html, 200, "GET /login");
    equal(html.headers.get("x-frame-options"), "DENY", "HTML login X-Frame-Options");
    const denied = await http.get(`/projects/${projectId}/keys`);
    expectStatus(denied, 401, "anonymous keys listing");
    equal(denied.headers.get("x-content-type-options"), "nosniff", "401 nosniff");
  });
}
