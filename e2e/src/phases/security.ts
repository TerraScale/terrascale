import { equal, ok, str } from "../assert.ts";
import type { Context } from "../context.ts";
import { expectJson, expectStatus } from "../http.ts";
import type { Step } from "../runner.ts";
import { serverLimits } from "../server.ts";
import { registerUser } from "./oauth.ts";

const sprayAddress = "198.51.100.77";
const otherAddress = "198.51.100.78";

export async function securityPhase(ctx: Context, step: Step): Promise<void> {
  const { http } = ctx;
  let token = "";

  await step("bootstrap a cookie-session user", async () => {
    token = (await registerUser(http, "csrf")).token;
  });

  await step("cross-origin cookie POST /projects is blocked (403 csrf_blocked)", async () => {
    const res = await http.post("/projects", { name: "csrf_evil" }, { headers: { cookie: `ts_session=${token}`, origin: "https://evil.example" } });
    equal(expectJson(res, 403, "cross-origin POST /projects")["code"], "csrf_blocked", "csrf code");
    const site = await http.post("/projects", { name: "csrf_site" }, { headers: { cookie: `ts_session=${token}`, "sec-fetch-site": "cross-site" } });
    equal(expectJson(site, 403, "Sec-Fetch-Site cross-site POST /projects")["code"], "csrf_blocked", "sec-fetch-site code");
    const referer = await http.post("/projects", { name: "csrf_ref" }, { headers: { cookie: `ts_session=${token}`, referer: "https://evil.example/page" } });
    equal(expectJson(referer, 403, "cross-origin Referer POST /projects")["code"], "csrf_blocked", "referer code");
  });

  await step("same-origin cookie POST /projects and bearer POST are allowed", async () => {
    const sameOrigin = await http.post("/projects", { name: "csrf_same" }, { headers: { cookie: `ts_session=${token}`, origin: http.baseUrl } });
    equal(expectJson(sameOrigin, 201, "same-origin cookie POST /projects")["name"], "csrf_same", "same-origin project");
    const bearer = await http.post("/projects", { name: "csrf_bearer" }, { token, headers: { origin: "https://evil.example" } });
    expectJson(bearer, 201, "bearer POST /projects ignores Origin");
  });

  await step("social sign-in start validates next/returnUrl as a safe local path", async () => {
    const evil = await http.get("/auth/social/google/start?next=%2F%2Fevil.example", { redirect: "manual" });
    equal(expectJson(evil, 400, "social start next=//evil")["code"], "invalid_return_url", "unsafe next code");
    const evilReturn = await http.get("/auth/social/github/start?returnUrl=https%3A%2F%2Fevil.example", { redirect: "manual" });
    equal(expectJson(evilReturn, 400, "social start returnUrl=https://evil")["code"], "invalid_return_url", "unsafe returnUrl code");
    const safe = await http.get("/auth/social/google/start?next=%2Fapp%2Fprojects", { redirect: "manual" });
    equal(expectJson(safe, 503, "social start next=/app/projects (unconfigured provider)")["code"], "provider_not_configured", "safe next code");
  });

  await step("register rejects passwords longer than 256 characters", async () => {
    const res = await http.post("/auth/register", { email: "long-password@example.com", password: "x".repeat(257), name: "Long" });
    equal(expectJson(res, 400, "POST /auth/register long password")["code"], "validation_error", "long password code");
  });

  await step(`auth rate limiter returns 429 + Retry-After after ${serverLimits.authRateLimitPerMinute} requests per IP`, async () => {
    const attempt = (address: string) =>
      http.post("/auth/login", { email: "nobody@example.com", password: "wrong-password" }, { headers: { "x-forwarded-for": address } });
    const batch = 20;
    for (let sent = 0; sent < serverLimits.authRateLimitPerMinute; sent += batch) {
      const results = await Promise.all(Array.from({ length: Math.min(batch, serverLimits.authRateLimitPerMinute - sent) }, () => attempt(sprayAddress)));
      ok(results.every((res) => res.status === 401), `requests within the limit must reach the handler, got ${results.map((r) => r.status).join(",")}`);
    }
    const limited = await attempt(sprayAddress);
    equal(expectJson(limited, 429, "POST /auth/login over the limit")["code"], "rate_limited", "rate limit code");
    const retryAfter = Number(str(limited.headers.get("retry-after"), "Retry-After"));
    ok(Number.isInteger(retryAfter) && retryAfter >= 1 && retryAfter <= 60, `Retry-After must be 1..60 seconds, got ${retryAfter}`);
    expectStatus(await attempt(otherAddress), 401, "POST /auth/login from another IP is not limited");
  });
}
