import { arr, equal, obj, ok, str } from "./assert.ts";
import { expectJson, expectStatus, type HttpClient } from "./http.ts";

export async function checkInternalProjects(
  pub: HttpClient,
  internal: HttpClient,
  peerAuth: Record<string, string>,
  ownerEmail: string,
  ownerToken: string,
): Promise<void> {
  const headers = { ...peerAuth, "X-TerraScale-Operator": "deploy-01" };
  expectStatus(await pub.get("/internal/projects", { headers }), 404, "public port hides internal projects");
  expectStatus(await internal.get("/internal/projects"), 401, "internal projects list needs peer secret");
  expectStatus(await internal.post("/internal/projects", { owner: ownerEmail, name: "op_proj" }, { token: ownerToken }), 401, "owner session cannot replace peer secret");
  const created = expectJson(await internal.post("/internal/projects", { owner: ownerEmail, name: "op_proj" }, { headers }), 201, "internal create project");
  const projectId = str(created["id"], "created project ID");
  equal(created["name"], "op_proj", "created project name");
  const listed = arr(expectJson(await internal.get(`/internal/projects?owner=${encodeURIComponent(ownerEmail)}`, { headers }), 200, "list projects by owner")["items"], "projects")
    .map((entry) => obj(entry, "project"));
  ok(listed.some((item) => item["id"] === projectId && item["name"] === "op_proj"), "listed includes created project");
  const renamed = expectJson(await internal.send("PATCH", `/internal/projects/${projectId}`, { headers, json: { name: "op_proj_two" } }), 200, "internal rename project");
  equal(renamed["name"], "op_proj_two", "renamed project name");
  expectStatus(await internal.post("/internal/projects/00000000000000000000000001/keys", { name: "bad", scopes: ["db:read"] }, { headers }), 403, "platform key creation rejected");
  const keyCreated = expectJson(await internal.post(`/internal/projects/${projectId}/keys`, { name: "op-key", scopes: ["db:read", "db:write", "db:admin", "files:read", "files:write", "files:admin"] }, { headers }), 201, "internal create API key");
  const keyInfo = obj(keyCreated["key"], "created key");
  const keyId = str(keyInfo["id"], "created key ID");
  const keySecret = str(keyCreated["secret"], "created key secret");
  ok(keySecret.startsWith("ts_key_"), "created key secret prefix");
  const keyList = await internal.get(`/internal/projects/${projectId}/keys`, { headers });
  ok(!keyList.text.includes(keySecret), "internal key list omits secret");
  equal(arr(expectJson(keyList, 200, "internal list keys")["items"], "keys").length, 1, "one key listed");
  expectStatus(await pub.post(`/projects/${projectId}/databases`, { name: "main" }, { token: keySecret }), 201, "created key creates database");
  equal(expectJson(await internal.delete(`/internal/projects/${projectId}/keys/${keyId}`, { headers }), 200, "internal revoke key"), { id: keyId, deleted: true }, "revoked key response");
  expectStatus(await internal.delete("/internal/projects/00000000000000000000000001", { headers }), 409, "platform project cannot be deleted");
  const deleted = expectJson(await internal.delete(`/internal/projects/${projectId}`, { headers }), 200, "internal delete project");
  equal(deleted, { id: projectId, deleted: true }, "deleted project response");
  const after = arr(expectJson(await internal.get(`/internal/projects?owner=${encodeURIComponent(ownerEmail)}`, { headers }), 200, "list after delete")["items"], "projects")
    .map((entry) => obj(entry, "project"));
  ok(!after.some((item) => item["id"] === projectId), "deleted project gone");
}
