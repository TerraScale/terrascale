import { arr, isObject, ok } from "../assert.ts";
import type { Context } from "../context.ts";
import { expectJsonAny } from "../http.ts";
import type { Step } from "../runner.ts";

export async function billingPhase(ctx: Context, step: Step): Promise<void> {
  const { http } = ctx;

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
}
