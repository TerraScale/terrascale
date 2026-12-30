import { equal, obj, ok, str } from "../assert.ts";
import type { Context } from "../context.ts";
import { expectJson, expectStatus } from "../http.ts";
import type { Step } from "../runner.ts";
import { buildWasmFixture, deployWasmRelease, parseJsonReply, sendToApp, withWasmMarker } from "../wasm-fixtures.ts";
import { waitForRoute, writeRouteFile } from "./wasm-apps.ts";

export async function wasmInstancesPhase(ctx: Context, step: Step): Promise<void> {
  await step("long-lived instances isolate tenants and save counters on a live deploy", async () => {
    const { http } = ctx;
    const { token } = await ctx.ensurePlatformOwner();
    const project = expectJson(await http.post("/projects", { name: "instances" }, { token }), 201, "create instances project");
    const projectId = str(project["id"], "project id");
    const root = `/projects/${projectId}`;
    expectStatus(await http.post(`${root}/databases`, { name: "state" }, { token }), 201, "create state database");
    expectStatus(await http.post(`${root}/databases/state/collections`, {
      name: "stops", mode: "Hybrid",
      fields: [{ name: "tenant_id", type: "Text", required: true }],
      indexes: [{ name: "by_tenant", fields: ["tenant_id"] }],
    }, { token }), 201, "create app collection");
    expectStatus(await http.send("PUT", `${root}/tenancy`, {
      token, json: { types: [{ key: "org", label: "Organization", fields: [], databases: [] }] },
    }), 200, "configure tenancy");
    for (const slug of ["alpha", "beta"]) {
      expectStatus(await http.post(`${root}/tenants`, { type: "org", displayName: slug, externalId: slug, slug }, { token }), 200, "create tenant");
    }
    const route = { host: "*.counter.example", path: "/", tenant: "subdomain" };
    const manifest = {
      abi: 2, name: "counter", wire: "json", instances: "long-lived", tenancy: { required: true },
      databases: { main: { name: "state", scope: "tenant", tenantField: "tenant_id", access: "write" } },
      routes: [route],
    };
    const { bytes } = await buildWasmFixture("ts");
    const deploy = (module: Buffer) => deployWasmRelease(http, token, projectId, "counter", module, manifest);
    const first = await deploy(bytes);
    const alpha = new URL("http://alpha.counter.example");
    const beta = new URL("http://beta.counter.example");
    const read = async (host: URL) => parseJsonReply(await sendToApp(http.baseUrl, host, "GET", "/counter"), 200, "counter under traffic");
    await writeRouteFile(ctx.dataDir, [{ ...route, projectId, app: "counter" }]);
    try {
      await waitForRoute(http.baseUrl, alpha, "/health", first.version);
      const a = await read(alpha);
      const b = await read(beta);
      equal([a["visits"], b["visits"], (await read(alpha))["visits"]], [1, 1, 2], "independent counters");
      const instance = (value: typeof a) => str(obj(value["instance"], "instance")["id"], "instance id");
      ok(instance(a) !== instance(b), "tenant instances must differ");
      let deploying = true;
      const versions: unknown[] = [];
      const servedBy: string[] = [];
      const traffic = async () => {
        do {
          const reply = await read(alpha);
          versions.push(reply["version"]);
          servedBy.push(instance(reply));
          await new Promise(resolve => setTimeout(resolve, 20));
        } while (deploying);
      };
      const [next] = await Promise.all([deploy(withWasmMarker(bytes, "v2")).finally(() => { deploying = false; }), traffic()]);
      ok(next.version !== first.version && versions.every(v => v === first.version || v === next.version), "only known releases served");
      equal((await read(alpha))["version"], next.version, "new traffic moves to v2");
      for (const [host, id, visits] of [[alpha, instance(a), 2 + servedBy.filter(id => id === instance(a)).length], [beta, instance(b), 1]] as const) {
        const deadline = Date.now() + 5000;
        for (;;) {
          const reply = await sendToApp(http.baseUrl, host, "GET", `/db?collection=stops&id=${id}`);
          if ((reply.status === 404 || (reply.status === 200 && parseJsonReply(reply, 200, "on_stop saved state")["result"] === null)) && Date.now() < deadline) {
            await new Promise(resolve => setTimeout(resolve, 50));
            continue;
          }
          const saved = obj(parseJsonReply(reply, 200, "on_stop saved state")["result"], "saved document");
          const data = obj(saved["data"], "saved counter");
          equal([data["reason"], data["visits"]], ["deploy", visits], "on_stop persisted final tenant counter");
          break;
        }
      }
    } finally {
      await writeRouteFile(ctx.dataDir, []);
    }
  });
}
