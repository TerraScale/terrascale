import schema from "./collections.json"

const { TS_API_URL, TS_PROJECT_ID, TS_API_KEY } = Bun.env
if (!TS_API_URL || !TS_PROJECT_ID || !TS_API_KEY) throw Error("Set TS_API_URL, TS_PROJECT_ID and TS_API_KEY")
const api = new URL(TS_API_URL)
const local = ["localhost", "127.0.0.1", "[::1]"].includes(api.hostname)
if (!local && api.protocol !== "https:") throw Error("Use HTTPS for remote deployments")

async function request(path: string, body?: unknown, optional = false) {
  const response = await fetch(new URL("/projects/" + encodeURIComponent(TS_PROJECT_ID!) + path, api), {
    redirect: "error",
    headers: {Authorization: "Bearer " + TS_API_KEY, "Content-Type": "application/json"},
    method: body === undefined ? "GET" : "POST",
    body: JSON.stringify(body),
  })
  if (optional && response.status === 404) return null
  if (!response.ok) throw Error(path + " returned " + response.status + " (request " + response.headers.get("x-request-id") + ")")
  return response.json()
}

const name = "dispatch"
const database = "/databases/" + name
const regions = local ? ["local"] : ["gru", "fra", "sjc"]
const existing = await request(database, undefined, true)
if (!existing) await request("/databases", {name, regions})
const details = await request(database)
if (!regions.every(region => details.regions.includes(region))) throw Error("Check Dispatch placement in the project. Current regions: " + details.regions.join(", "))
await request(database + "/collections/bulk/create", schema)
const orders = await request(database + "/collections/orders")
for (const expected of schema.collections[2]!.relations!) {
  if (!orders.relations.some((relation: Record<string, string>) => Object.entries(expected).every(([key, value]) => relation[key] === value))) {
    throw Error("Existing orders collection needs the " + expected.name + " relationship")
  }
}
const buckets = await request("/buckets")
if (!buckets.items.some((bucket: {name: string}) => bucket.name === name)) await request("/buckets", {name})
console.log("Dispatch collections, relationships and bucket ready in " + details.regions.join(", "))
