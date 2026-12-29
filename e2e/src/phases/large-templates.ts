import { randomUUID } from "node:crypto";
import { arr, equal, obj, ok, str } from "../assert.ts";
import type { Context } from "../context.ts";
import { expectJson, expectStatus } from "../http.ts";
import { linkedCollections, relationsIn } from "../linked-schema.ts";
import { directoryOf } from "./tenant-lifecycle.ts";

const most = 500;

export async function largeTemplates(ctx: Context): Promise<void> {
  const { http } = ctx;
  const registered = expectJson(
    await http.post("/auth/register", { email: `large-${randomUUID().slice(0, 8)}@example.com`, password: "correct-horse-battery-staple", name: "large" }),
    201,
    "register owner of a large template",
  );
  const token = str(registered["token"], "owner token");
  const projectId = str(expectJson(await http.post("/projects", { name: "large" }, { token }), 201, "project")["id"], "project.id");
  const base = `/projects/${projectId}`;
  const publish = (version: number, collections: readonly object[]) => http.post(`${base}/schema-templates`, { name: "suite", version, collections }, { token });

  const refused = str(expectJson(await publish(1, linkedCollections(most + 1)), 400, "one collection too many")["message"], "refusal");
  ok(refused.includes(`at most ${most} collections`) && refused.includes(`declares ${most + 1}`), `the refusal names the limit and the size: ${refused}`);
  const collections = linkedCollections(most);
  const astray = { ...collections[0], relations: [{ name: "astray", targetCollection: "nowhere", localField: "id", targetField: "id" }] };
  ok(str(expectJson(await publish(1, [astray, ...collections.slice(1)]), 400, "relation to an unknown collection")["message"], "refusal").includes("part_000.astray"), "the refusal names the relation");
  expectJson(await publish(1, collections), 200, "publish the largest template");

  expectJson(
    await http.send("PUT", `${base}/tenancy`, { token, json: { personalDatabases: false, types: [{ key: "organization", label: "Organization", databases: [{ name: "main", template: "suite", version: 1 }] }] } }),
    200,
    "PUT tenancy",
  );
  const tenant = str(expectJson(await http.post(`${base}/tenants`, { type: "organization", externalId: "club", displayName: "club" }, { token }), 200, "tenant")["id"], "tenant.id");
  const database = `${base}/databases/${str((await directoryOf(http, projectId, tenant, token))[0]?.["name"], "database name")}`;
  const insert = (collection: string, json: object) => http.send("POST", `${database}/collections/${collection}/documents`, { token, json, timeoutMs: 60_000 });

  expectJson(await insert("part_000", { id: "a", title: "red bicycle" }), 201, "first write creates every collection");
  const made = arr(expectJson(await http.get(`${database}/collections`, { token }), 200, "collections")["items"], "collections.items");
  equal([made.length, relationsIn(made)], [most, relationsIn(collections)], "every collection and relation of the template exists");
  expectJson(await insert("part_003", { id: "b", title: "blue boat", parent_id: "a" }), 201, "child of the first document");
  expectStatus(await insert("part_003", { id: "c", title: "lost", parent_id: "nobody" }), 409, "references are enforced");

  const parents = arr(expectJson(await http.post(`${database}/collections/part_000/query`, { include: [{ relation: "to_part_003" }] }, { token }), 200, "include a later collection")["items"], "parents");
  ok(JSON.stringify(parents).includes("blue boat"), `the relation to a later collection brings its documents: ${JSON.stringify(parents)}`);
  const found = async (collection: string): Promise<number> =>
    arr(expectJson(await http.post(`${database}/collections/${collection}/search`, { query: "bicycle boat" }, { token }), 200, `search ${collection}`)["items"], "found").length;
  equal([await found("part_000"), await found("part_003")], [0, 0], "words that are not in one document find nothing");
  const single = expectJson(await http.post(`${database}/collections/part_000/search`, { query: "bicycle" }, { token }), 200, "search a searchable collection");
  equal(arr(single["items"], "found").map((item) => obj(item, "found item")["id"]), ["a"], "a searchable collection finds its document");

  const grown = [...collections.slice(0, most - 2), { ...collections[most - 2], fields: [...arr(collections[most - 2]?.["fields"], "fields"), { name: "note", type: "Text", searchable: true }] }, collections[most - 1]].map((item) => obj(item, "collection"));
  expectJson(await publish(2, grown), 200, "publish the next version");
  const rollout = expectJson(await http.post(`${base}/schema-rollouts`, { template: "suite", version: 2, databases: [database.slice(database.lastIndexOf("/") + 1)], preview: false }, { token }), 200, "roll out the next version");
  equal(obj(arr(rollout["items"], "rollout.items")[0], "rollout[0]")["state"], "applied", "the next version applies to the database that exists");
  const later = `part_${most - 2}`;
  expectJson(await insert(later, { id: "n", title: "plain", note: "green lantern" }), 201, "write the new field");
  equal(arr(expectJson(await http.post(`${database}/collections/${later}/search`, { query: "lantern" }, { token }), 200, "search the new field")["items"], "found").length, 1, "a field that became searchable later is found");
}
