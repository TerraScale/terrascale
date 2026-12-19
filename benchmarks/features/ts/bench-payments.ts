import { createHmac, randomUUID } from "node:crypto";
import fs from "node:fs";
import path from "node:path";
import { parseArgs } from "node:util";

type Config = {
  readonly baseUrl: string;
  readonly stripeUrl: string;
  readonly mailDir: string;
  readonly webhookSecret: string;
  readonly proPrice: string;
  readonly hobbyPrice: string;
  readonly iterations: number;
  readonly concurrency: number;
  readonly outPath: string | null;
};

type Account = {
  readonly id: string;
  readonly email: string;
  readonly token: string;
  customerId: string;
  subscriptionId: string;
  eventSeq: number;
};

type HttpResult = { readonly status: number; readonly text: string; readonly json: Record<string, unknown> | null };

type BenchMetric = {
  readonly name: string;
  readonly group: string;
  readonly mode: "sequential" | "concurrent";
  readonly concurrency: number;
  readonly warmup: number;
  readonly iterations: number;
  readonly succeeded: number;
  readonly errors: number;
  readonly totalMs: number;
  readonly opsPerSec: number;
  readonly meanMs: number;
  readonly minMs: number;
  readonly p50Ms: number;
  readonly p95Ms: number;
  readonly p99Ms: number;
  readonly maxMs: number;
  readonly errorSamples?: readonly string[];
};

type BenchReport = {
  readonly suite: "payments-billing";
  readonly startedAt: string;
  readonly finishedAt: string;
  readonly durationMs: number;
  readonly config: Omit<Config, "webhookSecret" | "outPath">;
  readonly results: readonly BenchMetric[];
};

const round = (v: number, places = 3): number => Math.round(v * 10 ** places) / 10 ** places;
const asObj = (v: unknown): Record<string, unknown> | null => (typeof v === "object" && v !== null && !Array.isArray(v) ? (v as Record<string, unknown>) : null);

function parsePosInt(raw: string | undefined, fallback: number, flag: string): number {
  if (raw === undefined) return fallback;
  const n = Number.parseInt(raw, 10);
  if (!Number.isFinite(n) || n < 1) throw new Error(`${flag} must be a positive integer, got '${raw}'`);
  return n;
}

function parseConfig(): Config {
  const { values } = parseArgs({
    args: process.argv.slice(2),
    options: {
      "base-url": { type: "string" },
      "stripe-url": { type: "string" },
      "mail-dir": { type: "string" },
      "webhook-secret": { type: "string" },
      "pro-price": { type: "string" },
      "hobby-price": { type: "string" },
      iterations: { type: "string" },
      concurrency: { type: "string" },
      out: { type: "string" },
    },
    strict: true,
  });
  return {
    baseUrl: (values["base-url"] ?? "http://127.0.0.1:34763").replace(/\/+$/, ""),
    stripeUrl: (values["stripe-url"] ?? "http://127.0.0.1:42403").replace(/\/+$/, ""),
    mailDir: values["mail-dir"] ?? "",
    webhookSecret: values["webhook-secret"] ?? "whsec_terrascale_demo_webhook_secret",
    proPrice: values["pro-price"] ?? "price_terrascale_demo_pro",
    hobbyPrice: values["hobby-price"] ?? "price_terrascale_demo_hobby",
    iterations: parsePosInt(values.iterations, 200, "--iterations"),
    concurrency: parsePosInt(values.concurrency, 8, "--concurrency"),
    outPath: values.out ?? null,
  };
}

function pct(sorted: readonly number[], p: number): number {
  if (sorted.length === 0) return 0;
  return sorted[Math.min(sorted.length - 1, Math.max(0, Math.ceil((p / 100) * sorted.length) - 1))] ?? 0;
}

function splitEvenly(total: number, workers: number): number[] {
  const safe = Math.max(1, workers);
  const base = Math.floor(total / safe);
  const rem = total % safe;
  return Array.from({ length: safe }, (_, i) => base + (i < rem ? 1 : 0));
}

function reqStr(obj: Record<string, unknown> | null, key: string, label: string): string {
  const v = obj?.[key];
  if (typeof v !== "string" || v.length === 0) throw new Error(`${label}: missing string '${key}'`);
  return v;
}

function signStripe(secret: string, payload: string): string {
  const ts = Math.floor(Date.now() / 1000);
  return `t=${ts},v1=${createHmac("sha256", secret).update(`${ts}.${payload}`).digest("hex")}`;
}

function subEvent(type: string, acc: Account, status: string, priceId: string, created: number): string {
  const nowSec = Math.floor(Date.now() / 1000);
  return JSON.stringify({
    id: `evt_${randomUUID().replaceAll("-", "")}`,
    object: "event",
    api_version: "2025-03-31.basil",
    created,
    livemode: false,
    pending_webhooks: 1,
    type,
    data: {
      object: {
        id: acc.subscriptionId,
        object: "subscription",
        customer: acc.customerId,
        status,
        cancel_at_period_end: false,
        metadata: { userId: acc.id },
        items: {
          object: "list",
          data: [{
            id: `si_${randomUUID().replaceAll("-", "").slice(0, 14)}`,
            object: "subscription_item",
            current_period_start: nowSec,
            current_period_end: nowSec + 30 * 86_400,
            price: { id: priceId, object: "price" },
          }],
        },
      },
    },
  });
}

async function req(
  baseUrl: string,
  method: string,
  route: string,
  opts?: { token?: string; body?: unknown; rawBody?: string; headers?: Record<string, string> },
): Promise<HttpResult> {
  const headers: Record<string, string> = { ...(opts?.headers ?? {}) };
  if (opts?.token !== undefined) headers["authorization"] = `Bearer ${opts.token}`;
  let body: string | undefined;
  if (opts?.rawBody !== undefined) {
    body = opts.rawBody;
    headers["content-type"] ??= "application/json";
  } else if (opts?.body !== undefined) {
    body = JSON.stringify(opts.body);
    headers["content-type"] ??= "application/json";
  }
  const response = await fetch(`${baseUrl}${route}`, { method, headers, body });
  const text = await response.text();
  let json: Record<string, unknown> | null = null;
  if (text.length > 0 && (text[0] === "{" || text[0] === "[")) {
    try { json = asObj(JSON.parse(text)); } catch { json = null; }
  }
  return { status: response.status, text, json };
}

function ok(res: HttpResult, status: number, label: string): Record<string, unknown> {
  if (res.status !== status) throw new Error(`${label}: expected ${status}, got ${res.status}: ${res.text.slice(0, 240)}`);
  if (res.json === null) throw new Error(`${label}: non-JSON body: ${res.text.slice(0, 240)}`);
  return res.json;
}

async function waitVerifyToken(mailDir: string, email: string, known: Set<string>, timeoutMs = 8_000): Promise<string> {
  if (mailDir.length === 0) throw new Error("--mail-dir is required for checkout and portal benchmarks");
  const deadline = performance.now() + timeoutMs;
  while (performance.now() < deadline) {
    const fresh = fs.readdirSync(mailDir).filter((f) => f.endsWith(".json") && !known.has(f)).sort();
    for (const file of fresh) {
      let parsed: Record<string, unknown> | null = null;
      try { parsed = asObj(JSON.parse(fs.readFileSync(path.join(mailDir, file), "utf8"))); } catch { continue; }
      known.add(file);
      if (parsed?.["to"] === email && typeof parsed["text"] === "string") {
        const match = /\/verify-email\?token=([A-Za-z0-9_-]+)/.exec(parsed["text"]);
        if (match?.[1] !== undefined) return match[1];
      }
    }
    await new Promise((resolve) => setTimeout(resolve, 20));
  }
  throw new Error(`timed out waiting for verification email to ${email}`);
}

async function registerAcc(cfg: Config, tag: string, label: string, knownMail: Set<string>, verify: boolean): Promise<Account> {
  const email = `benchpay-${label}-${tag}-${randomUUID().slice(0, 6)}@example.com`;
  const body = ok(await req(cfg.baseUrl, "POST", "/auth/register", { body: { email, password: "bench-payments-password-2026!", name: `Bench ${label}` } }), 201, `register ${label}`);
  const id = reqStr(asObj(body["user"]), "id", `register ${label}`);
  const token = reqStr(body, "token", `register ${label}`);
  if (verify) {
    const verifyToken = await waitVerifyToken(cfg.mailDir, email, knownMail);
    ok(await req(cfg.baseUrl, "POST", "/auth/verify-email", { token, body: { token: verifyToken } }), 200, `verify ${label}`);
  }
  return {
    id,
    email,
    token,
    customerId: `cus_${randomUUID().replaceAll("-", "").slice(0, 18)}`,
    subscriptionId: `sub_${randomUUID().replaceAll("-", "").slice(0, 18)}`,
    eventSeq: 0,
  };
}

const postWebhook = (cfg: Config, payload: string): Promise<HttpResult> =>
  req(cfg.baseUrl, "POST", "/billing/webhook", { rawBody: payload, headers: { "stripe-signature": signStripe(cfg.webhookSecret, payload) } });

async function activatePro(cfg: Config, acc: Account, baseTs: number): Promise<void> {
  acc.eventSeq++;
  const body = ok(await postWebhook(cfg, subEvent("customer.subscription.created", acc, "active", cfg.proPrice, baseTs + acc.eventSeq)), 200, `activatePro ${acc.email}`);
  if (body["received"] !== true) throw new Error(`activatePro ${acc.email}: unexpected receipt`);
}

function summarize(
  name: string,
  group: string,
  mode: "sequential" | "concurrent",
  concurrency: number,
  warmup: number,
  iterations: number,
  samples: readonly number[],
  totalMs: number,
  errorSamples: readonly string[],
  errorCount: number,
): BenchMetric {
  const sorted = [...samples].sort((a, b) => a - b);
  const count = sorted.length;
  const meanMs = count === 0 ? 0 : sorted.reduce((acc, v) => acc + v, 0) / count;
  const metric: BenchMetric = {
    name,
    group,
    mode,
    concurrency,
    warmup,
    iterations,
    succeeded: count,
    errors: errorCount,
    totalMs: round(totalMs, 2),
    opsPerSec: round(count / Math.max(totalMs / 1000, 1e-6), 1),
    meanMs: round(meanMs, 3),
    minMs: round(sorted[0] ?? 0, 3),
    p50Ms: round(pct(sorted, 50), 3),
    p95Ms: round(pct(sorted, 95), 3),
    p99Ms: round(pct(sorted, 99), 3),
    maxMs: round(sorted[count - 1] ?? 0, 3),
    ...(errorSamples.length > 0 ? { errorSamples } : {}),
  };
  const errTag = errorCount > 0 ? `  ERR=${errorCount}` : "";
  console.log(
    `  ${group.padEnd(10)} ${name.padEnd(32)} ${String(metric.opsPerSec).padStart(9)} ops/s  mean ${String(metric.meanMs).padStart(7)}ms  p50 ${String(metric.p50Ms).padStart(7)}ms  p95 ${String(metric.p95Ms).padStart(7)}ms  p99 ${String(metric.p99Ms).padStart(7)}ms  max ${String(metric.maxMs).padStart(7)}ms${errTag}`,
  );
  return metric;
}

async function runSeq(name: string, group: string, warmup: number, iterations: number, fn: (i: number) => Promise<void>, beforeEach?: (i: number) => Promise<void>): Promise<BenchMetric> {
  for (let w = 0; w < warmup; w++) {
    if (beforeEach !== undefined) await beforeEach(-1 - w);
    await fn(-1 - w);
  }
  const samples: number[] = [], errs: string[] = [];
  let errCount = 0, totalMs = 0;
  for (let i = 0; i < iterations; i++) {
    if (beforeEach !== undefined) await beforeEach(i);
    const t0 = performance.now();
    try { await fn(i); const dt = performance.now() - t0; samples.push(dt); totalMs += dt; }
    catch (err) { errCount++; if (errs.length < 5) errs.push(err instanceof Error ? err.message : String(err)); }
  }
  return summarize(name, group, "sequential", 1, warmup, iterations, samples, totalMs, errs, errCount);
}

async function runConc(name: string, group: string, warmup: number, iterations: number, concurrency: number, fn: (worker: number, localIdx: number, globalIdx: number) => Promise<void>): Promise<BenchMetric> {
  for (let w = 0; w < warmup; w++) await fn(w % concurrency, -1 - w, -1 - w);
  const shares = splitEvenly(iterations, concurrency);
  const samples: number[] = [], errs: string[] = [];
  let errCount = 0, offset = 0;
  const starts = shares.map((s) => { const cur = offset; offset += s; return cur; });
  const wall0 = performance.now();
  await Promise.all(shares.map(async (share, worker) => {
    const base = starts[worker] ?? 0;
    for (let j = 0; j < share; j++) {
      const t0 = performance.now();
      try { await fn(worker, j, base + j); samples.push(performance.now() - t0); }
      catch (err) { errCount++; if (errs.length < 5) errs.push(err instanceof Error ? err.message : String(err)); }
    }
  }));
  return summarize(name, group, "concurrent", concurrency, warmup, iterations, samples, performance.now() - wall0, errs, errCount);
}

async function runPaired(nameA: string, nameB: string, group: string, warmup: number, iterations: number, fnA: () => Promise<void>, fnB: () => Promise<void>): Promise<[BenchMetric, BenchMetric]> {
  for (let w = 0; w < warmup; w++) { await fnA(); await fnB(); }
  const sA: number[] = [], sB: number[] = [], eA: string[] = [], eB: string[] = [];
  let cA = 0, cB = 0, tA = 0, tB = 0;
  for (let i = 0; i < iterations; i++) {
    const a0 = performance.now();
    try { await fnA(); const dt = performance.now() - a0; sA.push(dt); tA += dt; }
    catch (err) { cA++; if (eA.length < 5) eA.push(err instanceof Error ? err.message : String(err)); }
    const b0 = performance.now();
    try { await fnB(); const dt = performance.now() - b0; sB.push(dt); tB += dt; }
    catch (err) { cB++; if (eB.length < 5) eB.push(err instanceof Error ? err.message : String(err)); }
  }
  return [
    summarize(nameA, group, "sequential", 1, warmup, iterations, sA, tA, eA, cA),
    summarize(nameB, group, "sequential", 1, warmup, iterations, sB, tB, eB, cB),
  ];
}

async function main(): Promise<void> {
  const cfg = parseConfig();
  const startedAt = new Date().toISOString();
  const tStart = performance.now();
  const tag = Date.now().toString(36);
  const baseTs = Math.floor(Date.now() / 1000) - 10_000;
  const knownMail = new Set<string>(cfg.mailDir.length > 0 && fs.existsSync(cfg.mailDir) ? fs.readdirSync(cfg.mailDir) : []);

  await fetch(cfg.stripeUrl).catch((err) => {
    throw new Error(`Stripe emulator unreachable at ${cfg.stripeUrl}: ${err instanceof Error ? err.message : String(err)}`);
  });
  const planProbe = ok(await req(cfg.baseUrl, "GET", "/billing/plans"), 200, "probe /billing/plans");
  if (!Array.isArray(planProbe["items"]) || planProbe["items"].length < 4) throw new Error("probe /billing/plans returned < 4 plans");

  console.log(`TerraScale Payments & Billing Benchmark (iterations=${cfg.iterations}, concurrency=${cfg.concurrency})`);
  console.log(`  server=${cfg.baseUrl}  stripe=${cfg.stripeUrl}`);

  const results: BenchMetric[] = [];
  const warmSmall = Math.min(5, cfg.iterations);
  const warmMed = Math.min(10, cfg.iterations);
  const whIters = Math.min(cfg.iterations, 150);
  const freshIters = Math.min(cfg.iterations, 40);
  const redirectUrl = `${cfg.baseUrl}/app/billing`;

  results.push(await runConc("plans_list_concurrent", "catalog", Math.min(16, cfg.iterations), cfg.iterations, cfg.concurrency, async () => {
    const body = ok(await req(cfg.baseUrl, "GET", "/billing/plans"), 200, "GET /billing/plans");
    if (!Array.isArray(body["items"]) || body["items"].length < 4) throw new Error("unexpected plan catalog");
  }));

  const subAcc = await registerAcc(cfg, tag, "sub", knownMail, false);
  await activatePro(cfg, subAcc, baseTs);
  const invAcc = await registerAcc(cfg, tag, "inv", knownMail, true);
  let invStep = 0;

  results.push(await runSeq("subscription_get_cached", "sub", warmMed, cfg.iterations, async () => {
    const body = ok(await req(cfg.baseUrl, "GET", "/billing/subscription", { token: subAcc.token }), 200, "GET /billing/subscription");
    if (body["planSlug"] !== "pro") throw new Error(`expected pro, got ${String(body["planSlug"])}`);
  }));

  results.push(await runSeq(
    "subscription_get_cold",
    "sub",
    warmSmall,
    cfg.iterations,
    async () => {
      const body = ok(await req(cfg.baseUrl, "GET", "/billing/subscription", { token: subAcc.token }), 200, "GET /billing/subscription cold");
      if (body["planSlug"] !== "pro") throw new Error(`expected pro, got ${String(body["planSlug"])}`);
    },
    async () => {
      const planSlug = invStep++ % 2 === 0 ? "pro" : "hobby";
      ok(await req(cfg.baseUrl, "POST", "/billing/checkout", { token: invAcc.token, body: { planSlug, successUrl: redirectUrl, cancelUrl: redirectUrl } }), 200, "invalidate billing cache");
    },
  ));

  const usageAcc = await registerAcc(cfg, tag, "usage", knownMail, false);
  await activatePro(cfg, usageAcc, baseTs);
  const usageProj = reqStr(ok(await req(cfg.baseUrl, "POST", "/projects", { token: usageAcc.token, body: { name: `usage_${tag}` } }), 201, "usage project"), "id", "usage project");
  ok(await req(cfg.baseUrl, "POST", `/projects/${usageProj}/databases`, { token: usageAcc.token, body: { name: "main" } }), 201, "usage db");
  ok(await req(cfg.baseUrl, "POST", `/projects/${usageProj}/databases/main/collections`, { token: usageAcc.token, body: { name: "items", mode: "Schemaless" } }), 201, "usage col");
  for (let d = 0; d < 5; d++) {
    ok(await req(cfg.baseUrl, "POST", `/projects/${usageProj}/databases/main/collections/items/documents`, { token: usageAcc.token, body: { seq: d, kind: "seed" } }), 201, "usage seed");
  }
  const period = reqStr(ok(await req(cfg.baseUrl, "GET", "/billing/usage", { token: usageAcc.token }), 200, "seed usage"), "period", "seed usage");
  ok(await req(cfg.baseUrl, "POST", "/billing/request-budget", { token: usageAcc.token, body: { period, planSlug: "pro", rateCentsPerMillion: 75, capCents: 75 } }), 200, "usage req budget");
  ok(await req(cfg.baseUrl, "POST", "/billing/storage-budget", { token: usageAcc.token, body: { planSlug: "pro", rateCentsPerGiBMonth: 100, extraGiB: 10 } }), 200, "usage storage budget");

  results.push(await runSeq("usage_get_pro", "usage", warmSmall, cfg.iterations, async () => {
    const body = ok(await req(cfg.baseUrl, "GET", "/billing/usage", { token: usageAcc.token }), 200, "GET /billing/usage");
    if (body["effectivePlanSlug"] !== "pro" || body["requestBudget"] === null || body["storageBudget"] === null) throw new Error("unexpected Pro usage payload");
  }));

  const whDupAcc = await registerAcc(cfg, tag, "whdup", knownMail, false);
  await activatePro(cfg, whDupAcc, baseTs);
  whDupAcc.eventSeq++;
  const dupPayload = subEvent("customer.subscription.updated", whDupAcc, "active", cfg.proPrice, baseTs + whDupAcc.eventSeq);
  ok(await postWebhook(cfg, dupPayload), 200, "seed duplicate webhook");

  results.push(await runSeq("webhook_duplicate_idempotent", "webhook", Math.min(5, whIters), whIters, async () => {
    const body = ok(await postWebhook(cfg, dupPayload), 200, "POST /billing/webhook duplicate");
    if (body["duplicate"] !== true) throw new Error(`expected duplicate=true, got ${String(body["duplicate"])}`);
  }));

  const whTransAcc = await registerAcc(cfg, tag, "whtrans", knownMail, false);
  await activatePro(cfg, whTransAcc, baseTs);

  results.push(await runSeq("webhook_subscription_transition", "webhook", Math.min(5, whIters), whIters, async () => {
    whTransAcc.eventSeq++;
    const body = ok(await postWebhook(cfg, subEvent("customer.subscription.updated", whTransAcc, whTransAcc.eventSeq % 2 === 0 ? "active" : "past_due", cfg.proPrice, baseTs + whTransAcc.eventSeq)), 200, "POST /billing/webhook transition");
    if (body["duplicate"] !== false) throw new Error(`expected duplicate=false, got ${String(body["duplicate"])}`);
  }));

  const burstAccs: Account[] = [];
  for (let w = 0; w < cfg.concurrency; w++) {
    const acc = await registerAcc(cfg, tag, `whb${w}`, knownMail, false);
    await activatePro(cfg, acc, baseTs);
    burstAccs.push(acc);
  }

  results.push(await runConc("webhook_concurrent_burst", "webhook", Math.min(cfg.concurrency, whIters), whIters, cfg.concurrency, async (worker) => {
    const acc = burstAccs[worker];
    if (acc === undefined) throw new Error(`missing burst account ${worker}`);
    acc.eventSeq++;
    const body = ok(await postWebhook(cfg, subEvent("customer.subscription.updated", acc, acc.eventSeq % 2 === 0 ? "active" : "past_due", cfg.proPrice, baseTs + acc.eventSeq)), 200, "POST /billing/webhook burst");
    if (body["duplicate"] !== false) throw new Error(`expected duplicate=false, got ${String(body["duplicate"])}`);
  }));

  const reuseAcc = await registerAcc(cfg, tag, "ckreuse", knownMail, true);
  const reusedSid = reqStr(ok(await req(cfg.baseUrl, "POST", "/billing/checkout", { token: reuseAcc.token, body: { planSlug: "pro", successUrl: redirectUrl, cancelUrl: redirectUrl } }), 200, "seed checkout reuse"), "sessionId", "seed checkout reuse");

  results.push(await runSeq("checkout_session_reuse", "checkout", Math.min(3, cfg.iterations), cfg.iterations, async () => {
    const body = ok(await req(cfg.baseUrl, "POST", "/billing/checkout", { token: reuseAcc.token, body: { planSlug: "pro", successUrl: redirectUrl, cancelUrl: redirectUrl } }), 200, "POST /billing/checkout reuse");
    if (body["sessionId"] !== reusedSid) throw new Error(`expected reused session ${reusedSid}, got ${String(body["sessionId"])}`);
  }));

  const switchAcc = await registerAcc(cfg, tag, "ckswitch", knownMail, true);
  let switchStep = 0;
  let lastSid = "";

  results.push(await runSeq("checkout_plan_switch", "checkout", Math.min(2, cfg.iterations), cfg.iterations, async () => {
    const planSlug = switchStep++ % 2 === 0 ? "pro" : "hobby";
    const body = ok(await req(cfg.baseUrl, "POST", "/billing/checkout", { token: switchAcc.token, body: { planSlug, successUrl: redirectUrl, cancelUrl: redirectUrl } }), 200, "POST /billing/checkout switch");
    const sid = reqStr(body, "sessionId", "checkout switch");
    if (sid === lastSid) throw new Error(`expected new session on plan switch, reused ${sid}`);
    lastSid = sid;
  }));

  const portalAcc = await registerAcc(cfg, tag, "portal", knownMail, true);
  ok(await req(cfg.baseUrl, "POST", "/billing/checkout", { token: portalAcc.token, body: { planSlug: "pro", successUrl: redirectUrl, cancelUrl: redirectUrl } }), 200, "seed portal customer");

  results.push(await runSeq("portal_session_create", "portal", Math.min(3, cfg.iterations), cfg.iterations, async () => {
    const body = ok(await req(cfg.baseUrl, "POST", "/billing/portal", { token: portalAcc.token, body: { returnUrl: redirectUrl } }), 200, "POST /billing/portal");
    reqStr(body, "url", "portal response");
  }));

  const idemAcc = await registerAcc(cfg, tag, "rbidem", knownMail, false);
  await activatePro(cfg, idemAcc, baseTs);
  ok(await req(cfg.baseUrl, "POST", "/billing/request-budget", { token: idemAcc.token, body: { period, planSlug: "pro", rateCentsPerMillion: 75, capCents: 75 } }), 200, "seed idempotent budget");

  results.push(await runSeq("request_budget_idempotent", "budgets", warmSmall, cfg.iterations, async () => {
    const body = ok(await req(cfg.baseUrl, "POST", "/billing/request-budget", { token: idemAcc.token, body: { period, planSlug: "pro", rateCentsPerMillion: 75, capCents: 75 } }), 200, "POST /billing/request-budget idempotent");
    if (body["capCents"] !== 75) throw new Error(`expected capCents=75, got ${String(body["capCents"])}`);
  }));

  const freshWarm = Math.min(3, freshIters);
  const freshTotal = freshWarm + freshIters;
  const freshAccs: Account[] = [];
  for (let start = 0; start < freshTotal; start += 8) {
    const batch = Array.from({ length: Math.min(8, freshTotal - start) }, (_, j) => start + j);
    const created = await Promise.all(batch.map(async (idx) => {
      const acc = await registerAcc(cfg, tag, `rbf${idx}`, knownMail, false);
      await activatePro(cfg, acc, baseTs);
      ok(await req(cfg.baseUrl, "GET", "/billing/subscription", { token: acc.token }), 200, "warm fresh budget sub");
      return acc;
    }));
    freshAccs.push(...created);
  }

  results.push(await runSeq("request_budget_fresh_set", "budgets", freshWarm, freshIters, async (i) => {
    const acc = freshAccs[i < 0 ? -1 - i : freshWarm + i];
    if (acc === undefined) throw new Error(`missing fresh account for index ${i}`);
    const body = ok(await req(cfg.baseUrl, "POST", "/billing/request-budget", { token: acc.token, body: { period, planSlug: "pro", rateCentsPerMillion: 75, capCents: 75 } }), 200, "POST /billing/request-budget fresh");
    if (body["capCents"] !== 75 || body["requestLimit"] !== 101_000_000) throw new Error(`unexpected fresh budget: ${JSON.stringify(body)}`);
  }));

  const sbAcc = await registerAcc(cfg, tag, "sbudget", knownMail, false);
  await activatePro(cfg, sbAcc, baseTs);
  results.push(...await runPaired(
    "storage_budget_update",
    "storage_budget_revert",
    "budgets",
    Math.min(3, cfg.iterations),
    cfg.iterations,
    async () => {
      const body = ok(await req(cfg.baseUrl, "POST", "/billing/storage-budget", { token: sbAcc.token, body: { planSlug: "pro", rateCentsPerGiBMonth: 100, extraGiB: 10 } }), 200, "storage budget update");
      if (body["extraGiB"] !== 10) throw new Error(`expected extraGiB=10, got ${String(body["extraGiB"])}`);
    },
    async () => {
      const body = ok(await req(cfg.baseUrl, "POST", "/billing/storage-budget", { token: sbAcc.token, body: { planSlug: "pro", rateCentsPerGiBMonth: 100, extraGiB: 0 } }), 200, "storage budget revert");
      if (body["extraGiB"] !== 0) throw new Error(`expected extraGiB=0, got ${String(body["extraGiB"])}`);
    },
  ));

  const dbAcc = await registerAcc(cfg, tag, "dbquota", knownMail, false);
  await activatePro(cfg, dbAcc, baseTs);
  const dbProj = reqStr(ok(await req(cfg.baseUrl, "POST", "/projects", { token: dbAcc.token, body: { name: `db_${tag}` } }), 201, "db project"), "id", "db project");
  ok(await req(cfg.baseUrl, "POST", `/projects/${dbProj}/databases`, { token: dbAcc.token, body: { name: "main" } }), 201, "db main");
  ok(await req(cfg.baseUrl, "POST", `/projects/${dbProj}/databases/main/collections`, { token: dbAcc.token, body: { name: "items", mode: "Schemaless" } }), 201, "db items");
  const apiKey = reqStr(ok(await req(cfg.baseUrl, "POST", `/projects/${dbProj}/keys`, { token: dbAcc.token, body: { name: `bench_${tag}` } }), 201, "db key"), "secret", "db key");
  const docsPath = `/projects/${dbProj}/databases/main/collections/items/documents`;
  const docIds: string[] = [];

  results.push(await runSeq("db_billable_doc_write", "quota_db", warmMed, cfg.iterations, async (i) => {
    const body = ok(await req(cfg.baseUrl, "POST", docsPath, { token: apiKey, body: { seq: i, tag, payload: "billable-quota-write-payload" } }), 201, "POST billable doc");
    const id = reqStr(body, "id", "created doc");
    if (i >= 0) docIds.push(id);
  }));

  results.push(await runSeq("db_billable_doc_read", "quota_db", warmMed, cfg.iterations, async (i) => {
    const id = docIds[Math.abs(i) % docIds.length];
    if (id === undefined) throw new Error("no seeded document id");
    const body = ok(await req(cfg.baseUrl, "GET", `${docsPath}/${id}`, { token: apiKey }), 200, "GET billable doc");
    if (body["id"] !== id) throw new Error(`expected doc ${id}, got ${String(body["id"])}`);
  }));

  results.push(await runConc("db_billable_concurrent_rw", "quota_db", warmMed, cfg.iterations, cfg.concurrency, async (worker, localIdx, globalIdx) => {
    if (localIdx % 2 === 0) {
      const id = docIds[Math.abs(globalIdx) % docIds.length];
      if (id === undefined) throw new Error("no seeded document id");
      ok(await req(cfg.baseUrl, "GET", `${docsPath}/${id}`, { token: apiKey }), 200, "concurrent GET doc");
    } else {
      ok(await req(cfg.baseUrl, "POST", docsPath, { token: apiKey, body: { worker, seq: globalIdx, tag, payload: "concurrent-billable-write" } }), 201, "concurrent POST doc");
    }
  }));

  const report: BenchReport = {
    suite: "payments-billing",
    startedAt,
    finishedAt: new Date().toISOString(),
    durationMs: round(performance.now() - tStart, 2),
    config: { baseUrl: cfg.baseUrl, stripeUrl: cfg.stripeUrl, mailDir: cfg.mailDir, proPrice: cfg.proPrice, hobbyPrice: cfg.hobbyPrice, iterations: cfg.iterations, concurrency: cfg.concurrency },
    results,
  };

  if (cfg.outPath !== null) {
    fs.mkdirSync(path.dirname(cfg.outPath), { recursive: true });
    fs.writeFileSync(cfg.outPath, `${JSON.stringify(report, null, 2)}\n`, "utf8");
    console.log(`Saved report to ${cfg.outPath}`);
  }
  if (results.some((r) => r.errors > 0)) process.exitCode = 1;
}

await main();
