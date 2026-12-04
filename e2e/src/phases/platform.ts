import { arr, equal, isObject, obj, ok, str } from "../assert.ts";
import type { Context } from "../context.ts";
import { expectJson, expectJsonAny, expectStatus } from "../http.ts";
import type { Step } from "../runner.ts";
import { serverIdentity } from "../server.ts";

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
}
