import { createHash } from "node:crypto";
import fs from "node:fs";
import path from "node:path";
import { arr, equal, isObject, ok } from "../assert.ts";
import type { Context } from "../context.ts";
import { expectJson, expectStatus } from "../http.ts";
import type { Step } from "../runner.ts";
import { serverLimits } from "../server.ts";

const payload = "Hello from the TerraScale journey suite!\nSecond line with unicode: café ✓\n";

export async function filesPhase(ctx: Context, step: Step): Promise<void> {
  const { http } = ctx;
  let token = "";
  let bucketPath = "";
  const objectPath = (): string => `${bucketPath}/objects/docs/hello.txt`;
  const bytes = Buffer.from(payload, "utf8");

  await step("bootstrap project A and API key", async () => {
    const key = await ctx.ensureApiKey();
    const { a } = await ctx.ensureProjects();
    token = key.secret;
    bucketPath = `/projects/${a.id}/buckets/uploads`;
  });

  await step("POST /projects/{projectA}/buckets creates uploads (201)", async () => {
    const { a } = await ctx.ensureProjects();
    const body = expectJson(await http.post(`/projects/${a.id}/buckets`, { name: "uploads" }, { token }), 201, "POST buckets");
    equal(body["name"], "uploads", "bucket.name");
    equal(body["projectId"], a.id, "bucket.projectId");
  });

  await step("PUT object docs/hello.txt stores bytes with size and sha256", async () => {
    const res = await http.send("PUT", objectPath(), { token, body: bytes, contentType: "text/plain" });
    const info = expectJson(res, 200, "PUT docs/hello.txt");
    equal(info["key"], "docs/hello.txt", "object.key");
    equal(info["sizeBytes"], bytes.byteLength, "object.sizeBytes");
    equal(String(info["sha256"]).toLowerCase(), createHash("sha256").update(bytes).digest("hex"), "object.sha256");
    ok(String(info["contentType"]).startsWith("text/plain"), `object.contentType was ${String(info["contentType"])}`);
  });

  await step("GET object returns the exact body", async () => {
    const res = await http.get(objectPath(), { token });
    expectStatus(res, 200, "GET docs/hello.txt");
    equal(res.text, payload, "object body");
    ok((res.headers.get("content-type") ?? "").startsWith("text/plain"), "GET object content-type must be text/plain");
  });

  await step("GET object is served as a sandboxed nosniff attachment", async () => {
    const res = await http.get(objectPath(), { token });
    expectStatus(res, 200, "GET docs/hello.txt headers");
    equal(res.headers.get("x-content-type-options"), "nosniff", "X-Content-Type-Options");
    equal(res.headers.get("content-security-policy"), "sandbox", "Content-Security-Policy");
    equal(res.headers.get("content-disposition"), 'attachment; filename="hello.txt"', "Content-Disposition");
  });

  await step("object filenames in Content-Disposition are strictly sanitized", async () => {
    const hostileKey = `docs/${encodeURIComponent('evil"; filename=x.html\u00e9.txt')}`;
    expectJson(await http.send("PUT", `${bucketPath}/objects/${hostileKey}`, { token, body: "x", contentType: "text/plain" }), 200, "PUT hostile key");
    const res = await http.get(`${bucketPath}/objects/${hostileKey}`, { token });
    expectStatus(res, 200, "GET hostile key");
    const disposition = res.headers.get("content-disposition") ?? "";
    ok(/^attachment; filename="[A-Za-z0-9._-]+"$/.test(disposition), `Content-Disposition must be sanitized, got ${disposition}`);
    expectStatus(await http.delete(`${bucketPath}/objects/${hostileKey}`, { token }), 200, "DELETE hostile key");
  });

  await step("malformed Content-Type on upload is normalized and the download never 500s", async () => {
    for (const [index, contentType] of ["this is not a media type", 'text/plain; charset="unterminated', "*/*", "text/"].entries()) {
      const objectKey = `${bucketPath}/objects/malformed/ct-${index}.bin`;
      const body = Buffer.from(`malformed content type ${index}`, "utf8");
      const put = expectJson(await http.send("PUT", objectKey, { token, body, contentType }), 200, `PUT malformed content-type ${index}`);
      equal(put["contentType"], "application/octet-stream", `normalized contentType ${index}`);
      const res = await http.get(objectKey, { token });
      expectStatus(res, 200, `GET malformed content-type ${index}`);
      equal(res.text, body.toString("utf8"), `malformed content-type body ${index}`);
      equal(res.headers.get("content-type"), "application/octet-stream", `served content-type ${index}`);
      expectStatus(await http.delete(objectKey, { token }), 200, `DELETE malformed content-type ${index}`);
    }
  });

  await step(`PUT larger than TS_MAX_OBJECT_BYTES (${serverLimits.maxObjectBytes}) returns 413 and stores nothing`, async () => {
    const big = new Uint8Array(serverLimits.maxObjectBytes + 1);
    const res = await http.send("PUT", `${bucketPath}/objects/too/big.bin`, { token, body: big });
    equal(expectJson(res, 413, "PUT oversized object")["code"], "object_too_large", "oversized code");
    expectStatus(await http.get(`${bucketPath}/objects/too/big.bin`, { token }), 404, "GET oversized object after 413");
    const leftovers = fs
      .readdirSync(ctx.dataDir, { recursive: true, encoding: "utf8" })
      .filter((entry) => path.basename(entry).startsWith("big.bin"));
    equal(leftovers, [], "oversized upload temp files");
  });

  await step("GET objects lists docs/hello.txt", async () => {
    const body = expectJson(await http.get(`${bucketPath}/objects`, { token }), 200, "GET objects");
    const items = arr(body["items"], "objects.items");
    ok(items.some((item) => isObject(item) && item["key"] === "docs/hello.txt"), "listing must include docs/hello.txt");
  });

  await step("path traversal keys are rejected and nothing escapes the bucket", async () => {
    const encoded = await http.raw("PUT", `${bucketPath}/objects/%2e%2e%5cescape.txt`, token, "escape attempt");
    equal(expectJson(encoded, 400, "PUT %2e%2e%5cescape.txt")["code"], "invalid_key", "encoded traversal error code");
    const empty = await http.raw("PUT", `${bucketPath}/objects/docs//escape.txt`, token, "escape attempt");
    equal(expectJson(empty, 400, "PUT docs//escape.txt")["code"], "invalid_key", "empty segment error code");
    const dotted = await http.raw("PUT", `${bucketPath}/objects/docs/../../../escape.txt`, token, "escape attempt");
    ok(dotted.status >= 400 && dotted.status < 500, `raw ../ traversal must be rejected but got ${dotted.status}`);
    const escaped = fs
      .readdirSync(ctx.dataDir, { recursive: true, encoding: "utf8" })
      .filter((entry) => path.basename(entry).includes("escape"));
    equal(escaped, [], "files named escape* under the data directory");
    const listing = expectJson(await http.get(`${bucketPath}/objects`, { token }), 200, "GET objects after traversal");
    equal(arr(listing["items"], "objects.items").length, 1, "object count after traversal attempts");
  });

  await step("DELETE object removes it, then GET returns 404", async () => {
    expectStatus(await http.delete(objectPath(), { token }), 200, "DELETE docs/hello.txt");
    expectStatus(await http.get(objectPath(), { token }), 404, "GET docs/hello.txt after delete");
  });
}
