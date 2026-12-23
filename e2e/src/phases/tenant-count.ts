import { randomUUID } from "node:crypto";
import { arr, equal, num, obj, ok, str } from "../assert.ts";
import type { Context } from "../context.ts";
import { expectJson, expectStatus, type HttpClient } from "../http.ts";
import { SseStream } from "../sse.ts";

export const tenantsBadge = (html: string): string | undefined => {
  const start = html.indexOf('id="databases-view-tenants"');
  return start < 0 ? undefined : /class="ts-tab-count ts-count" title="([^"]+)"/.exec(html.slice(start, html.indexOf("</a>", start)))?.[1];
};

const capacityLine = (html: string): string => {
  const start = html.indexOf('id="databases-capacity"');
  ok(start >= 0, "the databases line renders");
  return html.slice(start, start + 2_500).replaceAll("data: elements", "").replaceAll("&#xB7;", "·").replaceAll(/<[^>]*>/g, " ").replaceAll(/\s+/g, " ");
};

export async function tenantCount(ctx: Context): Promise<void> {
  const { http } = ctx;
  const registered = expectJson(
    await http.post("/auth/register", { email: `tenant-count-${randomUUID().slice(0, 8)}@example.com`, password: "correct-horse-battery-staple", name: "tenant count" }),
    201,
    "register tenant count owner",
  );
  const token = str(registered["token"], "tenant count token");
  const projectId = str(expectJson(await http.post("/projects", { name: "tenant_count" }, { token }), 201, "POST tenant count project")["id"], "project.id");
  const base = `/projects/${projectId}`;
  const types = [{ key: "organization", label: "Organization", databases: [] }, { key: "store", label: "Store", databases: [] }];
  expectJson(await http.send("PUT", `${base}/tenancy`, { token, json: { personalDatabases: false, types } }), 200, "PUT tenancy");
  const headers = { cookie: `ts_session=${token}` };
  const page = async (query: string): Promise<string> => {
    const res = await http.get(`/app/_/tabs/databases?projectId=${projectId}${query}`, { headers: { ...headers, "datastar-request": "true" } });
    expectStatus(res, 200, `databases page${query}`);
    return res.text;
  };
  const ensure = async (externalId: string, type = "organization"): Promise<string> =>
    str(expectJson(await http.post(`${base}/tenants`, { type, externalId, displayName: externalId }, { token }), 200, `ensure ${externalId}`)["id"], "tenant.id");
  const shows = async (badge: string, databases: string, tenantId: string): Promise<void> => {
    const views = ["&view=standard", "&view=tenants", "&view=schemas", "&view=tenants&type=store", "&view=tenants&q=customer_1", "&view=tenants&scope=databases", `&view=tenants&tenant=${tenantId}&overview=1`];
    const pages = await Promise.all(views.map(page));
    equal(pages.map(tenantsBadge), views.map(() => badge), `every tab and filter shows ${badge}`);
    const line = capacityLine(str(pages[1], "tenants tab"));
    ok(line.includes(databases), `the databases line shows ${databases}: ${line}`);
  };

  equal(tenantsBadge(await page("&view=tenants")), "0 tenants", "a project without tenants");
  const live = await SseStream.open(http.baseUrl, `/app/_/stream/databases?projectId=${projectId}&view=tenants`, { headers: { ...headers, "datastar-request": "true" } });
  try {
    const first = await ensure("customer_0");
    await live.next("an open page counts a new tenant that has no database", (event) => tenantsBadge(event.data) === "1 tenant", 10_000);
    await Promise.all(Array.from({ length: 50 }, (_, i) => ensure(`customer_${i + 1}`)));
    await ensure("shop", "store");
    await shows("52 tenants", "0 standard · 0 tenant", first);

    const created = expectJson(await http.post(`${base}/tenants/${first}/databases`, { name: "main" }, { token }), 200, "tenant database");
    const database = `${base}/databases/${str(created["name"], "database.name")}`;
    expectJson(await http.post(`${database}/collections`, { name: "notes", mode: "Schemaless" }, { token }), 201, "collection in the tenant database");
    await shows("52 tenants", "0 standard · 1 tenant", first);
    expectJson(await http.post(`${database}/evict`, {}, { token }), 200, "move the tenant database to cold storage");
    await shows("52 tenants", "0 standard · 1 tenant", first);
    const status = async (): Promise<unknown> => expectJson(await http.get(`${database}/storage`, { token }), 200, "storage status")["tier"];
    equal(await status(), "cold", "counting leaves the database in cold storage");
    expectJson(await http.delete(database, { token }), 200, "delete the tenant database");
    await shows("52 tenants", "0 standard · 0 tenant", first);
    const kept = arr(expectJson(await http.get(`${base}/tenants?search=customer_0`, { token }), 200, "tenant after its database is gone")["items"], "tenants.items");
    equal(obj(kept[0], "tenant")["id"], first, "the tenant outlives its database");
  } finally {
    live.close();
  }
}

export async function removedTenantCount(regions: readonly HttpClient[], platformId: string, ownerToken: string): Promise<void> {
  const [first] = regions;
  ok(first !== undefined, "a region to register in");
  const platform = `/projects/${platformId}`;
  const counts = (): Promise<unknown[]> => Promise.all(regions.map(async (http) => {
    const page = await http.get(`/app/_/tabs/databases?projectId=${platformId}`, { headers: { cookie: `ts_session=${ownerToken}`, "datastar-request": "true" } });
    return Number(/^([\d,]+) (?:person or project|people and projects)$/.exec(tenantsBadge(page.text) ?? "")?.[1]?.replaceAll(",", ""));
  }));
  const settles = async (label: string, listed: number, count?: number): Promise<void> => {
    const deadline = Date.now() + 15_000;
    for (;;) {
      const found = await Promise.all(regions.map(async (http) =>
        arr(expectJson(await http.get(`${platform}/tenants?search=${userId}`, { token: ownerToken }), 200, "find the account's tenant")["items"], "tenants.items").length));
      const seen = await counts();
      if (found.every((n) => n === listed) && (count === undefined || seen.every((n) => n === count))) {
        return;
      }
      ok(Date.now() < deadline, `${label}: listed ${found.join(", ")}, counted ${seen.join(", ")}, expected ${count ?? "any"}`);
      await new Promise((resolve) => setTimeout(resolve, 100));
    }
  };
  const password = "correct-horse-battery-staple";
  const registered = expectJson(await first.post("/auth/register", { email: `tenant-gone-${randomUUID().slice(0, 8)}@example.com`, password, name: "gone" }), 201, "register an account to delete");
  const userId = str(obj(registered["user"], "user")["id"], "user.id");
  await settles("the account gets its tenant in every region", 1);
  const [before] = await counts();
  expectJson(await first.send("DELETE", "/auth/me", { token: str(registered["token"], "token"), json: { password } }), 200, "delete the account");
  await settles("the removed tenant leaves the count in every region", 0, num(before, "people and projects") - 1);
}
