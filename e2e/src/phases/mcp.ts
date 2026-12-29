import { randomUUID } from "node:crypto";
import { arr, equal, field, obj, ok, str, type JsonObject } from "../assert.ts";
import type { Context } from "../context.ts";
import { expectJson, expectStatus } from "../http.ts";
import { linkToken, waitForMail } from "../mail.ts";
import type { Step } from "../runner.ts";

export async function mcpPhase(ctx: Context, step: Step): Promise<void> {
  const { http } = ctx;
  const version = "2026-07-28";
  let token: string | undefined;
  let headers: Record<string, string> = {};
  const rpc = async (method: string, params: JsonObject = {}) => {
    const response = await http.post("/mcp", { jsonrpc: "2.0", id: 7, method, params }, { token, headers });
    const body = expectJson(response, 200, method);
    equal(body.id, 7, "response id");
    equal(response.headers.get("mcp-session-id"), null, "stateless");
    equal(response.headers.get("cache-control"), "no-store", "private response");
    return obj(body.result, method);
  };
  const call = async (name: string, args: JsonObject = {}) => {
    const result = await rpc("tools/call", { name, arguments: args });
    ok(result.isError === false, `${name} failed: ${JSON.stringify(result.structuredContent)}`);
    return obj(result.structuredContent, name);
  };

  await step("stateless discovery, integrity and all 17 tools", async () => {
    for (const method of ["GET", "DELETE"]) {
      const response = await http.send(method, "/mcp");
      expectStatus(response, 405, method);
      equal(response.headers.get("allow"), "POST", "Allow");
      equal(response.headers.get("mcp-protocol-version"), version, "version");
    }
    equal(arr((await rpc("server/discover")).protocolVersions, "versions")[0], version, "primary protocol");
    const request = { jsonrpc: "2.0", id: 1, method: "ping" };
    for (const [name, value, code] of [["Mcp-Method", "tools/list", -32020], ["Mcp-Name", "me", -32020], ["MCP-Protocol-Version", "bad", -32600]] as const) {
      const body = expectJson(await http.post("/mcp", request, { headers: { [name]: value } }), 400, name);
      equal(field(body, "error.code", name), code, name);
    }
    const mismatch = { ...request, params: { _meta: { "io.modelcontextprotocol/protocolVersion": "2025-11-25" } } };
    const conflict = await http.post("/mcp", mismatch, { headers: { "MCP-Protocol-Version": version } });
    equal(field(expectJson(conflict, 400, "version mismatch"), "error.code", "meta"), -32020, "meta mismatch");
    const invalid = await http.send("POST", "/mcp", { body: "{", contentType: "application/json" });
    equal(field(expectJson(invalid, 400, "invalid JSON"), "error.code", "parse"), -32700, "parse");
    equal(field(expectJson(await http.post("/mcp", []), 400, "batch"), "error.code", "batch"), -32600, "invalid request");
    const notified = await http.post("/mcp", { jsonrpc: "2.0", method: "notifications/initialized" });
    expectStatus(notified, 202, "notification");
    equal(notified.text, "", "empty acknowledgement");
    equal(arr((await rpc("tools/list")).tools, "tools").map(t => obj(t, "tool").name),
      [
        "me", "login", "sign_out", "use_context", "inspect", "guide", "search_tools", "describe_tool", "execute",
        "apps_list", "apps_describe", "apps_logs", "apps_metrics", "apps_preview_create", "apps_promote", "apps_rollback", "apps_secrets_list",
      ], "tools");
    equal((await rpc("initialize", { protocolVersion: "2025-11-25" })).protocolVersion, "2025-11-25", "compatibility");
    const paths = obj(expectJson(await http.get("/openapi.json"), 200, "catalog").paths, "paths");
    ok(!Object.hasOwn(paths, "/mcp"), "MCP must not catalog itself");
  });

  await step("authenticate, inspect, discover operations, insert, query and revoke", async () => {
    const { project, key, base } = await ctx.ensureDatabase();
    const collection = "mcpnotes";
    expectJson(await http.post(`${base}/collections`, { name: collection, mode: "Schemaless" }, { token: key.secret }), 201, "create collection");
    equal((await call("me")).authenticated, false, "anonymous");
    const { email, password } = ctx.account;
    token = str((await call("login", { email, password })).token, "session");
    equal((await call("me")).authType, "user", "signed in");
    const context = await call("use_context", { project_id: project.id, database: ctx.databaseName });
    headers = { "X-TerraScale-Project": project.id, "X-TerraScale-Database": ctx.databaseName };
    equal(context.headers, headers, "stateless headers");
    equal(field(await call("inspect", { collection }), "collection.name", "inspect"), collection, "collection");
    equal((await call("guide", { topic: "queries" })).topic, "queries", "topic");
    const hits = arr((await call("search_tools", { query: "create document" })).tools, "search");
    ok(hits.some(t => obj(t, "hit").name === "createProjectDocument"), "project insert found");
    const names = ["createProjectDocument", "queryProjectDocuments"];
    equal(arr((await call("describe_tool", { names })).tools, "descriptions").map(t => obj(t, "tool").name), names, "descriptions");
    const created = await call("execute", { name: names[0], arguments: { path: { collection }, body: { id: "one", title: "Hello" } } });
    equal(created.status, 201, "insert");
    const query = await call("execute", { name: names[1], bookmark: created.bookmark, arguments: { collection, where: { title: "Hello" }, limit: 1 } });
    equal(arr(field(query, "data.items", "query"), "items").map(t => obj(t, "document").id), ["one"], "round trip");
    const refused = await rpc("tools/call", { name: "execute", arguments: { name: "getProjectDocument", arguments: { collection, id: "../mcp" } } });
    equal(refused.isError, true, "invalid path rejected");
    equal((await call("sign_out")).signedOut, true, "signed out");
    equal((await call("me")).authenticated, false, "session revoked");
  });

  await step("billing checkout, binary objects, content type and natural-language search through execute", async () => {
    const { key } = await ctx.ensureDatabase();
    const email = `mcp-pay-${randomUUID().slice(0, 8)}@example.com`;
    const registered = expectJson(await http.post("/auth/register", { email, password: "correct-horse-battery-staple", name: "MCP Pay" }), 201, "register payer");
    token = str(registered.token, "payer session");
    headers = {};
    const verify = linkToken(await waitForMail(ctx.mailDir, email, "Verify", new Set()), "/verify-email");
    equal((await call("execute", { name: "verifyEmail", arguments: { token: verify } })).status, 200, "verify through MCP");
    const providers = await call("execute", { name: "listProviders" });
    ok(JSON.stringify(providers.data).includes("infinitepay"), "providers listed");
    const checkout = await call("execute", { name: "createCheckout", arguments: {
      planSlug: "hobby", provider: "infinitepay", successUrl: `${http.baseUrl}/app/billing?checkout=success`, cancelUrl: `${http.baseUrl}/app/billing?checkout=canceled`,
    } });
    ok(str(field(checkout, "data.url", "checkout"), "checkout url").includes("/mock-ip/"), "InfinitePay checkout through MCP");
    equal((await call("execute", { name: "getSubscription" })).status, 200, "subscription");
    const refused = await rpc("tools/call", { name: "execute", arguments: { name: "createCheckout", arguments: { planSlug: "hobby", provider: "stripe", successUrl: `${http.baseUrl}/app`, cancelUrl: `${http.baseUrl}/app` } } });
    equal(refused.isError, true, "provider failure is a tool error");
    equal(field(obj(refused.structuredContent, "refused"), "data.code", "refused"), "billing_not_configured", "server error passes through");
    equal(obj(refused.structuredContent, "refused").status, 503, "server status passes through");

    token = key.secret;
    const bucket = `mcp${randomUUID().slice(0, 8)}`;
    equal((await call("execute", { name: "createBucket", arguments: { name: bucket } })).status, 201, "bucket");
    const bytes = Buffer.from([0, 255, 1, 128, 10, 13]);
    const stored = await call("execute", { name: "putObject", body_encoding: "base64", arguments: { path: { bucket, key: "bin/raw.dat" }, body: bytes.toString("base64") } });
    equal(stored.status, 200, "binary upload");
    const loaded = await call("execute", { name: "getObject", arguments: { bucket, key: "bin/raw.dat" } });
    equal([loaded.encoding, loaded.data], ["base64", bytes.toString("base64")], "binary download round trip");
    ok(str(field(loaded, "headers.Content-Type", "content type"), "content type").length > 0, "non-JSON content type exposed");
    const invalid = await rpc("tools/call", { name: "execute", arguments: { name: "getObject", headers: { Cookie: "x" }, arguments: { bucket, key: "bin/raw.dat" } } });
    equal(invalid.isError, true, "only allowlisted request headers are forwarded");
    const upload = arr((await call("search_tools", { query: "how do I upload a file", limit: 3 })).tools, "upload search");
    ok(["putObject", "putProjectObject"].includes(String(obj(upload[0], "first hit").name)), "natural-language search ranks uploads first");
  });
}
