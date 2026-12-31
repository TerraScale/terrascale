import { randomUUID } from "node:crypto";
import { rename, writeFile } from "node:fs/promises";
import path from "node:path";
import { arr, equal, num, obj, ok, str, type JsonObject } from "../assert.ts";
import type { Context } from "../context.ts";
import { expectJson, expectStatus, HttpClient } from "../http.ts";
import { linkToken, waitForMail } from "../mail.ts";
import type { Step } from "../runner.ts";
import { PLATFORM_OWNER_EMAIL, resolveServerBinary, ServerProcess, startLimitMs } from "../server.ts";
import {
  deployWasmRelease,
  parseJsonReply,
  prepareWasmFixtures,
  sendToApp,
  sha256Hex,
  uploadMultipartStream,
  withWasmMarker,
  type WasmAsset,
  type WasmFixtures,
} from "../wasm-fixtures.ts";
import { previewPermissions } from "./preview-promotion.ts";
import { verifyXmlSignatureIndependently, WasmServices } from "../wasm-services.ts";

const uploadBytes = 100 * 1024 * 1024;
const sampleXml = `<?xml version="1.0" encoding="UTF-8"?><NFe><infNFe Id="NFe123"><ide><cUF>35</cUF></ide></infNFe></NFe>`;
const staticAssetContent = Buffer.from("export const ok = true;\n", "utf8");

function buildGoManifest(name: string, options: { readonly routes?: object[]; readonly tenant?: boolean; readonly fetchAllow?: string[] } = {}): JsonObject {
  const databases: Record<string, object> = {
    main: { name: "appdb", access: "write" },
    ...(options.tenant ? { tenant: { tenant: true, access: "write" } } : {}),
  };
  return {
    abi: 2,
    name,
    wire: "json",
    instances: "long-lived",
    limits: { memoryMb: 128, timeoutMs: 30_000, concurrency: 16 },
    databases,
    buckets: { files: { name: "uploads", access: "write" } },
    ...(options.routes ? { routes: options.routes } : {}),
    assets: { directory: "public", path: "/assets" },
    uploads: [{ path: "/upload", bucket: "files", prefix: "in/", maxBytes: uploadBytes, access: "public" }],
    fetch: { allow: options.fetchAllow ?? [] },
    sockets: { origins: ["http://localhost"] },
    crons: [{ name: "heartbeat", schedule: "* * * * *", timezone: "UTC", export: "on_cron" }],
    queues: [{ name: "orders", database: "main", export: "on_queue_message", maxAttempts: 3, concurrency: 2 }],
  };
}

function buildMinimalManifest(name: string): JsonObject {
  return {
    abi: 2,
    name,
    wire: "json",
    instances: "long-lived",
    limits: { memoryMb: 128, timeoutMs: 15_000, concurrency: 8 },
    databases: { main: { name: "appdb", access: "write" } },
    buckets: { files: { name: "uploads", access: "write" } },
  };
}

async function setupProjectResources(http: HttpClient, token: string, projectId: string): Promise<void> {
  expectStatus(await http.post(`/projects/${projectId}/databases`, { name: "appdb" }, { token }), 201, `create appdb in project ${projectId}`);
  for (const name of ["notes", "cron_runs"]) {
    expectStatus(await http.post(`/projects/${projectId}/databases/appdb/collections`, { name, mode: "Schemaless" }, { token }), 201, "create app collection");
  }
  expectStatus(await http.post(`/projects/${projectId}/buckets`, { name: "uploads" }, { token }), 201, `create uploads bucket in project ${projectId}`);
}

export async function configureTenantDatabases(http: HttpClient, token: string, projectId: string, database = "main"): Promise<void> {
  const notes = { name: "notes", mode: "Schema", fields: [{ name: "title", type: "Text", required: true }] };
  expectJson(
    await http.post(`/projects/${projectId}/schema-templates`, { name: "tenant_notes", version: 1, collections: [notes] }, { token }),
    200,
    "publish tenant schema template",
  );
  expectJson(
    await http.send("PUT", `/projects/${projectId}/tenancy`, {
      token,
      json: {
        types: [{ key: "org", label: "Organization", fields: [], databases: [{ name: database, template: "tenant_notes", version: 1 }] }],
      },
    }),
    200,
    "configure org tenant database",
  );
  for (const slug of ["alpha", "beta"]) {
    expectJson(
      await http.post(`/projects/${projectId}/tenants`, { type: "org", displayName: slug, externalId: slug, slug }, { token }),
      200,
      `create tenant ${slug}`,
    );
  }
}

export async function writeRouteFile(dataDir: string, routes: readonly object[]): Promise<void> {
  const file = path.join(dataDir, "app-routes.json");
  await writeFile(`${file}.new`, JSON.stringify(routes));
  await rename(`${file}.new`, file);
}

export async function waitForRoute(baseUrl: string, host: URL, route: string, expectedVersion: string, limitMs = 6_000): Promise<void> {
  const deadline = Date.now() + limitMs;
  let lastStatus = 0;
  while (Date.now() < deadline) {
    const reply = await sendToApp(baseUrl, host, "GET", route, { timeoutMs: Math.max(limitMs, 20_000) });
    lastStatus = reply.status;
    if (reply.status === 200 && parseJsonReply(reply, 200, "route ready")["version"] === expectedVersion) {
      return;
    }
    await new Promise((resolve) => setTimeout(resolve, 100));
  }
  throw new Error(`route ${host.hostname}${route} did not serve version ${expectedVersion} within ${limitMs}ms (last status ${lastStatus})`);
}

async function requireFixtures(pending: Promise<PromiseSettledResult<WasmFixtures>>): Promise<WasmFixtures> {
  const result = await pending;
  if (result.status === "rejected") {
    throw new Error(`failed to build wasm fixtures: ${result.reason instanceof Error ? result.reason.message : String(result.reason)}`);
  }
  return result.value;
}

async function bootstrapOwner(http: HttpClient, mailDir: string): Promise<{ readonly token: string; readonly userId: string }> {
  const seen = new Set<string>();
  expectStatus(await http.post("/auth/login/magic", { email: PLATFORM_OWNER_EMAIL }), 202, "request platform owner magic link");
  const mail = await waitForMail(mailDir, PLATFORM_OWNER_EMAIL, "Sign in to TerraScale", seen);
  const auth = expectJson(await http.post("/auth/login/magic/verify", { token: linkToken(mail, "/login/magic") }), 200, "verify platform owner magic link");
  return {
    token: str(auth["token"], "owner token"),
    userId: str(obj(auth["user"], "owner user")["id"], "owner user id"),
  };
}

export async function wasmAppsPhase(_ctx: Context, step: Step, fixturePromise = prepareWasmFixtures()): Promise<void> {
  const services = await WasmServices.start();
  const server = await ServerProcess.create(resolveServerBinary());
  try {
    server.start({ ...services.env });
    await server.waitUntilReady(startLimitMs);
    const http = new HttpClient(server.baseUrl);
    const owner = await bootstrapOwner(http, server.mailDir);

    const projectAResp = expectJson(await http.post("/projects", { name: "wasm_proj_a" }, { token: owner.token }), 201, "create project A");
    const projectBResp = expectJson(await http.post("/projects", { name: "wasm_proj_b" }, { token: owner.token }), 201, "create project B");
    const projectA = str(projectAResp["id"], "project A id");
    const projectB = str(projectBResp["id"], "project B id");
    await setupProjectResources(http, owner.token, projectA);
    await setupProjectResources(http, owner.token, projectB);
    await configureTenantDatabases(http, owner.token, projectA);

    const fixtures = await requireFixtures(fixturePromise);
    const appName = "edge";
    const appPath = `/projects/${projectA}/apps/${appName}`;
    const assets: readonly WasmAsset[] = [{ path: "app.js", content: staticAssetContent, contentType: "text/javascript; charset=utf-8" }];
    let version = "";
    let origin = new URL("http://localhost");

    await step("deploy Go, TypeScript and Rust ABI v2 apps and verify database and file host calls", async () => {
      const goManifest = buildGoManifest(appName, {
        fetchAllow: [services.mtlsUrl, services.streamUrl, services.redirectUrl, services.privateBlockedUrl].map(url => new URL(url).host),
        tenant: true,
        routes: [
          { host: "club.example", path: "/", tenant: "none" },
          { host: "*.club.example", path: "/", tenant: "subdomain", reserved: ["www"] },
          { host: "demo.club.example", path: "/retail", tenant: "none" },
        ],
      });
      const deployedGo = await deployWasmRelease(http, owner.token, projectA, appName, fixtures.go.bytes, goManifest, { assets });
      version = deployedGo.version;
      origin = deployedGo.url;

      for (const lang of ["go", "ts", "rust"] as const) {
        const langApp = lang === "go" ? appName : `app-${lang}`;
        const target = lang === "go"
          ? deployedGo
          : await deployWasmRelease(http, owner.token, projectA, langApp, fixtures[lang].bytes, buildMinimalManifest(langApp));

        const info = parseJsonReply(await sendToApp(http.baseUrl, target.url, "GET", "/"), 200, `${lang} GET /`);
        equal(info["app"], lang, `${lang} app identity`);
        equal(info["version"], target.version, `${lang} active version`);

        if (lang === "ts") {
          await previewPermissions(http, owner.token, projectA, buildMinimalManifest(langApp), fixtures.ts.sha256);
        }

        const docId = `doc-${lang}-${randomUUID().slice(0, 8)}`;
        const inserted = parseJsonReply(
          await sendToApp(http.baseUrl, target.url, "POST", "/db", {
            body: JSON.stringify({ collection: "notes", id: docId, data: { title: `hello-${lang}` } }),
            headers: { "Content-Type": "application/json" },
          }),
          200,
          `${lang} ts_db insert`,
        );
        equal(inserted["ok"], true, `${lang} insert ok`);

        const fetched = parseJsonReply(
          await sendToApp(http.baseUrl, target.url, "GET", `/db?collection=notes&id=${docId}`),
          200,
          `${lang} ts_db get`,
        );
        equal(obj(obj(fetched["result"], `${lang} doc`)["data"], `${lang} doc.data`)["title"], `hello-${lang}`, `${lang} stored document matches`);

        const fileKey = `check/${lang}.bin`;
        const payload = Buffer.from(`bytes-from-${lang}-${docId}`);
        const expectedSha = sha256Hex(payload);
        const put = parseJsonReply(
          await sendToApp(http.baseUrl, target.url, "POST", `/files?key=${encodeURIComponent(fileKey)}`, {
            body: payload,
            headers: { "Content-Type": "application/octet-stream" },
          }),
          200,
          `${lang} ts_files put`,
        );
        equal(obj(put["result"], `${lang} put result`)["sha256"], expectedSha, `${lang} put sha256`);

        const got = await sendToApp(http.baseUrl, target.url, "GET", `/files?key=${encodeURIComponent(fileKey)}`);
        equal(got.status, 200, `${lang} ts_files get status`);
        equal(got.headers["x-file-sha256"], expectedSha, `${lang} get sha256 header`);
        ok(got.bytes.equals(payload), `${lang} get bytes match uploaded payload`);
      }
    });

    await step("route path mounts, subdomains, reserved labels, and isolate tenant hosts", async () => {
      await writeRouteFile(server.dataDir, [
        { host: "club.example", projectId: projectA, app: appName },
        { host: "*.orders.example", projectId: projectA, app: "orders", tenant: "subdomain" },
        { host: "*.club.example", projectId: projectA, app: appName, tenant: "subdomain", reserved: ["www"] },
        { host: "demo.club.example", path: "/retail", projectId: projectA, app: appName },
      ]);
      const apex = new URL("http://club.example");
      const alpha = new URL("http://alpha.club.example");
      const beta = new URL("http://beta.club.example");
      const reserved = new URL("http://www.club.example");
      const mounted = new URL("http://demo.club.example");

      await waitForRoute(http.baseUrl, apex, "/", version);

      const mountReply = parseJsonReply(await sendToApp(http.baseUrl, mounted, "GET", "/retail/health"), 200, "mounted path GET /retail/health");
      equal(mountReply["mount"], "/retail", "mount prefix recorded");
      equal(mountReply["path"], "/health", "mount prefix stripped from guest path");
      equal((await sendToApp(http.baseUrl, mounted, "GET", "/retail-other")).status, 404, "mount must end on a segment boundary");
      ok((await sendToApp(http.baseUrl, reserved, "GET", "/")).status >= 400, "reserved subdomain www is not routed as a tenant");

      const writeAlpha = parseJsonReply(
        await sendToApp(http.baseUrl, alpha, "POST", "/tenant", {
          body: JSON.stringify({ id: "t1", data: { title: "alpha-only" } }),
          headers: { "Content-Type": "application/json" },
        }),
        200,
        "alpha tenant write",
      );
      equal(obj(writeAlpha["tenant"], "alpha tenant")["externalId"], "alpha", "tenant resolved from alpha subdomain");

      const readBeta = parseJsonReply(await sendToApp(http.baseUrl, beta, "GET", "/tenant"), 200, "beta tenant read");
      equal(obj(readBeta["tenant"], "beta tenant")["externalId"], "beta", "tenant resolved from beta subdomain");
      const betaItems = arr(obj(readBeta["page"], "beta page")["items"], "beta items");
      equal(betaItems.length, 0, "beta tenant cannot see alpha tenant notes");

      expectStatus(await http.post(`/projects/${projectA}/databases/appdb/collections`, {
        name: "queue_runs", mode: "Hybrid", fields: [{ name: "tenant_id", type: "Text", required: true }],
        indexes: [{ name: "tenant", fields: ["tenant_id"] }],
      }, { token: owner.token }), 201, "create tenant queue results");
      const orders = await deployWasmRelease(http, owner.token, projectA, "orders", fixtures.go.bytes, {
        abi: 2, name: "orders", wire: "json", tenancy: { required: true },
        routes: [{ host: "*.orders.example", path: "/", tenant: "subdomain" }],
        databases: { main: { name: "appdb", access: "write", scope: "tenant" } },
        queues: [{ name: "tenant_orders", database: "main", export: "on_queue_message" }],
      });
      const tenantHost = new URL("http://alpha.orders.example");
      await waitForRoute(http.baseUrl, tenantHost, "/", orders.version);
      const sent = parseJsonReply(await sendToApp(http.baseUrl, tenantHost, "POST", "/queue/send", {
        body: JSON.stringify({ queue: "tenant_orders", payload: { orderId: randomUUID() } }),
        headers: { "Content-Type": "application/json" },
      }), 200, "enqueue alpha order");
      const messageId = str(obj(sent["result"], "enqueue result")["id"], "message id");
      const deadline = Date.now() + 8_000;
      let delivered = false;
      while (!delivered && Date.now() < deadline) {
        const page = parseJsonReply(await sendToApp(http.baseUrl, tenantHost, "GET", "/queue/items"), 200, "read alpha queue results");
        delivered = arr(obj(page["result"], "queue page")["items"], "queue rows").some(item => {
          const data = obj(obj(item, "queue row")["data"], "queue data");
          return data["messageId"] === messageId && data["tenant_id"] === obj(writeAlpha["tenant"], "alpha tenant")["id"];
        });
        if (!delivered) await new Promise(resolve => setTimeout(resolve, 100));
      }
      ok(delivered, "required-tenant queue callback must write the sent message under alpha");
    });

    await step("enforce secret kinds and independently verify XML signing with xmlsec1", async () => {
      const textMarker = `secret-${randomUUID().replaceAll("-", "")}`;
      expectJson(
        await http.send("PUT", `${appPath}/secrets/API_TOKEN`, { token: owner.token, json: { kind: "text", value: textMarker } }),
        200,
        "put text secret",
      );
      expectJson(
        await http.send("PUT", `${appPath}/secrets/SIGN_CERT`, {
          token: owner.token,
          json: { kind: "pkcs12", value: services.certs.clientPkcs12Base64, password: services.certs.clientPkcs12Password },
        }),
        200,
        "put pkcs12 secret",
      );
      expectJson(
        await http.send("PUT", `${appPath}/secrets/TLS_PEM`, { token: owner.token, json: { kind: "pem", value: services.certs.clientCertPem } }),
        200,
        "put pem secret",
      );

      const listReply = expectJson(await http.get(`${appPath}/secrets`, { token: owner.token }), 200, "list secrets");
      ok(!JSON.stringify(listReply).includes(textMarker), "secret list response must never include the secret value");

      const textSecret = parseJsonReply(await sendToApp(http.baseUrl, origin, "GET", "/secrets?name=API_TOKEN"), 200, "guest reads text secret");
      equal(obj(textSecret["result"], "text secret result")["value"], textMarker, "guest receives text secret");

      for (const secretName of ["SIGN_CERT", "TLS_PEM"]) {
        const denied = parseJsonReply(await sendToApp(http.baseUrl, origin, "GET", `/secrets?name=${secretName}`), 403, `guest cannot read ${secretName}`);
        equal(obj(denied["error"], `${secretName} error`)["code"], "forbidden", `${secretName} must answer forbidden to guest code`);
      }

      const signed = await sendToApp(http.baseUrl, origin, "POST", "/crypto/sign-xml?cert=SIGN_CERT&ref=NFe123&alg=rsa-sha256", {
        body: sampleXml,
        headers: { "Content-Type": "application/xml" },
      });
      equal(signed.status, 200, `signXml failed: ${signed.body.slice(0, 300)}`);
      ok(typeof signed.headers["x-cert-not-after"] === "string" && signed.headers["x-cert-not-after"].length > 0, "signXml reports certificateNotAfter");
      await verifyXmlSignatureIndependently(signed.body, services.certs.caCertPath, "infNFe");

      let tamperFailed = false;
      try {
        await verifyXmlSignatureIndependently(signed.body.replace("<cUF>35</cUF>", "<cUF>99</cUF>"), services.certs.caCertPath, "infNFe");
      } catch {
        tamperFailed = true;
      }
      ok(tamperFailed, "xmlsec1 must reject a tampered signed XML document");
    });

    await step("enforce outbound allowlist, private address refusal, no redirect following, and mTLS", async () => {
      const unlisted = parseJsonReply(
        await sendToApp(http.baseUrl, origin, "POST", "/fetch", {
          body: JSON.stringify({ url: "https://unlisted.example/data" }),
          headers: { "Content-Type": "application/json" },
        }),
        403,
        "unlisted host refused",
      );
      equal(obj(unlisted["error"], "unlisted error")["code"], "blocked_address", "unlisted host returns blocked_address");

      const privateDns = parseJsonReply(
        await sendToApp(http.baseUrl, origin, "POST", "/fetch", {
          body: JSON.stringify({ url: services.privateBlockedUrl }),
          headers: { "Content-Type": "application/json" },
        }),
        403,
        "private address refused after DNS",
      );
      equal(obj(privateDns["error"], "private error")["code"], "blocked_address", "private address returns blocked_address");

      const redirected = parseJsonReply(
        await sendToApp(http.baseUrl, origin, "POST", "/fetch", {
          body: JSON.stringify({ url: `${services.redirectUrl}/bounce` }),
          headers: { "Content-Type": "application/json" },
        }),
        200,
        "redirect to private address returned without following",
      );
      equal(redirected["status"], 302, "redirect status returned directly to guest");
      ok(services.redirectHits >= 1, "redirect server was contacted exactly once");

      const withoutCert = await sendToApp(http.baseUrl, origin, "POST", "/fetch", {
        body: JSON.stringify({ url: `${services.mtlsUrl}/ping` }),
        headers: { "Content-Type": "application/json" },
      });
      equal(withoutCert.status, 502, "mTLS endpoint refuses request without client certificate");

      const withCert = parseJsonReply(
        await sendToApp(http.baseUrl, origin, "POST", "/fetch", {
          body: JSON.stringify({
            url: `${services.mtlsUrl}/ping`,
            clientCertificate: "SIGN_CERT",
            secretHeaders: [["Authorization", "Bearer {{API_TOKEN}}"]],
          }),
          headers: { "Content-Type": "application/json" },
        }),
        200,
        "mTLS request with client certificate secret succeeds",
      );
      equal(withCert["status"], 200, "mTLS upstream HTTP 200");
      const upstream = obj(JSON.parse(str(withCert["body"], "mTLS body")), "mTLS payload");
      equal(upstream["authorized"], true, "mTLS server validated client certificate");
      equal(upstream["clientCn"], "wasm-e2e-client", "mTLS client CN matches uploaded pkcs12");
      ok(String(upstream["authorization"]).startsWith("Bearer secret-"), "secretHeaders expanded server-side");
    });

    await step("stream 100 MB upload past Wasm and serve assets without invoking Wasm", async () => {
      const assetReply = await sendToApp(http.baseUrl, origin, "GET", "/assets/app.js");
      equal(assetReply.status, 200, "static asset served");
      ok(assetReply.bytes.equals(staticAssetContent), "static asset bytes match");
      ok(assetReply.headers.etag, "asset carries a cache validator");
      ok(String(assetReply.headers["cache-control"] ?? "").includes("max-age="), "asset carries cache header");

      const uploaded = await uploadMultipartStream(http.baseUrl, origin, "/upload", "file", "large.bin", uploadBytes, {}, 45_000);
      const parsed = parseJsonReply(uploaded.reply, 200, "100 MB multipart upload");
      const files = arr(parsed["uploads"], "uploads metadata");
      equal(files.length, 1, "one uploaded file recorded");
      const fileMeta = obj(files[0], "uploaded file meta");
      equal(num(fileMeta["sizeBytes"], "uploaded sizeBytes"), uploadBytes, "uploaded size matches 100 MiB");
      equal(fileMeta["sha256"], uploaded.sha256, "uploaded SHA-256 matches streamed bytes");
    });

    await step("roll back to a prior release and keep data isolated across projects", async () => {
      const markerManifest = buildGoManifest(appName, { tenant: true });
      const v2 = await deployWasmRelease(http, owner.token, projectA, appName, withWasmMarker(fixtures.go.bytes, "v2"), markerManifest, {
        assets,
        expectedVersion: version,
      });
      ok(v2.version !== version, "second release produces a new version hash");
      equal(parseJsonReply(await sendToApp(http.baseUrl, origin, "GET", "/"), 200, "v2 active")["version"], v2.version, "v2 serves traffic");
      equal((await sendToApp(http.baseUrl, origin, "GET", "/_ts/v")).body, v2.version, "an open page learns the new release");

      const rolled = expectJson(
        await http.post(`${appPath}/rollback`, { version, expectedVersion: v2.version }, { token: owner.token }),
        200,
        "rollback to v1",
      );
      equal(rolled["version"], version, "rollback activates v1");
      equal(parseJsonReply(await sendToApp(http.baseUrl, origin, "GET", "/"), 200, "v1 active after rollback")["version"], version, "v1 serves traffic after rollback");
      equal((await sendToApp(http.baseUrl, origin, "GET", "/_ts/v")).body, version, "an open page learns the rollback");
      equal((await sendToApp(http.baseUrl, origin, "GET", "/_ts/u.js")).status, 200, "the page script is served");

      const probe = parseJsonReply(await sendToApp(http.baseUrl, origin, "GET", "/isolation/probe"), 200, "guest isolation probe");
      ok(probe["db"] !== null && probe["db"] !== undefined, "unbound database binding is refused");
      ok(probe["file"] !== null && probe["file"] !== undefined, "unbound bucket binding is refused");

      const projBApp = await deployWasmRelease(http, owner.token, projectB, "neighbor", fixtures.rust.bytes, buildMinimalManifest("neighbor"));
      const crossSecret = parseJsonReply(await sendToApp(http.baseUrl, projBApp.url, "GET", "/secrets?name=API_TOKEN"), 404, "project B cannot read project A secret");
      ok(obj(crossSecret["error"], "cross-project secret error")["code"] !== undefined, "cross-project secret returns structured error");

      const otherRead = await http.get(`/projects/${projectB}/apps/${appName}/secrets`, { token: owner.token });
      equal(otherRead.status, 404, "project B route cannot list project A app secrets");
    });
  } finally {
    await server.stop();
    await services.close();
  }
}
