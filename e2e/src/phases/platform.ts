import { randomUUID } from "node:crypto";
import { arr, equal, isObject, obj, ok, str } from "../assert.ts";
import type { Context } from "../context.ts";
import { expectJson, expectJsonAny, expectStatus } from "../http.ts";
import type { Step } from "../runner.ts";
import { serverIdentity } from "../server.ts";

const requestIdPattern = /^[0-7][0-9A-HJKMNP-TV-Z]{25}$/;

const requestIdOf = (headers: Headers, label: string): string => {
  const id = headers.get("x-request-id") ?? "";
  ok(requestIdPattern.test(id), `${label}: X-Request-ID must be a ULID but got '${id}'`);
  return id;
};

const sessionCookie = (headers: Headers, label: string): string => {
  const cookie = headers.getSetCookie().find((value) => value.startsWith("ts_session="));
  ok(cookie !== undefined, `${label}: expected a ts_session cookie`);
  return cookie.toLowerCase();
};

export async function platformPhase(ctx: Context, step: Step): Promise<void> {
  const { http } = ctx;

  await step("GET /health returns ok with region and node", async () => {
    const body = expectJson(await http.get("/health"), 200, "GET /health");
    equal(body, { status: "ok", region: serverIdentity.region, node: serverIdentity.node }, "health body");
  });

  await step("GET /ready returns ready with region and node", async () => {
    const body = expectJson(await http.get("/ready"), 200, "GET /ready");
    equal(body, { status: "ready", region: serverIdentity.region, node: serverIdentity.node }, "ready body");
  });

  await step("GET /discovery describes the service, regions and endpoints", async () => {
    const body = expectJson(await http.get("/discovery"), 200, "GET /discovery");
    equal(body["service"], "terrascale", "discovery.service");
    equal(body["region"], serverIdentity.region, "discovery.region");
    equal(body["node"], serverIdentity.node, "discovery.node");
    equal(body["publicUrl"], http.baseUrl, "discovery.publicUrl");
    const regions = arr(body["regions"], "discovery.regions");
    ok(regions.length > 0, "discovery.regions must not be empty");
    const endpoints = obj(body["endpoints"], "discovery.endpoints");
    equal(endpoints["auth"], `${http.baseUrl}/auth`, "discovery.endpoints.auth");
    equal(endpoints["projects"], `${http.baseUrl}/projects`, "discovery.endpoints.projects");
    equal(endpoints["discovery"], `${http.baseUrl}/discovery`, "discovery.endpoints.discovery");
    ok(str(endpoints["docs"], "discovery.endpoints.docs").startsWith(http.baseUrl), "discovery.endpoints.docs must be under publicUrl");
  });

  await step("GET /regions lists the local healthy region", async () => {
    const regions = arr(expectJsonAny(await http.get("/regions"), 200, "GET /regions"), "regions");
    ok(regions.length > 0, "regions must not be empty");
    const local = regions.find((r) => isObject(r) && r["region"] === serverIdentity.region);
    ok(local !== undefined, `regions must include ${serverIdentity.region}`);
    const region = obj(local, "local region");
    equal(region["status"], "healthy", "local region status");
    equal(region["url"], http.baseUrl, "local region url");
  });

  await step("GET /api/docs serves the API reference", async () => {
    const res = await http.get("/api/docs");
    expectStatus(res, 200, "GET /api/docs");
    ok(res.text.length > 0, "API docs body must not be empty");
  });

  await step("every response carries a unique server-issued X-Request-ID", async () => {
    const first = await http.get("/health");
    expectStatus(first, 200, "GET /health");
    const second = await http.get("/health");
    expectStatus(second, 200, "GET /health again");
    ok(requestIdOf(first.headers, "first /health") !== requestIdOf(second.headers, "second /health"), "each request must get a distinct X-Request-ID");
    const denied = await http.get("/projects");
    expectStatus(denied, 401, "GET /projects without credentials");
    requestIdOf(denied.headers, "401 /projects");
  });

  await step("an unproven client X-Request-ID is replaced and the proof header never echoes", async () => {
    const spoofed = "01ARZ3NDEKTSV4RRFFQ69G5FAV";
    const res = await http.get("/health", { headers: { "x-request-id": spoofed, "x-terrascale-request-proof": "0".repeat(64) } });
    expectStatus(res, 200, "GET /health with spoofed X-Request-ID");
    ok(requestIdOf(res.headers, "spoofed /health") !== spoofed, "an unproven client X-Request-ID must be replaced");
    equal(res.headers.get("x-terrascale-request-proof"), null, "X-TerraScale-Request-Proof must never be echoed");
  });

  await step("X-Forwarded-Proto https from the edge proxy marks the session cookie Secure", async () => {
    const suffix = randomUUID().slice(0, 8);
    const password = "correct-horse-battery-staple";
    const proxied = await http.post(
      "/auth/register",
      { email: `edge-${suffix}@example.com`, password, name: "Edge Runner" },
      { headers: { "x-forwarded-proto": "https", "x-forwarded-for": "203.0.113.7" } },
    );
    expectJson(proxied, 201, "POST /auth/register via https proxy");
    requestIdOf(proxied.headers, "proxied register");
    ok(sessionCookie(proxied.headers, "proxied register").includes("; secure"), "session cookie must be Secure behind an https proxy");
    const direct = await http.post("/auth/register", { email: `edge-direct-${suffix}@example.com`, password, name: "Edge Runner" });
    expectJson(direct, 201, "POST /auth/register over plain http");
    ok(!sessionCookie(direct.headers, "direct register").includes("; secure"), "session cookie must not be Secure over plain http");
  });
}
