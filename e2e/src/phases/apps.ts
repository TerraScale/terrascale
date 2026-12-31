import { createHmac, randomUUID } from "node:crypto";
import { writeFile } from "node:fs/promises";
import { request, type IncomingMessage } from "node:http";
import path from "node:path";
import { text } from "node:stream/consumers";
import { arr, equal, obj, ok, str, type JsonObject } from "../assert.ts";
import type { Context } from "../context.ts";
import { assertDialogContract, dialogMarkup } from "../dialog-contract.ts";
import { expectJson, expectStatus, HttpClient } from "../http.ts";
import { linkToken, waitForMail } from "../mail.ts";
import { expectFeatureDisabled, platformProjectId } from "../platform-gates.ts";
import type { Step } from "../runner.ts";
import { PLATFORM_OWNER_EMAIL, resolveServerBinary, serverLimits, ServerProcess, startLimitMs } from "../server.ts";
import { buildWasmFixture, deployWasmRelease, parseJsonReply, sendToApp, sha256Hex, withWasmMarker } from "../wasm-fixtures.ts";
import { appAuthStep } from "./app-auth.ts";
import { previewPromotion } from "./preview-promotion.ts";

const name = "brew";

const appManifest = (appName: string): JsonObject => ({
  abi: 2,
  name: appName,
  wire: "json",
  instances: "long-lived",
  limits: { memoryMb: 128, timeoutMs: 15_000, concurrency: 8 },
  databases: { main: { name: "appdb", access: "write" } },
});

export async function prepareStarter(): Promise<PromiseSettledResult<Buffer>> {
  try {
    const fixture = await buildWasmFixture("go");
    return { status: "fulfilled", value: fixture.bytes };
  } catch (reason) {
    return { status: "rejected", reason };
  }
}

export async function appsPhase(ctx: Context, step: Step, starter = prepareStarter()): Promise<void> {
  await step("apps are on by default for a new verified account, admin gate switches them off and back on, and rollback/invoke/logs/domains/console work", async () => {
    const { http } = ctx;
    const owner = await ctx.ensurePlatformOwner();
    const result = await starter;
    if (result.status === "rejected") {
      throw result.reason;
    }
    const moduleBytes = result.value;

    const freshEmail = `apps-default-${randomUUID().slice(0, 8)}@example.com`;
    const registered = expectJson(
      await http.post("/auth/register", { email: freshEmail, password: "correct-horse-battery-staple", name: "Apps Default" }),
      201,
      "register brand-new account",
    );
    const token = str(registered["token"], "new account token");
    const ownerId = str(obj(registered["user"], "new account")["id"], "new account id");
    const project = expectJson(await http.post("/projects", { name: "apps_default_proj" }, { token }), 201, "create project for new account");
    const projectId = str(project["id"], "new project id");
    expectStatus(await http.post(`/projects/${projectId}/databases`, { name: "appdb" }, { token }), 201, "create appdb");
    const app = `/projects/${projectId}/apps/${name}`;
    const probeRelease = () => http.post(`${app}/releases`, { manifest: appManifest(name), module: sha256Hex(moduleBytes) }, { token });
    equal(expectJson(await probeRelease(), 403, "unverified owner cannot deploy")["code"], "email_unverified", "email gate");
    const verifyToken = linkToken(await waitForMail(ctx.mailDir, freshEmail, "Verify", new Set()), "/verify-email");
    expectStatus(await http.post("/auth/verify-email", { token: verifyToken }, { token }), 200, "verify brand-new account email");

    const appsGate = `/projects/${platformProjectId}/auth/features/apps`;

    const shell = async (): Promise<string> => {
      const page = await http.get("/app/account", { headers: { cookie: `ts_session=${token}` } });
      expectStatus(page, 200, "GET /app/account shell");
      return page.text;
    };
    const offersApps = (html: string): boolean[] => [
      html.includes('id="ts-cmdk-item-tab-apps"'),
      html.includes('data-go-shortcut="apps"'),
      html.includes("Refresh the list (Apps)"),
    ];
    const defaultShell = await shell();
    equal(offersApps(defaultShell), [true, true, true], "palette and shortcuts offer Apps by default with no admin step");
    ok(!defaultShell.includes('id="ts-cmdk-item-tab-admin"'), "palette never offers admin to an ordinary owner");

    const deployed = await deployWasmRelease(http, token, projectId, name, moduleBytes, appManifest(name));
    try {
      const first = deployed.version;
      let version = first;
      const origin = deployed.url;
      const home = parseJsonReply(await sendToApp(http.baseUrl, origin, "GET", "/"), 200, "GET / on default-enabled app");
      equal(home["version"], first, "active version on default-enabled app");

      const domains = `/projects/${projectId}/app-domains`;
      const pending = new URL(`http://pending-${projectId.toLowerCase()}.com`);
      const registration = expectJson(await http.post(domains, { host: pending.hostname, app: name, path: "/team" }, { token }), 201, "request route");
      equal(registration["status"], "pending_verification", "a host needs ownership verification");
      equal(obj(registration["verification"], "DNS challenge")["type"], "TXT", "DNS verification");
      equal((await sendToApp(http.baseUrl, pending, "GET", "/team")).status, 404, "unverified host cannot serve the app");
      expectStatus(await http.delete(`${domains}/${str(registration["id"], "route id")}`, { token }), 200, "remove pending route");

      const updated = await deployWasmRelease(http, token, projectId, name, withWasmMarker(moduleBytes, "second"), appManifest(name));
      version = updated.version;
      ok(version !== first, "second release has a new version");
      equal(arr(updated.raw["releases"], "releases").map((item, i) => str(obj(item, `release ${i}`)["version"], `release ${i}.version`)), [version, first], "release history");

      const section = async (key: string) => {
        const page = await http.get(`/app/_/tabs/apps?projectId=${projectId}&app=${name}&section=${key}`, { headers: { cookie: `ts_session=${token}` } });
        expectStatus(page, 200, `app ${key}`);
        return page.text;
      };
      const settings = await section("settings");
      assertDialogContract(settings, `delete-app-${name}`, { kind: "confirm", size: "compact", confirmText: name, busyLabel: "Deleting app…" });
      ok(dialogMarkup(settings, `delete-app-${name}`).includes("stops answering right away"), "delete app says the address stops answering");
      ok((await section("releases")).includes(`Roll back ${name}?`), "rollback asks with a title that matches its button");

      const restored = expectJson(await http.post(`${app}/rollback`, { version: first, expectedVersion: version }, { token }), 200, "roll back");
      equal(restored["version"], first, "rollback activates the first release");
      version = first;
      equal(parseJsonReply(await sendToApp(http.baseUrl, origin, "GET", "/"), 200, "GET / after rollback")["version"], first, "rollback serves v1");

      const invoked = expectJson(await http.post(`${app}/invoke`, { path: "/missing", body: "" }, { token }), 200, "admin invoke");
      equal([invoked["status"], invoked["version"]], [404, version], "invoke returns the app status and release");
      const staleInvoke = expectJson(await http.post(`${app}/invoke`, { path: "/missing", body: "", expectedVersion: "0".repeat(64) }, { token }), 409, "stale invoke");
      equal(staleInvoke["code"], "app_conflict", "stale release");

      const reader = expectJson(await http.post(`/projects/${projectId}/keys`, { name: "app-logs-reader", scopes: ["read"] }, { token }), 201, "create read key");
      const readKey = str(reader["secret"], "read key secret");
      expectStatus(await http.get(domains, { token: readKey }), 403, "project keys cannot manage app domains");
      equal(expectJson(await http.post(`${app}/invoke`, { path: "/health", body: "" }, { token: readKey }), 403, "read key invoke")["code"], "insufficient_scope", "invoke needs admin");
      equal(expectJson(await http.get(`${app}/logs`, { token: readKey }), 403, "read key logs")["code"], "insufficient_scope", "logs need admin");
      expectStatus(await http.delete(`/projects/${projectId}/keys/${str(obj(reader["key"], "read key")["id"], "read key id")}`, { token }), 200, "delete read key");

      equal(expectJson(await http.get(`${app}/logs?limit=0`, { token }), 400, "logs limit")["code"], "invalid_request", "logs limit range");
      const logs = expectJson(await http.get(`${app}/logs?limit=10`, { token }), 200, "app logs");
      const entries = arr(logs["items"], "logs.items");
      ok(entries.length >= 1, "logs include recent app activity");
      ok(arr(logs["servers"], "logs.servers").length >= 1, "logs list answering servers");

      try {
        expectStatus(await http.send("PUT", appsGate, { token: owner.token, json: { enabled: false } }), 204, "admin disables Apps gate");
        expectFeatureDisabled(await probeRelease(), "deploy while admin Apps gate is off");
        equal((await sendToApp(http.baseUrl, origin, "GET", "/")).status, 403, "disabling Apps stops the existing public app");
        equal(offersApps(await shell()), [false, false, false], "palette and shortcuts hide Apps while gate is off");
        expectStatus(await http.send("PUT", appsGate, { token: owner.token, json: { enabled: true, tenantId: ownerId } }), 204, "admin turns Apps on for one account");
        expectStatus(await probeRelease(), 200, "the chosen account deploys while Apps is off for everybody else");
        equal((await sendToApp(http.baseUrl, origin, "GET", "/")).status, 200, "the chosen account's app serves");
        expectStatus(await http.delete(`${appsGate}?tenantId=${ownerId}`, { token: owner.token }), 204, "admin removes the account's exception");
        expectFeatureDisabled(await probeRelease(), "deploy after the exception is gone");

        expectStatus(await http.send("PUT", appsGate, { token: owner.token, json: { enabled: true } }), 204, "admin re-enables Apps gate");
        equal(parseJsonReply(await sendToApp(http.baseUrl, origin, "GET", "/"), 200, "GET / after Apps re-enabled")["version"], first, "re-enabling Apps restores the existing app");
        equal(offersApps(await shell()), [true, true, true], "palette and shortcuts offer Apps after gate is re-enabled");
        expectStatus(await probeRelease(), 200, "deploy succeeds again after admin re-enables Apps gate");
      } finally {
        await http.delete(appsGate, { token: owner.token }).catch(() => undefined);
      }
      equal(parseJsonReply(await sendToApp(http.baseUrl, origin, "GET", "/"), 200, "GET / under restored missing default")["version"], first, "missing default stays enabled");
      await previewPromotion(http, token, projectId, origin, appManifest(name), sha256Hex(moduleBytes));
    } finally {
      expectStatus(await http.delete(app, { token }), 200, "delete starter");
    }
    expectStatus(await http.get(`${app}/logs`, { token }), 404, "logs end with the app");
  });
}

export async function appAuthPhase(ctx: Context, step: Step, starter = prepareStarter()): Promise<void> {
  await step("app auth directory acts as an OpenID Connect issuer: per-app discovery and ES256 keys, PKCE S256 code flow, single-use codes, userinfo, introspection, revocation, step-up with prompt=login and max_age, rotating refresh tokens with reuse detection and offline_access, sid claims with durable back-channel logout tokens (including sessions pruned by newer sign-ins) and per-session status lookup, cross-app and console isolation, user disable and session revocation, narrow auth:users and auth:clients API key scopes, refresh idle and absolute expiry, client secret rotation, and signing-key rotation with overlap or emergency retirement", () => appAuthStep(ctx, starter));
}

export async function appPaymentsPhase(_ctx: Context, step: Step, starter = prepareStarter()): Promise<void> {
  await step("hosted app payments: multi-provider /_pay picker, currency filtering, provider switching, InfinitePay Pix /payment_check and Mercado Pago HMAC webhook", async () => {
    const result = await starter;
    if (result.status === "rejected") {
      throw result.reason;
    }
    const moduleBytes = result.value;
    const payServer = await ServerProcess.create(resolveServerBinary());
    try {
      payServer.start();
      await payServer.waitUntilReady(startLimitMs);
      const payHttp = new HttpClient(payServer.baseUrl);
      const ownerMailSeen = new Set<string>();
      expectStatus(await payHttp.post("/auth/login/magic", { email: PLATFORM_OWNER_EMAIL }), 202, "owner magic link on pay server");
      const ownerMail = await waitForMail(payServer.mailDir, PLATFORM_OWNER_EMAIL, "Sign in to TerraScale", ownerMailSeen);
      const ownerAuth = expectJson(await payHttp.post("/auth/login/magic/verify", { token: linkToken(ownerMail, "/login/magic") }), 200, "owner sign in on pay server");
      const ownerToken = str(ownerAuth["token"], "pay owner token");
      const proj = expectJson(await payHttp.post("/projects", { name: "shop_proj" }, { token: ownerToken }), 201, "create shop project");
      const projId = str(proj["id"], "shop project id");
      expectStatus(await payHttp.post(`/projects/${projId}/databases`, { name: "appdb" }, { token: ownerToken }), 201, "create appdb on pay server");
      expectStatus(await payHttp.post(`/projects/${projId}/databases/appdb/collections`, { name: "payments", mode: "Schemaless" }, { token: ownerToken }), 201, "create app collection");

      const ipKeyFile = path.join(payServer.dataDir, "ip-key.txt");
      const mpKeyFile = path.join(payServer.dataDir, "mp-key.txt");
      const mpHookFile = path.join(payServer.dataDir, "mp-hook.txt");
      const polarKeyFile = path.join(payServer.dataDir, "polar-key.txt");
      const polarHookFile = path.join(payServer.dataDir, "polar-hook.txt");
      const paymentsFile = path.join(payServer.dataDir, "app-payments.json");
      await writeFile(ipKeyFile, serverLimits.infinitePayApiKey);
      await writeFile(mpKeyFile, serverLimits.mercadoPagoAccessToken);
      await writeFile(mpHookFile, serverLimits.mercadoPagoWebhookSecret);
      await writeFile(polarKeyFile, serverLimits.polarAccessToken);
      await writeFile(polarHookFile, serverLimits.polarWebhookSecret);
      await writeFile(paymentsFile, JSON.stringify([
        { projectId: projId, app: name, merchant: "pix", provider: "infinitepay", label: "InfinitePay", handle: serverLimits.infinitePayHandle, keyFile: ipKeyFile, apiBase: payServer.paymentProviders.baseUrl },
        { projectId: projId, app: name, merchant: "mp", provider: "mercadopago", label: "Mercado Pago", keyFile: mpKeyFile, webhookFile: mpHookFile, sandbox: true, apiBase: payServer.paymentProviders.baseUrl },
        { projectId: projId, app: name, merchant: "polar", provider: "polar", label: "Polar", keyFile: polarKeyFile, webhookFile: polarHookFile, productId: serverLimits.polarHobbyProductId, sandbox: true, apiBase: payServer.paymentProviders.baseUrl },
      ]));

      await payServer.restart({ TS_APP_PAYMENTS_FILE: paymentsFile });
      const deployed = await deployWasmRelease(payHttp, ownerToken, projId, name, moduleBytes, appManifest(name));
      const version = deployed.version;
      const origin = deployed.url;
      const appReq = (method: "GET" | "POST", route: string, body?: string, extraHeaders?: Record<string, string>) =>
        new Promise<{ status: number; headers: IncomingMessage["headers"]; body: string }>((resolve, reject) => {
          const headers: Record<string, string> = { Host: origin.host, ...extraHeaders };
          const req = request({ hostname: "127.0.0.1", port: Number(origin.port) || payServer.port, path: route, method, headers }, async (res) => {
            try {
              resolve({ status: res.statusCode ?? 0, headers: res.headers, body: await text(res) });
            } catch (err) {
              reject(err);
            }
          });
          req.on("error", reject);
          if (body !== undefined) {
            req.write(body);
          }
          req.end();
        });

      const regBody = new URLSearchParams({ email: `buyer-${randomUUID().slice(0, 8)}@example.com`, password: "correct-horse-battery-staple" }).toString();
      const register = await appReq(
        "POST",
        "/_auth/register",
        regBody,
        { Origin: origin.origin, "Content-Type": "application/x-www-form-urlencoded", "Content-Length": String(Buffer.byteLength(regBody)) },
      );
      ok(register.status === 302 || register.status === 303, `register hosted app buyer: ${register.status} ${register.body.slice(0, 200)}`);
      const buyerCookie = (register.headers["set-cookie"] ?? []).map((c) => c.split(";")[0]).join("; ");

      const brlReview = await appReq("GET", `/_pay?page=${encodeURIComponent("/shop?ref=ord_pix&currency=brl")}&ref=ord_pix&version=${version}`, undefined, { Cookie: buyerCookie });
      equal(brlReview.status, 200, "BRL /_pay renders multi-provider picker");
      ok(brlReview.body.includes('data-provider="infinitepay"') && brlReview.body.includes('data-provider="mercadopago"') && brlReview.body.includes('data-provider="polar"'), "BRL checkout lists all three configured providers");
      ok(!brlReview.body.includes('data-provider="stripe"'), "unconfigured Stripe never appears on hosted app /_pay");
      const brlCsp = str(brlReview.headers["content-security-policy"], "BRL /_pay CSP");
      ok(brlCsp.includes("checkout.infinitepay.io") && brlCsp.includes("mercadopago.com.br") && brlCsp.includes("polar.sh") && !brlCsp.includes("checkout.stripe.com"), "CSP form-action includes only configured providers");

      const usdReview = await appReq("GET", `/_pay?page=${encodeURIComponent("/shop?ref=ord_usd&currency=usd")}&ref=ord_usd&version=${version}`, undefined, { Cookie: buyerCookie });
      equal(usdReview.status, 200, "USD /_pay filters out BRL-only InfinitePay");
      ok(!usdReview.body.includes('data-provider="infinitepay"') && usdReview.body.includes('data-provider="mercadopago"') && usdReview.body.includes('data-provider="polar"'), "USD checkout hides BRL-only InfinitePay");

      const startPix = await appReq(
        "POST",
        `/_pay?page=${encodeURIComponent("/shop?ref=ord_pix&currency=brl")}&ref=ord_pix&version=${version}`,
        new URLSearchParams({ merchant: "pix", amount: "2500", currency: "brl", mode: "infinitepay_test" }).toString(),
        { Origin: origin.origin, Cookie: buyerCookie, "Content-Type": "application/x-www-form-urlencoded" },
      );
      equal(startPix.status, 303, "POST /_pay with InfinitePay Pix redirects");
      ok(str(startPix.headers["location"], "InfinitePay redirect").includes("/mock-ip/"), "InfinitePay hosted app link URL");
      const appIpLink = payServer.paymentProviders.lastInfinitePayLink();
      ok(appIpLink !== undefined && appIpLink.amount === 2500, "InfinitePay hosted app link recorded");

      const ipHookPayload = JSON.stringify({
        order_nsu: appIpLink!.orderNsu,
        transaction_nsu: `apptx_${randomUUID().replaceAll("-", "")}`,
        invoice_slug: appIpLink!.slug,
        amount: 2500,
        paid_amount: 2500,
        capture_method: "pix",
      });
      equal((await appReq("POST", "/_pay/webhook/pix", ipHookPayload, { "Content-Type": "application/json" })).status, 204, "unpaid InfinitePay check ignored cleanly");
      equal((await appReq("GET", "/api/paid")).body, "", "order stays unfulfilled before /payment_check confirms paid");

      payServer.paymentProviders.markInfinitePayPaid(appIpLink!.orderNsu);
      equal((await appReq("POST", "/_pay/webhook/pix", ipHookPayload, { "Content-Type": "application/json" })).status, 204, "paid InfinitePay webhook fulfills order");
      equal((await appReq("GET", "/api/paid")).body, "ord_pix:infinitepay_test:2500:brl", "guest received and accepted InfinitePay Pix receipt");
      equal((await appReq("POST", "/_pay/webhook/pix", ipHookPayload, { "Content-Type": "application/json" })).status, 204, "duplicate InfinitePay webhook is idempotent");

      const startPolarFirst = await appReq(
        "POST",
        `/_pay?page=${encodeURIComponent("/shop?ref=ord_switch&currency=brl")}&ref=ord_switch&version=${version}`,
        new URLSearchParams({ merchant: "polar", amount: "2500", currency: "brl", mode: "polar_test" }).toString(),
        { Origin: origin.origin, Cookie: buyerCookie, "Content-Type": "application/x-www-form-urlencoded" },
      );
      equal(startPolarFirst.status, 303, "start unconfirmed order with Polar");
      const switchToMp = await appReq(
        "POST",
        `/_pay?page=${encodeURIComponent("/shop?ref=ord_switch&currency=brl")}&ref=ord_switch&version=${version}`,
        new URLSearchParams({ merchant: "mp", amount: "2500", currency: "brl", mode: "mercadopago_test" }).toString(),
        { Origin: origin.origin, Cookie: buyerCookie, "Content-Type": "application/x-www-form-urlencoded" },
      );
      equal(switchToMp.status, 303, "switch unconfirmed order to Mercado Pago");
      ok(str(switchToMp.headers["location"], "Mercado Pago redirect").includes("/mock-mp/sandbox/"), "Mercado Pago sandbox preference URL");
      const appMpPref = payServer.paymentProviders.lastMercadoPagoPreference();
      ok(appMpPref !== undefined && appMpPref.amount === 25, "Mercado Pago hosted app preference recorded");
      const appMpPaymentId = String(Math.floor(100_000_000 + Math.random() * 899_999_999));
      payServer.paymentProviders.registerMercadoPagoPayment(appMpPaymentId, appMpPref!.externalReference, 25, "BRL", "approved");
      const mpTs = String(Math.floor(Date.now() / 1000));
      const mpReqId = `app-mp-${randomUUID().slice(0, 8)}`;
      const mpSig = createHmac("sha256", serverLimits.mercadoPagoWebhookSecret).update(`id:${appMpPaymentId};request-id:${mpReqId};ts:${mpTs};`).digest("hex");
      const mpPayload = JSON.stringify({ type: "payment", action: "payment.created", data: { id: appMpPaymentId } });
      equal((await appReq("POST", `/_pay/webhook/mp?data.id=${appMpPaymentId}&type=payment`, mpPayload, { "Content-Type": "application/json", "x-signature": `ts=${mpTs},v1=${mpSig}`, "x-request-id": mpReqId })).status, 204, "Mercado Pago hosted app webhook fulfills switched order");
      equal((await appReq("GET", "/api/paid")).body, "ord_switch:mercadopago_test:2500:brl", "guest received and accepted Mercado Pago receipt after provider switch");
    } finally {
      await payServer.stop();
    }
  });
}
