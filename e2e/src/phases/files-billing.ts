import { createHash, createHmac, randomUUID } from "node:crypto";
import fs from "node:fs";
import path from "node:path";
import { equal, ok, str } from "../assert.ts";
import type { Context } from "../context.ts";
import { expectJson, expectStatus, type HttpClient } from "../http.ts";
import type { Step } from "../runner.ts";
import { serverLimits } from "../server.ts";

const registerFresh = async (http: HttpClient, prefix: string): Promise<{ readonly id: string; readonly token: string }> => {
  const email = `${prefix}-${randomUUID().slice(0, 8)}@example.com`;
  const body = expectJson(await http.post("/auth/register", { email, password: "correct-horse-battery-staple", name: prefix }), 201, `register ${prefix}`);
  const user = body["user"] as { readonly id?: unknown };
  return { id: str(user.id, `${prefix}.user.id`), token: str(body["token"], `${prefix}.token`) };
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
    equal(downloaded.headers.get("content-security-policy"), "sandbox", "sandbox CSP");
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
    const escaped = fs.readdirSync(ctx.dataDir, { recursive: true, encoding: "utf8" }).filter((entry) => path.basename(entry).includes("escape"));
    equal(escaped, [], "no escaped files");
  });

  await step("billing: Free plan hard cap (402) and Stripe webhook activation guard", async () => {
    const user = await registerFresh(http, "billing");
    for (const name of ["q1", "q2", "q3"]) {
      expectJson(await http.post("/projects", { name }, { token: user.token }), 201, `POST project ${name}`);
    }
    equal(expectJson(await http.post("/projects", { name: "q4" }, { token: user.token }), 402, "fourth project")["code"], "plan_limit_exceeded", "402 code");
    const forged = checkoutPayload(user.id, "paid");
    const badSig = await http.send("POST", "/billing/webhook", {
      body: forged,
      contentType: "application/json",
      headers: { "stripe-signature": `t=${Math.floor(Date.now() / 1000)},v1=${"0".repeat(64)}` },
    });
    equal(expectJson(badSig, 400, "forged webhook")["code"], "invalid_signature", "invalid_signature");
    const unpaid = checkoutPayload(user.id, "unpaid");
    expectJson(await http.send("POST", "/billing/webhook", { body: unpaid, contentType: "application/json", headers: { "stripe-signature": signStripe(unpaid) } }), 200, "unpaid webhook");
    equal(expectJson(await http.get("/billing/subscription", { token: user.token }), 200, "sub after unpaid")["planSlug"], "free", "stays free on unpaid");
    const paid = checkoutPayload(user.id, "paid");
    expectJson(await http.send("POST", "/billing/webhook", { body: paid, contentType: "application/json", headers: { "stripe-signature": signStripe(paid) } }), 200, "paid webhook");
    equal(expectJson(await http.get("/billing/subscription", { token: user.token }), 200, "sub after paid")["planSlug"], "pro", "upgrades to pro");
    expectJson(await http.post("/projects", { name: "q4" }, { token: user.token }), 201, "fourth project after pro upgrade");
  });
}
