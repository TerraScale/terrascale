import type { Context } from "../context.ts";
import type { Step } from "../runner.ts";
import { accountLifecycleSteps, paginationBillingSteps, projectKeySteps } from "./hardening-account.ts";
import { realtimeScopeSteps, tieringDiscoverySteps, webhookSteps } from "./hardening-events.ts";
import { filesHttpSteps, limitsHeadersSteps } from "./hardening-files.ts";
import { signoffSteps } from "./hardening-signoff.ts";

export async function hardeningOpsPhase(ctx: Context, step: Step): Promise<void> {
  await webhookSteps(ctx.http, step);
  await realtimeScopeSteps(ctx.http, step);
  await tieringDiscoverySteps(ctx.http, step);
  await filesHttpSteps(ctx.http, step);
  await limitsHeadersSteps(ctx.http, step);
  await accountLifecycleSteps(ctx.http, step);
  await projectKeySteps(ctx.http, step);
  await paginationBillingSteps(ctx.http, step);
  await signoffSteps(ctx, step);
}
