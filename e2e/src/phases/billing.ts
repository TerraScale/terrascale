import { createHmac, randomUUID } from "node:crypto";
import { arr, equal, isObject, ok, str } from "../assert.ts";
import type { Context } from "../context.ts";
import { expectJson, expectJsonAny, type HttpResponse } from "../http.ts";
import type { Step } from "../runner.ts";
import { serverLimits } from "../server.ts";
import { registerUser } from "./oauth.ts";

const stripeId = (prefix: string): string => `${prefix}_${randomUUID().replaceAll("-", "").slice(0, 16)}`;

export const subscriptionEvent = (type: string, userId: string, status: string, subscriptionId: string, customerId: string, planSlug: string): string =>
  JSON.stringify({
    id: stripeId("evt"),
    object: "event",
    api_version: "2025-03-31.basil",
    created: Math.floor(Date.now() / 1000),
    livemode: false,
    pending_webhooks: 1,
    type,
    data: {
      object: {
        id: subscriptionId,
        object: "subscription",
        customer: customerId,
        status,
        cancel_at_period_end: false,
        metadata: { userId, planSlug },
      },
    },
  });

export const checkoutEvent = (userId: string, paymentStatus: string, subscriptionId = stripeId("sub"), customerId = stripeId("cus")): string =>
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
        customer: customerId,
        subscription: subscriptionId,
        metadata: { userId, planSlug: "pro" },
      },
    },
  });

export const signature = (payload: string): string => {
  const timestamp = Math.floor(Date.now() / 1000);
  const digest = createHmac("sha256", serverLimits.stripeWebhookSecret).update(`${timestamp}.${payload}`).digest("hex");
  return `t=${timestamp},v1=${digest}`;
};

export async function billingPhase(ctx: Context, step: Step): Promise<void> {
  const { http } = ctx;
  const postWebhook = async (payload: string, label: string): Promise<void> => {
    const res = await http.send("POST", "/billing/webhook", {
      body: payload,
      contentType: "application/json",
      headers: { "stripe-signature": signature(payload) },
    });
    equal(expectJson(res, 200, label)["received"], true, `${label} received`);
  };
  const limitCode = (res: HttpResponse, label: string): void =>
    equal(expectJson(res, 402, label)["code"], "plan_limit_exceeded", `${label} code`);

  await step("GET /billing/plans lists plans", async () => {
    const body = expectJsonAny(await http.get("/billing/plans"), 200, "GET /billing/plans");
    const plans = Array.isArray(body) ? body : arr(isObject(body) ? body["items"] : undefined, "plans.items");
    ok(plans.length > 0, "billing plans must not be empty");
    ok(plans.every(isObject), "every billing plan must be a JSON object");
  });

  await step("GET usage returns JSON for the signed-in account", async () => {
    const session = await ctx.ensureSession();
    const { a } = await ctx.ensureProjects();
    let res = await http.get("/billing/usage", { token: session.token });
    if (res.status === 404) {
      res = await http.get(`/projects/${a.id}/usage`, { token: session.token });
    }
    const body = expectJsonAny(res, 200, "GET usage");
    ok(isObject(body) || Array.isArray(body), "usage must be a JSON object or array");
  });

  await step("Stripe checkout.session.completed activates only when payment_status is paid", async () => {
    const user = await registerUser(http, "billing");
    const subscription = async (label: string) => expectJson(await http.get("/billing/subscription", { token: user.token }), 200, label);
    equal((await subscription("initial subscription"))["planSlug"], "free", "initial plan");
    const post = (payload: string): Promise<HttpResponse> =>
      http.send("POST", "/billing/webhook", { body: payload, contentType: "application/json", headers: { "stripe-signature": signature(payload) } });
    const forged = checkoutEvent(user.id, "paid");
    const rejected = await http.send("POST", "/billing/webhook", {
      body: forged,
      contentType: "application/json",
      headers: { "stripe-signature": `t=${Math.floor(Date.now() / 1000)},v1=${"0".repeat(64)}` },
    });
    equal(expectJson(rejected, 400, "forged webhook signature")["code"], "invalid_signature", "forged signature code");
    for (const status of ["unpaid", "no_payment_required"]) {
      equal(expectJson(await post(checkoutEvent(user.id, status)), 200, `webhook ${status}`)["received"], true, `${status} received`);
      equal((await subscription(`subscription after ${status}`))["planSlug"], "free", `plan after ${status}`);
    }
    equal(expectJson(await post(checkoutEvent(user.id, "paid")), 200, "webhook paid")["received"], true, "paid received");
    const paid = await subscription("subscription after paid");
    equal(paid["planSlug"], "pro", "plan after paid");
    equal(paid["status"], "active", "status after paid");
  });

  await step("Free plan hard caps return 402 plan_limit_exceeded for projects, databases and buckets", async () => {
    const user = await registerUser(http, "quota");
    const projectIds: string[] = [];
    for (const name of ["quota_a", "quota_b", "quota_c"]) {
      projectIds.push(str(expectJson(await http.post("/projects", { name }, { token: user.token }), 201, `POST /projects ${name}`)["id"], `${name}.id`));
    }
    limitCode(await http.post("/projects", { name: "quota_d" }, { token: user.token }), "fourth project");
    const projectId = projectIds[0] ?? "";
    for (const name of ["db_a", "db_b", "db_c"]) {
      expectJson(await http.post(`/projects/${projectId}/databases`, { name }, { token: user.token }), 201, `POST database ${name}`);
    }
    limitCode(await http.post(`/projects/${projectId}/databases`, { name: "db_d" }, { token: user.token }), "fourth database");
    for (const name of ["bk_a", "bk_b", "bk_c"]) {
      expectJson(await http.post(`/projects/${projectId}/buckets`, { name }, { token: user.token }), 201, `POST bucket ${name}`);
    }
    limitCode(await http.post(`/projects/${projectId}/buckets`, { name: "bk_d" }, { token: user.token }), "fourth bucket");
    expectJson(await http.delete(`/projects/${projectIds[2] ?? ""}`, { token: user.token }), 200, "DELETE third project");
    expectJson(await http.post("/projects", { name: "quota_e" }, { token: user.token }), 201, "project after freeing a slot");
  });

  await step("unpaid customer.subscription.created (status incomplete) does not grant paid quotas", async () => {
    const user = await registerUser(http, "incomplete");
    for (const [index, planSlug] of ["scale", "pro"].entries()) {
      await postWebhook(
        subscriptionEvent("customer.subscription.created", user.id, "incomplete", stripeId("sub"), stripeId("cus"), planSlug),
        `incomplete subscription.created ${index}`,
      );
    }
    const subscription = expectJson(await http.get("/billing/subscription", { token: user.token }), 200, "subscription after incomplete");
    equal(subscription["planSlug"], "free", "plan after incomplete subscription");
    equal(subscription["status"], "active", "free status after incomplete subscription");
    for (const name of ["inc_a", "inc_b", "inc_c"]) {
      expectJson(await http.post("/projects", { name }, { token: user.token }), 201, `POST /projects ${name}`);
    }
    limitCode(await http.post("/projects", { name: "inc_d" }, { token: user.token }), "fourth project after incomplete subscription");
  });

  await step("past_due paid subscription falls back to Free quotas until payment recovers", async () => {
    const user = await registerUser(http, "pastdue");
    const subscriptionId = stripeId("sub");
    const customerId = stripeId("cus");
    await postWebhook(checkoutEvent(user.id, "paid", subscriptionId, customerId), "paid checkout");
    const subscription = async (label: string) => expectJson(await http.get("/billing/subscription", { token: user.token }), 200, label);
    equal((await subscription("subscription after paid checkout"))["planSlug"], "pro", "plan after paid checkout");
    for (const name of ["pd_a", "pd_b", "pd_c", "pd_d"]) {
      expectJson(await http.post("/projects", { name }, { token: user.token }), 201, `POST /projects ${name} on pro`);
    }
    await postWebhook(subscriptionEvent("customer.subscription.updated", user.id, "past_due", subscriptionId, customerId, "pro"), "past_due update");
    const pastDue = await subscription("subscription after past_due");
    equal(pastDue["status"], "past_due", "status after past_due");
    limitCode(await http.post("/projects", { name: "pd_e" }, { token: user.token }), "fifth project while past_due");
    await postWebhook(subscriptionEvent("customer.subscription.updated", user.id, "active", subscriptionId, customerId, "pro"), "active update");
    const recovered = await subscription("subscription after recovery");
    equal(recovered["planSlug"], "pro", "plan after recovery");
    equal(recovered["status"], "active", "status after recovery");
    expectJson(await http.post("/projects", { name: "pd_e" }, { token: user.token }), 201, "fifth project after recovery");
  });
}
