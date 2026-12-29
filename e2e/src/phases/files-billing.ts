import { createHash, createHmac, randomBytes, randomUUID } from "node:crypto";
import { Readable } from "node:stream";
import { arr, equal, obj, ok, str, type JsonObject } from "../assert.ts";
import type { Context } from "../context.ts";
import { assertDialogContract, dialogMarkup } from "../dialog-contract.ts";
import { expectJson, expectStatus, type HttpClient } from "../http.ts";
import { linkToken, waitForMail, type CapturedMail } from "../mail.ts";
import type { Step } from "../runner.ts";
import { serverLimits } from "../server.ts";

const registerFresh = async (http: HttpClient, prefix: string): Promise<{ readonly id: string; readonly token: string; readonly email: string }> => {
  const email = `${prefix}-${randomUUID().slice(0, 8)}@example.com`;
  const body = expectJson(await http.post("/auth/register", { email, password: "correct-horse-battery-staple", name: prefix }), 201, `register ${prefix}`);
  const user = body["user"] as { readonly id?: unknown };
  return { id: str(user.id, `${prefix}.user.id`), token: str(body["token"], `${prefix}.token`), email };
};

const stripeEvent = (type: string, object: JsonObject, createdOffset = 0, createdBase = Math.floor(Date.now() / 1000)): string =>
  JSON.stringify({
    id: `evt_${randomUUID().replaceAll("-", "")}`,
    object: "event",
    api_version: "2025-03-31.basil",
    created: createdBase + createdOffset,
    livemode: false,
    pending_webhooks: 1,
    type,
    data: { object },
  });

const subscriptionEvent = (type: string, userId: string, customer: string, subscription: string, status: string, createdOffset = 0, priceId: string = serverLimits.stripeProPriceId, createdBase = Math.floor(Date.now() / 1000)): string => {
  const now = Math.floor(Date.now() / 1000);
  return stripeEvent(type, {
    id: subscription,
    object: "subscription",
    customer,
    status,
    cancel_at_period_end: false,
    metadata: { userId },
    items: { object: "list", data: [{ id: `si_${randomUUID().replaceAll("-", "").slice(0, 14)}`, object: "subscription_item", current_period_start: now, current_period_end: now + 30 * 86_400, price: { id: priceId, object: "price" } }] },
  }, createdOffset, createdBase);
};

const subscriptionCreated = (userId: string, customer: string, subscription: string): string =>
  subscriptionEvent("customer.subscription.created", userId, customer, subscription, "active");

export async function upgradeToPro(http: HttpClient, userId: string, priceId: string = serverLimits.stripeProPriceId): Promise<void> {
  await postStripe(http, subscriptionEvent("customer.subscription.created", userId, `cus_${randomUUID().replaceAll("-", "")}`, subscriptionId(), "active", 0, priceId), "activate team projects");
}

export const invoiceEvent = (type: string, userId: string, customer: string, subscription: string, createdOffset = 0): string =>
  stripeEvent(type, {
    id: `in_${randomUUID().replaceAll("-", "").slice(0, 14)}`,
    object: "invoice",
    total: 2900,
    amount_paid: type === "invoice.paid" ? 2900 : 0,
    currency: "usd",
    customer,
    status: type === "invoice.paid" ? "paid" : "open",
    parent: { type: "subscription_details", subscription_details: { subscription, metadata: { userId, planSlug: "pro" } } },
  }, createdOffset);

const paymentFailed = (userId: string, customer: string, subscription: string): string =>
  invoiceEvent("invoice.payment_failed", userId, customer, subscription);

const subscriptionId = (): string => `sub_${randomUUID().replaceAll("-", "").slice(0, 14)}`;

const billingLink = (mail: CapturedMail, baseUrl: string): void => {
  ok(mail.text.includes(`${baseUrl}/app/billing`) && mail.html.includes(`${baseUrl}/app/billing`), `${mail.subject}: links to /app/billing`);
};

const checkoutPayload = (userId: string, paymentStatus: string): string =>
  JSON.stringify({
    id: `evt_${randomUUID().replaceAll("-", "")}`,
    object: "event",
    api_version: "2025-03-31.basil",
    created: Math.floor(Date.now() / 1000),
    livemode: false,
    pending_webhooks: 1,
    type: "checkout.session.completed",
    data: {
      object: {
        id: `cs_test_${randomUUID().replaceAll("-", "")}`,
        object: "checkout.session",
        mode: "subscription",
        status: "complete",
        payment_status: paymentStatus,
        client_reference_id: userId,
        customer: `cus_${randomUUID().replaceAll("-", "").slice(0, 14)}`,
        subscription: `sub_${randomUUID().replaceAll("-", "").slice(0, 14)}`,
        metadata: { userId, planSlug: "pro" },
      },
    },
  });

export const postStripe = async (http: HttpClient, payload: string, label: string): Promise<void> => {
  expectJson(await http.send("POST", "/billing/webhook", { body: payload, contentType: "application/json", headers: { "stripe-signature": signStripe(payload) } }), 200, label);
};

const signStripe = (payload: string): string => {
  const ts = Math.floor(Date.now() / 1000);
  const digest = createHmac("sha256", serverLimits.stripeWebhookSecret).update(`${ts}.${payload}`).digest("hex");
  return `t=${ts},v1=${digest}`;
};

export async function filesBillingPhase(ctx: Context, step: Step): Promise<void> {
  const { http } = ctx;

  await step("files: bucket PUT/GET (SHA-256, nosniff/sandbox) and DELETE", async () => {
    const { a } = await ctx.ensureProjects();
    const token = (await ctx.ensureApiKey()).secret;
    const bucket = `/projects/${a.id}/buckets/uploads`;
    const objectPath = `${bucket}/objects/docs/hello.txt`;
    const body = Buffer.from("TerraScale critical files payload ✓\n", "utf8");
    expectJson(await http.post(`/projects/${a.id}/buckets`, { name: "uploads" }, { token }), 201, "POST bucket");
    const info = expectJson(await http.send("PUT", objectPath, { token, body, contentType: "text/plain" }), 200, "PUT object");
    equal(info["sizeBytes"], body.byteLength, "object.sizeBytes");
    equal(String(info["sha256"]).toLowerCase(), createHash("sha256").update(body).digest("hex"), "object.sha256");
    const downloaded = await http.get(objectPath, { token });
    expectStatus(downloaded, 200, "GET object");
    equal(downloaded.text, body.toString("utf8"), "object body");
    equal(downloaded.headers.get("x-content-type-options"), "nosniff", "nosniff");
    equal(downloaded.headers.get("content-security-policy"), "sandbox; frame-ancestors 'none'", "sandbox and block framing");
    equal(downloaded.headers.get("content-disposition"), 'attachment; filename="hello.txt"', "attachment disposition");
    expectStatus(await http.delete(objectPath, { token }), 200, "DELETE object");
    expectStatus(await http.get(objectPath, { token }), 404, "GET deleted object");
  });

  await step("files: path traversal blocked and nothing escapes bucket", async () => {
    const { a } = await ctx.ensureProjects();
    const token = (await ctx.ensureApiKey()).secret;
    const bucket = `/projects/${a.id}/buckets/uploads`;
    const encoded = await http.raw("PUT", `${bucket}/objects/%2e%2e%5cescape.txt`, token, "escape");
    equal(expectJson(encoded, 400, "encoded traversal")["code"], "invalid_key", "encoded traversal code");
    const dotted = await http.raw("PUT", `${bucket}/objects/docs/../../../escape.txt`, token, "escape");
    ok(dotted.status >= 400 && dotted.status < 500, `raw traversal must fail, got ${dotted.status}`);
    const buckets = arr(expectJson(await http.get(`/projects/${a.id}/buckets`, { token }), 200, "GET buckets")["items"], "buckets.items");
    const listings = await Promise.all(buckets.map((item, i) => http.get(`/projects/${a.id}/buckets/${str(obj(item, `bucket[${i}]`)["name"], `bucket[${i}].name`)}/objects`, { token })));
    const keys = listings.flatMap((res, i) => arr(expectJson(res, 200, `GET bucket[${i}] objects`)["items"], `bucket[${i}].items`).map((item, j) => str(obj(item, `object[${j}]`)["key"], `object[${j}].key`)));
    equal(keys.filter((key) => key.includes("escape")), [], "no bucket lists an escaped key");
  });

  await step("files: object over TS_MAX_OBJECT_BYTES is 413 and leaves nothing, a binary object at the cap round-trips byte-identical", async () => {
    const { a } = await ctx.ensureProjects();
    const token = (await ctx.ensureApiKey()).secret;
    const bucket = `/projects/${a.id}/buckets/uploads`;
    const over = randomBytes(serverLimits.maxObjectBytes + 1);
    const declared = await http.send("PUT", `${bucket}/objects/big/declared.bin`, { token, body: over });
    equal(expectJson(declared, 413, "declared upload over the cap")["code"], "object_too_large", "declared over-cap code");
    const streamed = await fetch(`${http.baseUrl}${bucket}/objects/big/streamed.bin`, {
      method: "PUT",
      headers: { authorization: `Bearer ${token}`, "content-type": "application/octet-stream" },
      body: Readable.toWeb(Readable.from([over.subarray(0, 524_288), over.subarray(524_288)])) as ReadableStream<Uint8Array>,
      duplex: "half",
      signal: AbortSignal.timeout(15_000),
    });
    equal([streamed.status, obj(await streamed.json(), "streamed body")["code"]], [413, "object_too_large"], "chunked upload over the cap");
    for (const key of ["big/declared.bin", "big/streamed.bin"]) {
      expectStatus(await http.get(`${bucket}/objects/${key}`, { token }), 404, `rejected ${key} is absent`);
    }
    const listed = arr(expectJson(await http.get(`${bucket}/objects`, { token }), 200, "GET uploads objects")["items"], "uploads.items");
    equal(listed.map((item, i) => str(obj(item, `object[${i}]`)["key"], `object[${i}].key`)).filter((key) => key.startsWith("big/")), [], "no rejected upload is listed");
    const payload = randomBytes(serverLimits.maxObjectBytes);
    const info = expectJson(await http.send("PUT", `${bucket}/objects/big/random.bin`, { token, body: payload }), 200, "PUT binary at the cap");
    equal([info["sizeBytes"], String(info["sha256"]).toLowerCase()], [payload.byteLength, createHash("sha256").update(payload).digest("hex")], "binary object size and sha256");
    const downloaded = await http.binary(`${bucket}/objects/big/random.bin`, token);
    equal(downloaded.status, 200, "GET binary object");
    ok(downloaded.bytes.equals(payload), `binary download differs from the upload (${downloaded.bytes.byteLength} of ${payload.byteLength} bytes)`);
    expectStatus(await http.delete(`${bucket}/objects/big/random.bin`, { token }), 200, "DELETE binary object");
  });

  await step("billing: Free plan hard cap (402) and Stripe webhook activation guard", async () => {
    const user = await registerFresh(http, "billing");
    const plans = arr(expectJson(await http.get("/billing/plans"), 200, "public plans")["items"], "plans");
    equal(plans.map((item) => [obj(item, "plan")["slug"], obj(item, "plan")["monthlyPriceCents"]]), [["free", 0], ["hobby", 300], ["pro", 2900], ["enterprise", 99900]], "public catalog");
    const limits = plans.map(item => obj(obj(item, "plan")["limits"], "limits"));
    equal(limits.map(limit => limit["maxDatabasesPerProject"]), [5, 10, -1, -1], "database caps by plan");
    ok(limits.every(limit => !("maxMembersPerProject" in limit || "includedMonthlyRowsRead" in limit || "includedMonthlyRowsWritten" in limit)), "no collaborator or row quotas");
    equal(limits.map(limit => limit["maxMonthlyRequests"]), [3_000_000, 10_000_000, 100_000_000, 0], "operation allowances");
    equal(expectJson(await http.post("/projects", { name: "q1" }, { token: user.token }), 201, "first project")["isPersonal"], true, "first project is personal");
    equal(expectJson(await http.post("/projects", { name: "q2" }, { token: user.token }), 402, "second project")["code"], "plan_limit_exceeded", "402 code");
    const customer = `cus_${randomUUID().replaceAll("-", "")}`;
    const sub = subscriptionId();
    const createdAt = Math.floor(Date.now() / 1000);
    const paidOwner = await registerFresh(http, "metered");
    await postStripe(http, subscriptionEvent("customer.subscription.created", paidOwner.id, customer, sub, "active", 0, serverLimits.stripeHobbyPriceId, createdAt), "activate Hobby");
    equal(expectJson(await http.get("/billing/subscription", { token: paidOwner.token }), 200, "Hobby")["planSlug"], "hobby", "Hobby price mapping");
    equal(plans.map(item => obj(item, "plan")["perMillionRequestsCents"] ?? null), [null, null, 75, 65], "operation pricing");
    equal(plans.map(item => [obj(item, "plan")["perExtraGiBMonthCents"] ?? null, obj(item, "plan")["maxAuthorizedStorageBytes"] ?? null]),
      [[null, null], [null, null], [100, 500 * 1_073_741_824], [null, null]], "only Pro sells opt-in extra storage up to 500 GiB");
    equal(plans.map(item => obj(item, "plan")["usageBilling"] ?? null), [null, null, "preview", "preview"], "only Pro and Enterprise support usage invoices");
    const hobbyUsage = expectJson(await http.get("/billing/usage", { token: paidOwner.token }), 200, "Hobby usage");
    equal(hobbyUsage["requestBudget"] ?? null, null, "Hobby cannot buy extra requests");
    equal(hobbyUsage["storageBudget"] ?? null, null, "Hobby cannot buy extra storage");
    expectStatus(await http.post("/billing/storage-budget", { planSlug: "pro", rateCentsPerGiBMonth: 100, extraGiB: 1 }, { token: paidOwner.token }), 400, "Hobby cannot authorize Pro storage");
    expectStatus(await http.post("/billing/request-budget", { period: hobbyUsage["period"], planSlug: "pro", rateCentsPerMillion: 75, capCents: 100 }, { token: paidOwner.token }), 400, "Hobby cannot authorize Pro rates");
    const verified = linkToken(await waitForMail(ctx.mailDir, paidOwner.email, "Verify", new Set<string>()), "/verify-email");
    const session = { token: paidOwner.token };
    expectJson(await http.post("/auth/verify-email", { token: verified }, session), 200, "verify Hobby owner");
    expectJson(await http.post("/projects", { name: "personal" }, session), 201, "Hobby personal project");
    const team = str(expectJson(await http.post("/projects", { name: "shared" }, session), 201, "Hobby team project")["id"], "team.id");
    for (let index = 1; index <= 4; index++) {
      const email = `hobby-${randomUUID()}@example.com`;
      expectJson(await http.post(`/projects/${team}/members/invite`, { email, role: "viewer" }, session), 201, `Hobby collaborator ${index}`);
    }
    await postStripe(http, subscriptionEvent("customer.subscription.updated", paidOwner.id, customer, sub, "active", 1, serverLimits.stripeProPriceId, createdAt), "upgrade Hobby to Pro");
    const pro = expectJson(await http.get("/billing/usage", session), 200, "Pro quote");
    equal(pro["spendingCapsBlockedReason"] ?? null, null, "a paid Pro account may set spending caps");
    const quote = obj(pro["requestBudget"], "Pro budget");
    equal([quote["rateCentsPerMillion"], quote["capCents"], quote["requestLimit"]], [75, 0, 100_000_000], "Pro defaults to no extra spending");
    const consent = { period: pro["period"], planSlug: "pro", rateCentsPerMillion: 75, capCents: 75 };
    expectStatus(await http.post("/billing/request-budget", { ...consent, rateCentsPerMillion: 65 }, session), 400, "Pro cannot claim Enterprise rates");
    equal(expectJson(await http.post("/billing/request-budget", consent, session), 200, "opt in")["requestLimit"], 101_000_000, "75 cents buys one million extra requests");
    const storageQuote = obj(pro["storageBudget"], "Pro storage budget");
    equal([storageQuote["rateCentsPerGiBMonth"], storageQuote["extraGiB"], storageQuote["maxExtraGiB"], storageQuote["storageLimitBytes"]],
      [100, 0, 450, 50 * 1_073_741_824], "Pro defaults to no extra storage, even with an operation cap");
    const storageConsent = { planSlug: "pro", rateCentsPerGiBMonth: 100, extraGiB: 10 };
    expectStatus(await http.post("/billing/storage-budget", { ...storageConsent, rateCentsPerGiBMonth: 80 }, session), 400, "Pro cannot claim Enterprise storage rates");
    expectStatus(await http.post("/billing/storage-budget", { ...storageConsent, extraGiB: 451 }, session), 400, "Pro storage stops at 500 GiB in total");
    const storageGrant = expectJson(await http.post("/billing/storage-budget", storageConsent, session), 200, "storage opt in");
    equal([storageGrant["extraGiB"], storageGrant["storageLimitBytes"], storageGrant["maxMonthlyCents"]], [10, 60 * 1_073_741_824, 1000], "10 extra GiB allows 60 GiB for at most $10 a month");
    equal(obj(expectJson(await http.get("/billing/usage", session), 200, "Pro usage with storage")["storageBudget"], "storage budget")["extraGiB"], 10, "storage authorization persists");
    equal(expectJson(await http.post("/billing/storage-budget", { ...storageConsent, extraGiB: 0 }, session), 200, "storage stop")["storageLimitBytes"], 50 * 1_073_741_824, "stopping restores the included limit");
    equal(expectJson(await http.post("/billing/request-budget", { ...consent, capCents: 0 }, session), 200, "stop")["stopped"], true, "one-time cap stopped");
    expectJson(await http.post("/billing/storage-budget", storageConsent, session), 200, "storage opt in before a plan change");
    await postStripe(http, subscriptionEvent("customer.subscription.updated", paidOwner.id, customer, sub, "active", 2, serverLimits.stripeEnterprisePriceId, createdAt), "activate Enterprise");
    const usage = expectJson(await http.get("/billing/usage", { token: paidOwner.token }), 200, "Enterprise usage");
    equal(usage["storageBudget"] ?? null, null, "Enterprise has no Pro storage authorization");
    equal([usage["effectivePlanSlug"], usage["estimatedMonthlyCostCents"]], ["enterprise", 99900], "Enterprise base before usage");
    await postStripe(http, subscriptionEvent("customer.subscription.updated", paidOwner.id, customer, sub, "active", 3, serverLimits.stripeProPriceId, createdAt), "return to Pro");
    equal(obj(expectJson(await http.get("/billing/usage", session), 200, "Pro again")["storageBudget"], "storage after plan change")["extraGiB"], 0, "a plan change ends extra storage until the owner opts in again");
    expectJson(await http.post("/billing/storage-budget", storageConsent, session), 200, "storage opt in after returning to Pro");
    await postStripe(http, subscriptionEvent("customer.subscription.updated", paidOwner.id, customer, sub, "active", 6, serverLimits.stripeProPriceId, createdAt), "Pro renewal");
    equal(obj(expectJson(await http.get("/billing/usage", session), 200, "Pro renewed")["storageBudget"], "storage after renewal")["extraGiB"], 10, "staying on Pro keeps extra storage");
    await postStripe(http, subscriptionEvent("customer.subscription.updated", paidOwner.id, customer, sub, "active", 5, serverLimits.stripeEnterprisePriceId, createdAt), "late Enterprise delivery");
    const late = expectJson(await http.get("/billing/usage", session), 200, "Pro after a late plan change");
    equal([late["effectivePlanSlug"], obj(late["storageBudget"], "storage after late plan change")["extraGiB"]], ["pro", 0], "a plan change delivered out of order still ends extra storage");
    const forged = checkoutPayload(user.id, "paid");
    const badSig = await http.send("POST", "/billing/webhook", {
      body: forged,
      contentType: "application/json",
      headers: { "stripe-signature": `t=${Math.floor(Date.now() / 1000)},v1=${"0".repeat(64)}` },
    });
    equal(expectJson(badSig, 400, "forged webhook")["code"], "invalid_signature", "invalid_signature");
    const unpaid = checkoutPayload(user.id, "unpaid");
    expectJson(await http.send("POST", "/billing/webhook", { body: unpaid, contentType: "application/json", headers: { "stripe-signature": signStripe(unpaid) } }), 200, "unpaid webhook");
    const padded = JSON.stringify({ ...(JSON.parse(unpaid) as JsonObject), id: `evt_wide_${randomUUID()}`, padding: "p".repeat(200_000) });
    const unannounced = await fetch(`${http.baseUrl}/billing/webhook`, {
      method: "POST",
      headers: { "content-type": "application/json", "stripe-signature": signStripe(padded) },
      body: new Blob([padded]).stream(),
    });
    equal(unannounced.status, 200, `a signed webhook of 200 KB without a stated length: ${(await unannounced.text()).slice(0, 200)}`);
    equal(expectJson(await http.get("/billing/subscription", { token: user.token }), 200, "sub after unpaid")["planSlug"], "free", "stays free on unpaid");
    const paid = checkoutPayload(user.id, "paid");
    const delivery = { body: paid, contentType: "application/json", headers: { "stripe-signature": signStripe(paid) } };
    const receipts = await Promise.all([http.send("POST", "/billing/webhook", delivery), http.send("POST", "/billing/webhook", delivery)]);
    equal(receipts.map((r) => expectJson(r, 200, "paid webhook")["duplicate"]).sort(), [false, true], "only one concurrent delivery applies");
    equal(expectJson(await http.get("/billing/subscription", { token: user.token }), 200, "sub after paid")["planSlug"], "pro", "upgrades to pro");
    expectJson(await http.post("/projects", { name: "q2" }, { token: user.token }), 201, "second project after pro upgrade");
  });

  await step("billing: bulk documents and committed transaction items count separately, reads count once", async () => {
    const user = await registerFresh(http, "meter");
    const project = str(expectJson(await http.post("/projects", { name: "meter" }, { token: user.token }), 201, "meter project")["id"], "meter.id");
    const session = { token: user.token };
    const base = `/projects/${project}`;
    const posts = `${base}/databases/main/collections/posts`;
    expectStatus(await http.get(`${base}/keys`, session), 200, "key management is free");
    expectStatus(await http.get(`${base}/buckets`, session), 200, "file management is free");
    expectStatus(await http.post(`${base}/databases`, { name: "main" }, session), 201, "create database");
    expectStatus(await http.post(`${base}/databases/main/collections`, { name: "posts", mode: "Schemaless" }, session), 201, "create collection");
    const key = expectJson(await http.post(`${base}/keys`, { name: "meter" }, session), 201, "create key");
    const auth = { token: str(key["secret"], "key.secret") };
    const documents = ["a", "b", "c"].map(id => ({ id, state: "new", text: id === "b" ? "sample ".repeat(900) : "" }));
    expectStatus(await http.post(`${posts}/bulk/insert`, { documents }, session), 201, "insert three documents");
    expectStatus(await http.get(`${posts}/documents`, session), 200, "one multi-row query");
    const small = await http.get(`${posts}/documents/a`, auth);
    expectStatus(small, 200, "small document read");
    const token = str(small.headers.get("x-terrascale-read-token"), "signed read token");
    const large = `${posts}/documents/b`;
    const fill = await http.get(large, { token, headers: { "accept-encoding": "br" } });
    expectStatus(fill, 200, "compressed cache fill");
    const etag = str(fill.headers.get("etag"), "cache fill ETag");
    expectStatus(await http.get(large, { token, headers: { "if-none-match": etag } }), 304, "origin revalidation");
    expectStatus(await http.get(`${large}?select=state`, auth), 200, "projected document read");
    const update = { where: { state: "new" }, set: { state: "done" } };
    equal(expectJson(await http.post("/databases/main/collections/posts/bulk/update", update, auth), 200, "short route bulk update")["affected"], 3, "three updates");
    equal(expectJson(await http.post(`${posts}/bulk/update`, update, session), 200, "no matches")["affected"], 0, "no updates");
    const operations = ["d", "e"].map(id => ({ op: "Create", collection: "posts", id, data: { state: "new" } }));
    expectStatus(await http.post("/databases/main/transactions", { operations }, auth), 200, "commit two items");
    const conflict = [{ op: "Create", collection: "posts", id: "f", data: { state: "new" } }, ...operations];
    expectStatus(await http.post(`${base}/databases/main/transactions`, { operations: conflict }, session), 409, "rolled-back transaction");
    equal(expectJson(await http.post(`${posts}/bulk/delete`, { where: { state: "done" } }, session), 200, "bulk delete")["affected"], 3, "three deletes");
    const expected = 2 + 5 + 3 * documents.length + operations.length;
    const deadline = Date.now() + 5_000;
    let used = 0;
    while (used < expected && Date.now() < deadline) {
      await new Promise((resolve) => setTimeout(resolve, 250));
      used = Number(expectJson(await http.get(`/projects/${project}/usage`, { token: user.token }), 200, "project usage")["monthlyRequests"]);
    }
    equal(used, expected, "only committed items count, with no bulk or transaction surcharge");
    const account = expectJson(await http.get("/billing/usage", { token: user.token }), 200, "account meter");
    equal(account["monthlyRequests"], used, "account database operations");
    ok(Number(account["monthlyBytesOut"]) > 0, "network traffic reaches account usage");
  });

  await step("billing: owner-only personal projects, lifecycle emails and live account summary", async () => {
    const seen = new Set<string>();
    const owner = await registerFresh(http, "collaboration");
    const checkout = { planSlug: "pro", successUrl: `${http.baseUrl}/app/billing`, cancelUrl: `${http.baseUrl}/app/billing` };
    equal(expectJson(await http.post("/billing/checkout", checkout, { token: owner.token }), 403, "checkout unverified")["code"], "email_unverified", "checkout guard");
    let project = str(expectJson(await http.post("/projects", { name: "personal" }, { token: owner.token }), 201, "collaboration project")["id"], "collaboration.id");
    const invite = (email: string) => http.post(`/projects/${project}/members/invite`, { email, role: "member" }, { token: owner.token });
    const invited = ["a", "b", "c"].map((name) => `invite-${name}-${randomUUID().slice(0, 8)}@example.com`);
    equal(expectJson(await invite(invited[0] ?? ""), 403, "invite unverified")["code"], "email_unverified", "invite guard");
    const verifyToken = linkToken(await waitForMail(ctx.mailDir, owner.email, "Verify", seen), "/verify-email");
    expectJson(await http.post("/auth/verify-email", { token: verifyToken }, { token: owner.token }), 200, "verify collaboration owner email");
    equal(expectJson(await invite(invited[0] ?? ""), 402, "personal invite")["code"], "plan_limit_exceeded", "personal project is owner-only");
    const free = expectJson(await http.get("/auth/me/summary", { token: owner.token }), 200, "summary free");
    equal([free["planSlug"], free["subscriptionStatus"], free["mfaEnabled"], free["ownedProjects"], free["sharedProjects"]], ["free", "active", false, 1, 0], "free summary");
    const customer = `cus_${randomUUID().replaceAll("-", "").slice(0, 14)}`;
    const subscription = `sub_${randomUUID().replaceAll("-", "").slice(0, 14)}`;
    await postStripe(http, subscriptionCreated(owner.id, customer, subscription), "subscription.created webhook");
    billingLink(await waitForMail(ctx.mailDir, owner.email, "Pro plan is active", seen), http.baseUrl);
    const pro = expectJson(await http.get("/auth/me/summary", { token: owner.token }), 200, "summary pro");
    equal([pro["planSlug"], pro["planName"], pro["subscriptionStatus"], pro["cancelAtPeriodEnd"]], ["pro", "Pro", "active", false], "pro summary");
    ok(typeof pro["currentPeriodEnd"] === "string", "pro currentPeriodEnd");
    expectStatus(await invite(invited[0] ?? ""), 402, "Personal Project stays private on Pro");
    project = str(expectJson(await http.post("/projects", { name: "collaboration" }, { token: owner.token }), 201, "team project")["id"], "team.id");
    for (const email of invited) {
      expectJson(await invite(email), 201, `invite ${email}`);
    }
    expectJson(await invite(invited[0] ?? ""), 201, "re-invite replaces the pending invitation");
    const inviteMail = await waitForMail(ctx.mailDir, invited[0] ?? "", "You were invited to collaboration on TerraScale", seen);
    ok(inviteMail.html.includes("collaboration") && inviteMail.text.includes("collaboration"), `${inviteMail.subject}: includes project name`);
    ok(inviteMail.html.includes("member") && inviteMail.text.includes("member"), `${inviteMail.subject}: includes role`);
    ok(
      inviteMail.html.includes(`${http.baseUrl}/invites/accept?token=`) && inviteMail.text.includes(`${http.baseUrl}/invites/accept?token=`),
      `${inviteMail.subject}: links to /invites/accept?token=`,
    );
    ok(inviteMail.html.includes("Accept project invitation"), `${inviteMail.subject}: html includes CTA`);
    const extra = `invite-d-${randomUUID().slice(0, 8)}@example.com`;
    expectJson(await invite(extra), 201, "team invitation after Pro upgrade");
    await postStripe(http, paymentFailed(owner.id, customer, subscription), "invoice.payment_failed webhook");
    await postStripe(http, subscriptionEvent("customer.subscription.updated", owner.id, customer, subscription, "past_due"), "subscription.updated past_due webhook");
    billingLink(await waitForMail(ctx.mailDir, owner.email, "payment failed", seen), http.baseUrl);
    const due = expectJson(await http.get("/auth/me/summary", { token: owner.token }), 200, "summary past_due");
    equal([due["planSlug"], due["subscriptionStatus"]], ["pro", "past_due"], "past_due summary");
    const effectivePlan = async () => expectJson(await http.get("/billing/usage", { token: owner.token }), 200, "effective limits")["effectivePlanSlug"];
    equal(await effectivePlan(), "pro", "payment retries retain Pro limits");
    const shell = await http.get("/app/account", { headers: { cookie: `ts_session=${owner.token}` } });
    expectStatus(shell, 200, "GET /app/account");
    ok(!shell.text.includes('id="ts-plan-badge"') && shell.text.includes('id="ts-past-due"'), "shell renders past_due alert without a top bar plan badge");
    const plan = async (token: string, label: string): Promise<readonly [unknown, unknown]> => {
      const summary = expectJson(await http.get("/billing/subscription", { token }), 200, label);
      return [summary["planSlug"], summary["status"]];
    };
    const event = (type: string, sub: string, status: string, offset: number): Promise<void> =>
      postStripe(http, subscriptionEvent(type, owner.id, customer, sub, status, offset), `${type} ${status} +${offset}`);
    const second = subscriptionId();
    await event("customer.subscription.created", second, "active", 1);
    equal(await plan(owner.token, "duplicate while first is past_due"), ["pro", "active"], "a second paid subscription grants the plan while the first is past_due");
    await event("customer.subscription.deleted", second, "canceled", 2);
    equal(await plan(owner.token, "second cancelled"), ["pro", "past_due"], "cancelling the second leaves the past_due first one");
    await postStripe(http, invoiceEvent("invoice.paid", owner.id, customer, subscription, 3), "first invoice.paid");
    await event("customer.subscription.updated", subscription, "active", 4);
    equal(await plan(owner.token, "first recovered"), ["pro", "active"], "B-1 sequence 1: the recovered subscription grants the plan");
    const third = subscriptionId();
    await event("customer.subscription.created", third, "active", 5);
    await event("customer.subscription.updated", third, "past_due", 6);
    await event("customer.subscription.deleted", subscription, "canceled", 7);
    equal(await plan(owner.token, "first cancelled, third past_due"), ["pro", "past_due"], "only a past_due subscription is left");
    await event("customer.subscription.updated", third, "active", 8);
    equal(await plan(owner.token, "third recovered"), ["pro", "active"], "B-1 sequence 2: the paying account ends on its paid plan");
    await event("customer.subscription.updated", third, "unpaid", 9);
    equal(await effectivePlan(), "free", "unpaid subscription loses paid limits");
    const leaver = await registerFresh(http, "leaver");
    const leaverCustomer = `cus_${randomUUID().replaceAll("-", "").slice(0, 14)}`;
    const leaving = subscriptionId();
    const leaverAt = Math.floor(Date.now() / 1000);
    await postStripe(http, subscriptionEvent("customer.subscription.created", leaver.id, leaverCustomer, leaving, "active", 0, serverLimits.stripeProPriceId, leaverAt), "leaver subscription.created");
    equal(await plan(leaver.token, "leaver paid"), ["pro", "active"], "leaver starts on pro");
    await postStripe(http, subscriptionEvent("customer.subscription.deleted", leaver.id, leaverCustomer, leaving, "canceled", 2, serverLimits.stripeProPriceId, leaverAt), "leaver subscription.deleted first");
    await postStripe(http, subscriptionEvent("customer.subscription.updated", leaver.id, leaverCustomer, leaving, "active", 1, serverLimits.stripeProPriceId, leaverAt), "leaver stale subscription.updated after");
    equal(await plan(leaver.token, "leaver cancelled"), ["free", "active"], "an out-of-order older event never reopens a cancelled subscription");
  });

  await step("billing: multi-provider checkout and webhooks (InfinitePay Pix, Mercado Pago, Polar)", async () => {
    const providerList = arr(expectJson(await http.get("/billing/providers"), 200, "list providers")["items"], "providers.items");
    const providerIds = providerList.map((item) => str(obj(item, "provider")["id"], "provider.id"));
    equal(providerIds, ["polar", "infinitepay", "mercadopago"], "configured payment providers");
    const ipInfo = obj(providerList.find((item) => obj(item, "provider")["id"] === "infinitepay"), "infinitepay provider");
    equal([ipInfo["currency"], ipInfo["supportsPix"], ipInfo["supportsPortal"]], ["brl", true, false], "InfinitePay Pix capabilities");

    const verifyUser = async (prefix: string) => {
      const seenMail = new Set<string>();
      const u = await registerFresh(http, prefix);
      const token = linkToken(await waitForMail(ctx.mailDir, u.email, "Verify", seenMail), "/verify-email");
      expectJson(await http.post("/auth/verify-email", { token }, { token: u.token }), 200, `verify ${prefix}`);
      return u;
    };

    const pixUser = await verifyUser("pix");
    const billingTab = await http.get("/app/_/tabs/billing", { headers: { cookie: `ts_session=${pixUser.token}` } });
    expectStatus(billingTab, 200, "GET /app/_/tabs/billing");
    assertDialogContract(billingTab.text, "billing-upgrade-dialog", { kind: "form", size: "panel" });
    const upgrade = dialogMarkup(billingTab.text, "billing-upgrade-dialog");
    ok(["infinitepay", "mercadopago", "polar"].every((id) => upgrade.includes(`name="provider" value="${id}"`)) && upgrade.includes('name="planSlug" value="hobby"') && upgrade.includes('name="planSlug" value="pro"'), "Upgrade dialog offers each plan and every configured payment method as a choice");
    ok(upgrade.includes("Upgrade your plan") && upgrade.includes("Nothing is charged before you confirm there."), "Upgrade dialog says nothing is charged before the provider page");
    ok(!billingTab.text.includes('value="stripe"'), "unconfigured Stripe never appears as a Billing checkout option");
    const consoleHeaders = { cookie: `ts_session=${pixUser.token}`, origin: http.baseUrl, "datastar-request": "true" };
    const providerDown = await http.form("/app/_/billing/checkout", { planSlug: "pro", provider: "stripe" }, { headers: consoleHeaders });
    expectStatus(providerDown, 200, "console checkout with an unavailable provider");
    ok(providerDown.text.includes("Checkout is unavailable") && providerDown.text.includes("Your plan, limits and payment details are unchanged.") && !providerDown.text.includes("window.location"), "console checkout with an unavailable provider explains that nothing changed and does not leave the page");
    equal(expectJson(await http.get("/billing/subscription", { token: pixUser.token }), 200, "subscription after a failed console checkout")["planSlug"], "free", "a failed console checkout changes no plan");
    const usageTab = await http.get("/app/_/tabs/usage", { headers: { cookie: `ts_session=${pixUser.token}` } });
    expectStatus(usageTab, 200, "GET /app/_/tabs/usage");
    ok(usageTab.text.includes('id="usage-header"') && usageTab.text.includes('id="usage-account-panel"') && usageTab.text.includes('id="usage-guardrails"'), "Usage tab renders header, account quotas, and spending guardrails");
    const setupTab = await http.get("/app/_/tabs/setup", { headers: { cookie: `ts_session=${pixUser.token}` } });
    expectStatus(setupTab, 200, "GET /app/_/tabs/setup");
    ok(setupTab.text.includes('id="setup-provider-hobby"') && setupTab.text.includes("InfinitePay") && setupTab.text.includes("Mercado Pago") && setupTab.text.includes("Polar"), "Setup tab renders multi-provider selector");
    ok(!setupTab.text.includes('value="stripe"'), "unconfigured Stripe never appears as a Setup checkout option");

    equal(expectJson(await http.post("/billing/checkout", {
      planSlug: "hobby",
      provider: "stripe",
      successUrl: `${http.baseUrl}/app/billing?checkout=success`,
      cancelUrl: `${http.baseUrl}/app/billing?checkout=canceled`,
    }, { token: pixUser.token }), 503, "unconfigured Stripe checkout rejected")["code"], "billing_not_configured", "unconfigured provider returns 503");
    equal(expectJson(await http.post("/billing/checkout", {
      planSlug: "hobby",
      provider: "unknown_gateway",
      successUrl: `${http.baseUrl}/app/billing?checkout=success`,
      cancelUrl: `${http.baseUrl}/app/billing?checkout=canceled`,
    }, { token: pixUser.token }), 400, "unknown provider rejected")["code"], "validation_error", "unknown provider returns 400");

    const ipCheckout = expectJson(await http.post("/billing/checkout", {
      planSlug: "hobby",
      provider: "infinitepay",
      successUrl: `${http.baseUrl}/app/billing?checkout=success`,
      cancelUrl: `${http.baseUrl}/app/billing?checkout=canceled`,
    }, { token: pixUser.token }), 200, "InfinitePay Pix checkout");
    equal(ipCheckout["provider"], "infinitepay", "InfinitePay checkout provider");
    ok(str(ipCheckout["url"], "ipCheckout.url").includes("/mock-ip/"), "InfinitePay checkout URL");
    const ipLink = ctx.paymentProviders.lastInfinitePayLink();
    ok(ipLink !== undefined && ipLink.amount === 1800, "InfinitePay link recorded with BRL amount");

    expectJson(await http.send("POST", "/billing/webhook/infinitepay", {
      body: JSON.stringify({ order_nsu: "unknown_order", transaction_nsu: "tx_forged", invoice_slug: "fake", amount: 1800, paid_amount: 1800, capture_method: "pix" }),
      contentType: "application/json",
    }), 400, "forged InfinitePay order_nsu rejected");

    const ipWebhookBody = JSON.stringify({
      order_nsu: ipLink!.orderNsu,
      transaction_nsu: `tx_${randomUUID().replaceAll("-", "")}`,
      invoice_slug: ipLink!.slug,
      amount: ipLink!.amount,
      paid_amount: ipLink!.amount,
      capture_method: "pix",
    });
    equal(expectJson(await http.send("POST", "/billing/webhook/infinitepay", { body: ipWebhookBody, contentType: "application/json" }), 200, "unpaid InfinitePay check ignored")["eventType"], "ignored", "unpaid InfinitePay ignored");
    equal(expectJson(await http.get("/billing/subscription", { token: pixUser.token }), 200, "stays free before payment_check paid")["planSlug"], "free", "stays free until payment_check confirms paid");

    ctx.paymentProviders.markInfinitePayPaid(ipLink!.orderNsu);
    const ipDeliveries = await Promise.all([
      http.send("POST", "/billing/webhook/infinitepay", { body: ipWebhookBody, contentType: "application/json" }),
      http.send("POST", "/billing/webhook/infinitepay", { body: ipWebhookBody, contentType: "application/json" }),
    ]);
    equal(ipDeliveries.map((r) => expectJson(r, 200, "InfinitePay paid webhook")["duplicate"]).sort(), [false, true], "InfinitePay webhook idempotent");
    const pixSub = expectJson(await http.get("/billing/subscription", { token: pixUser.token }), 200, "InfinitePay Hobby subscription");
    equal([pixSub["planSlug"], pixSub["provider"], pixSub["status"], pixSub["supportsPortal"], pixSub["supportsMeteredUsage"], pixSub["cancelAtPeriodEnd"]],
      ["hobby", "infinitepay", "active", false, false, true], "InfinitePay 30-day Pix pass active");
    equal(expectJson(await http.post("/billing/portal", { returnUrl: `${http.baseUrl}/app/billing` }, { token: pixUser.token }), 409, "prepaid Pix has no portal")["code"], "portal_not_supported", "portal_not_supported");
    equal(expectJson(await http.post("/billing/checkout", {
      planSlug: "pro",
      provider: "polar",
      successUrl: `${http.baseUrl}/app/billing?checkout=success`,
      cancelUrl: `${http.baseUrl}/app/billing?checkout=canceled`,
    }, { token: pixUser.token }), 409, "active Pix pass blocks duplicate checkout")["code"], "subscription_exists", "active prepaid pass blocks concurrent checkout");
    const pixBillingTab = await http.get("/app/_/tabs/billing", { headers: { cookie: `ts_session=${pixUser.token}` } });
    expectStatus(pixBillingTab, 200, "GET /app/_/tabs/billing after InfinitePay Pix");
    ok(pixBillingTab.text.includes("InfinitePay (Pix)") && pixBillingTab.text.includes("30-day pass") && !pixBillingTab.text.includes("Manage billing in Stripe"), "Billing UI reflects active InfinitePay Pix 30-day pass without Stripe portal");

    const mpUser = await verifyUser("mp");
    const mpCheckout = expectJson(await http.post("/billing/checkout", {
      planSlug: "pro",
      provider: "mercadopago",
      successUrl: `${http.baseUrl}/app/billing?checkout=success`,
      cancelUrl: `${http.baseUrl}/app/billing?checkout=canceled`,
    }, { token: mpUser.token }), 200, "Mercado Pago checkout");
    equal(mpCheckout["provider"], "mercadopago", "Mercado Pago provider");
    const mpPref = ctx.paymentProviders.lastMercadoPagoPreference();
    ok(mpPref !== undefined && mpPref.amount === 174, "Mercado Pago preference recorded");
    const mpPaymentId = String(Math.floor(100_000_000 + Math.random() * 899_999_999));
    ctx.paymentProviders.registerMercadoPagoPayment(mpPaymentId, mpPref!.externalReference, mpPref!.amount, "BRL", "approved");
    const mpBody = JSON.stringify({ type: "payment", action: "payment.created", data: { id: mpPaymentId } });
    expectJson(await http.send("POST", `/billing/webhook/mercadopago?data.id=${mpPaymentId}&type=payment`, {
      body: mpBody,
      contentType: "application/json",
      headers: { "x-signature": `ts=${Math.floor(Date.now() / 1000)},v1=${"0".repeat(64)}`, "x-request-id": "req-bad" },
    }), 400, "forged Mercado Pago signature rejected");
    const mpTs = String(Math.floor(Date.now() / 1000));
    const mpReqId = `req-${randomUUID().slice(0, 8)}`;
    const mpSig = createHmac("sha256", serverLimits.mercadoPagoWebhookSecret).update(`id:${mpPaymentId};request-id:${mpReqId};ts:${mpTs};`).digest("hex");
    expectJson(await http.send("POST", `/billing/webhook/mercadopago?data.id=${mpPaymentId}&type=payment`, {
      body: mpBody,
      contentType: "application/json",
      headers: { "x-signature": `ts=${mpTs},v1=${mpSig}`, "x-request-id": mpReqId },
    }), 200, "Mercado Pago valid webhook");
    const mpSub = expectJson(await http.get("/billing/subscription", { token: mpUser.token }), 200, "Mercado Pago Pro subscription");
    equal([mpSub["planSlug"], mpSub["provider"], mpSub["status"], mpSub["supportsPortal"]], ["pro", "mercadopago", "active", false], "Mercado Pago Pro pass active");

    const polarUser = await verifyUser("polar");
    const polarCheckout = expectJson(await http.post("/billing/checkout", {
      planSlug: "pro",
      provider: "polar",
      successUrl: `${http.baseUrl}/app/billing?checkout=success`,
      cancelUrl: `${http.baseUrl}/app/billing?checkout=canceled`,
    }, { token: polarUser.token }), 200, "Polar checkout");
    equal(polarCheckout["provider"], "polar", "Polar provider");
    const polarSubId = `sub_polar_${randomUUID().replaceAll("-", "").slice(0, 12)}`;
    const polarCustId = `cust_polar_${randomUUID().replaceAll("-", "").slice(0, 12)}`;
    const signPolar = (webhookId: string, ts: string, body: string): string => {
      const key = Buffer.from(serverLimits.polarWebhookSecret.slice(10), "base64");
      return `v1,${createHmac("sha256", key).update(`${webhookId}.${ts}.${body}`).digest("base64")}`;
    };
    const polarActiveBody = JSON.stringify({
      type: "subscription.active",
      timestamp: new Date().toISOString(),
      data: {
        id: polarSubId,
        status: "active",
        product_id: serverLimits.polarProProductId,
        customer_id: polarCustId,
        current_period_end: new Date(Date.now() + 30 * 86_400_000).toISOString(),
        cancel_at_period_end: false,
        created_at: new Date().toISOString(),
        customer: { id: polarCustId, external_id: polarUser.id },
      },
    });
    const polarTs = String(Math.floor(Date.now() / 1000));
    expectJson(await http.send("POST", "/billing/webhook/polar", {
      body: polarActiveBody,
      contentType: "application/json",
      headers: { "webhook-id": "msg_bad", "webhook-timestamp": polarTs, "webhook-signature": `v1,${Buffer.alloc(32).toString("base64")}` },
    }), 400, "forged Polar webhook rejected");
    const polarMsgId = `msg_${randomUUID().replaceAll("-", "")}`;
    expectJson(await http.send("POST", "/billing/webhook/polar", {
      body: polarActiveBody,
      contentType: "application/json",
      headers: { "webhook-id": polarMsgId, "webhook-timestamp": polarTs, "webhook-signature": signPolar(polarMsgId, polarTs, polarActiveBody) },
    }), 200, "Polar subscription.active webhook");
    const polarSub = expectJson(await http.get("/billing/subscription", { token: polarUser.token }), 200, "Polar Pro subscription");
    equal([polarSub["planSlug"], polarSub["provider"], polarSub["status"], polarSub["supportsPortal"], polarSub["supportsMeteredUsage"]],
      ["pro", "polar", "active", true, false], "Polar Pro active with portal");
    const polarPortal = expectJson(await http.post("/billing/portal", { returnUrl: `${http.baseUrl}/app/billing` }, { token: polarUser.token }), 200, "Polar customer portal");
    ok(str(polarPortal["url"], "polarPortal.url").includes("/mock-polar/portal/"), "Polar portal URL returned");
    const polarRevokeBody = JSON.stringify({
      type: "subscription.revoked",
      timestamp: new Date(Date.now() + 5_000).toISOString(),
      data: {
        id: polarSubId,
        status: "revoked",
        product_id: serverLimits.polarProProductId,
        customer_id: polarCustId,
        customer: { id: polarCustId, external_id: polarUser.id },
      },
    });
    const revokeMsgId = `msg_${randomUUID().replaceAll("-", "")}`;
    expectJson(await http.send("POST", "/billing/webhook/polar", {
      body: polarRevokeBody,
      contentType: "application/json",
      headers: { "webhook-id": revokeMsgId, "webhook-timestamp": polarTs, "webhook-signature": signPolar(revokeMsgId, polarTs, polarRevokeBody) },
    }), 200, "Polar subscription.revoked webhook");
    equal(expectJson(await http.get("/billing/subscription", { token: polarUser.token }), 200, "Polar revoked returns to Free")["planSlug"], "free", "Polar revocation returns to Free");
  });

  await step("billing: payment stability regressions (malformed webhooks, tier ordering, budgets, URLs, quotas)", async () => {
    for (const raw of ["null", "[]", "\"hello\"", "{}", JSON.stringify({ id: "", type: "customer.created" }), "{\"id\":\"evt_dup_a\",\"id\":\"evt_dup_b\",\"type\":\"customer.created\"}"]) {
      expectStatus(await http.send("POST", "/billing/webhook", { body: raw, contentType: "application/json", headers: { "stripe-signature": signStripe(raw) } }), 400, `malformed webhook ${raw.slice(0, 24)}`);
    }
    const overflowInvoiceRaw = JSON.stringify({ id: `evt_${randomUUID().replaceAll("-", "")}`, object: "event", type: "invoice.paid", created: Math.floor(Date.now() / 1000), data: { object: { id: `in_${randomUUID().replaceAll("-", "")}`, object: "invoice", customer: `cus_${randomUUID().replaceAll("-", "")}`, subscription: subscriptionId(), lines: { object: "list", data: [{ type: "subscription", proration: false, period: { end: 253402300800 } }] } } } });
    expectStatus(await http.send("POST", "/billing/webhook", { body: overflowInvoiceRaw, contentType: "application/json", headers: { "stripe-signature": signStripe(overflowInvoiceRaw) } }), 200, "overflow unix timestamp handled cleanly without 500");
    const badUidRaw = JSON.stringify({ id: `evt_${randomUUID().replaceAll("-", "")}`, object: "event", type: "customer.subscription.created", created: Math.floor(Date.now() / 1000), data: { object: { id: subscriptionId(), object: "subscription", customer: `cus_${randomUUID().replaceAll("-", "")}`, status: "active", metadata: { userId: "ab c" }, items: { object: "list", data: [{ price: { id: serverLimits.stripeProPriceId } }] } } } });
    expectStatus(await http.send("POST", "/billing/webhook", { body: badUidRaw, contentType: "application/json", headers: { "stripe-signature": signStripe(badUidRaw) } }), 200, "invalid metadata userId does not 500");
    const nullItemRaw = JSON.stringify({ id: `evt_${randomUUID().replaceAll("-", "")}`, object: "event", type: "customer.subscription.created", created: Math.floor(Date.now() / 1000), data: { object: { id: subscriptionId(), object: "subscription", status: "active", items: { object: "list", data: [null] } } } });
    expectStatus(await http.send("POST", "/billing/webhook", { body: nullItemRaw, contentType: "application/json", headers: { "stripe-signature": signStripe(nullItemRaw) } }), 200, "null item webhook safely ignored without 500");

    const user = await registerFresh(http, "edgepay");
    const session = { token: user.token };
    const verifyToken = linkToken(await waitForMail(ctx.mailDir, user.email, "Verify", new Set<string>()), "/verify-email");
    expectJson(await http.post("/auth/verify-email", { token: verifyToken }, session), 200, "verify edgepay");
    for (const badUrl of [`${http.baseUrl}/app/billing\r\n`, ` ${http.baseUrl}/app/billing `, `http://@127.0.0.1:${new URL(http.baseUrl).port}/app/billing`, `http://127.1:${new URL(http.baseUrl).port}/app/billing`]) {
      expectStatus(await http.post("/billing/checkout", { planSlug: "pro", successUrl: badUrl, cancelUrl: `${http.baseUrl}/app/billing` }, session), 400, `reject malformed redirect ${badUrl}`);
    }

    const cus = `cus_${randomUUID().replaceAll("-", "")}`;
    const baseTs = Math.floor(Date.now() / 1000);
    const emptySub = subscriptionId();
    await postStripe(http, stripeEvent("customer.subscription.created", {
      id: emptySub,
      object: "subscription",
      customer: cus,
      status: "active",
      metadata: { userId: user.id, planSlug: "enterprise" },
      items: { object: "list", data: [] },
    }, 0, baseTs), "empty items subscription");
    equal(expectJson(await http.get("/billing/usage", session), 200, "empty items stays free")["effectivePlanSlug"], "free", "empty items metadata cannot grant enterprise");
    await postStripe(http, stripeEvent("customer.subscription.deleted", {
      id: emptySub,
      object: "subscription",
      customer: cus,
      status: "canceled",
      metadata: { userId: user.id },
      items: { object: "list", data: [] },
    }, 1, baseTs), "cancel empty items subscription");

    const hobbySub = subscriptionId();
    const proSub = subscriptionId();
    await postStripe(http, subscriptionEvent("customer.subscription.created", user.id, cus, hobbySub, "active", 1, serverLimits.stripeHobbyPriceId, baseTs), "activate older hobby");
    await postStripe(http, subscriptionEvent("customer.subscription.created", user.id, cus, proSub, "active", 2, serverLimits.stripeProPriceId, baseTs), "activate newer pro");
    equal(expectJson(await http.get("/billing/usage", session), 200, "duplicate subs highest tier")["effectivePlanSlug"], "pro", "highest tier wins across duplicate active subscriptions");
    expectStatus(await http.post("/billing/storage-budget", { planSlug: "pro", rateCentsPerGiBMonth: 100, extraGiB: 5 }, session), 400, "duplicate live subs cannot authorize unbilled storage");
    const blockedUsage = await http.get("/app/_/tabs/usage", { headers: { cookie: `ts_session=${user.token}` } });
    ok(blockedUsage.text.includes('id="usage-cap-blocked"') && blockedUsage.text.includes('data-reason="multiple_subscriptions"'), "Usage names the reason why no spending cap can be set");

    await postStripe(http, subscriptionEvent("customer.subscription.deleted", user.id, cus, hobbySub, "canceled", 3, serverLimits.stripeHobbyPriceId, baseTs), "cancel duplicate hobby");
    const proUsage = expectJson(await http.get("/billing/usage", session), 200, "single active pro usage");
    const period = str(proUsage["period"], "period");
    expectStatus(await http.post("/billing/storage-budget", { planSlug: "pro", rateCentsPerGiBMonth: 100 }, session), 400, "missing extraGiB rejected");
    expectStatus(await http.post("/billing/request-budget", { period, planSlug: "pro", rateCentsPerMillion: 75 }, session), 400, "missing capCents rejected");
    expectJson(await http.post("/billing/request-budget", { period, planSlug: "pro", rateCentsPerMillion: 75, capCents: 100 }, session), 200, "authorize request budget");
    expectJson(await http.post("/billing/request-budget", { period, planSlug: "pro", rateCentsPerMillion: 75, capCents: 0 }, session), 200, "stop request budget 1");
    expectJson(await http.post("/billing/request-budget", { period, planSlug: "pro", rateCentsPerMillion: 75, capCents: 0 }, session), 200, "stop request budget idempotent");

    await postStripe(http, subscriptionEvent("customer.subscription.deleted", user.id, cus, proSub, "canceled", 4, serverLimits.stripeProPriceId, baseTs), "cancel proSub");
    const proSub2 = subscriptionId();
    await postStripe(http, subscriptionEvent("customer.subscription.created", user.id, cus, proSub2, "active", 5, serverLimits.stripeProPriceId, baseTs), "resub proSub2 same month");
    const afterResub = expectJson(await http.get("/billing/usage", session), 200, "usage after same-month resub");
    equal(obj(afterResub["requestBudget"], "requestBudget after resub")["capCents"], 0, "same-month Pro resub gets clean requestBudget");
    expectJson(await http.post("/billing/request-budget", { period, planSlug: "pro", rateCentsPerMillion: 75, capCents: 75 }, session), 200, "same-month Pro resub can authorize budget");
    expectJson(await http.post("/billing/request-budget", { period, planSlug: "pro", rateCentsPerMillion: 75, capCents: 0 }, session), 200, "stop proSub2 request budget");

    const mailSeen = new Set<string>();
    await postStripe(http, subscriptionEvent("customer.subscription.updated", user.id, cus, proSub2, "unpaid", 6, serverLimits.stripeProPriceId, baseTs), "unpaid sub");
    equal(obj(expectJson(await http.get("/billing/subscription", session), 200, "unpaid sub limits")["limits"], "unpaid limits")["maxProjects"], 1, "unpaid subscription exposes Free effective limits");
    const unpaidMail = await waitForMail(ctx.mailDir, user.email, "plan is paused", mailSeen);
    ok(unpaidMail.text.includes("overdue invoice"), "unpaid email includes overdue invoice guidance");
    const acctUnpaid = await http.get("/app/account", { headers: { cookie: `ts_session=${user.token}` } });
    ok(acctUnpaid.text.includes('id="ts-past-due"'), "unpaid subscription renders PastDueBanner on /app/account");

    await postStripe(http, subscriptionEvent("customer.subscription.updated", user.id, cus, proSub2, "active", 7, serverLimits.stripeProPriceId, baseTs), "recover proSub2");
    expectStatus(await http.post("/billing/request-budget", { period, planSlug: "pro", rateCentsPerMillion: 75, capCents: 200 }, session), 400, "same-subscription unpaid->active cannot bypass one budget per month");
    const legacyPeriodEnd = baseTs + 30 * 86400;
    await postStripe(http, stripeEvent("customer.subscription.updated", {
      id: proSub2,
      object: "subscription",
      customer: cus,
      status: "active",
      current_period_end: legacyPeriodEnd,
      metadata: { userId: user.id, planSlug: "pro" },
      items: { object: "list", data: [{ price: { id: serverLimits.stripeProPriceId } }] },
    }, 8, baseTs), "legacy top-level current_period_end");
    const legacySub = expectJson(await http.get("/billing/subscription", session), 200, "legacy sub period end");
    ok(str(legacySub["currentPeriodEnd"], "legacy currentPeriodEnd").startsWith(new Date(legacyPeriodEnd * 1000).toISOString().slice(0, 10)), "legacy subscription preserves top-level renewal date instead of 1970");
    const p1 = str(expectJson(await http.post("/projects", { name: "edge_personal" }, session), 201, "create personal")["id"], "p1.id");
    expectJson(await http.post("/projects", { name: "edge_team" }, session), 201, "create team");
    await postStripe(http, subscriptionEvent("customer.subscription.deleted", user.id, cus, proSub2, "canceled", 9, serverLimits.stripeProPriceId, baseTs), "downgrade to free");
    expectStatus(await http.delete(`/projects/${p1}`, session), 200, "delete personal on downgraded free");
    equal(expectJson(await http.post("/projects", { name: "edge_bypass" }, session), 402, "personal delete cannot bypass Free project cap")["code"], "plan_limit_exceeded", "project cap holds");
  });
}
