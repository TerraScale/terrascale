import { equal, ok } from "../assert.ts";
import { expectJson, type HttpClient } from "../http.ts";
import type { Step } from "../runner.ts";
import { createTenant } from "../tenant.ts";

const customers = 4_000;
const orders = 20_000;
const perRequest = 250;
const limitMs = 2_500;

const batchesOf = (count: number, make: (n: number) => object): object[][] =>
  Array.from({ length: count / perRequest }, (_, batch) => Array.from({ length: perRequest }, (_, i) => make(batch * perRequest + i)));

export async function relationFiltersStep(http: HttpClient, step: Step): Promise<void> {
  await step("a filter through a relation answers quickly for 20,000 related documents", async () => {
    const tenant = await createTenant(http, "relations", "crmdb");
    const auth = { token: tenant.key };
    const collections = "/databases/crmdb/collections";
    const sales = { name: "sales", mode: "Schemaless", indexes: [{ name: "by_customer", fields: ["customer"] }, { name: "by_state", fields: ["state"] }] };
    expectJson(await http.post(collections, sales, auth), 201, "POST sales");
    const relations = [
      { name: "sales", targetCollection: "sales", localField: "id", targetField: "customer", many: true },
      { name: "referred", targetCollection: "sales", localField: "id", targetField: "referrer", many: true },
    ];
    expectJson(await http.post(collections, { name: "customers", mode: "Schemaless", relations }, auth), 201, "POST customers");
    for (const documents of batchesOf(customers, (n) => ({ id: `c${n}`, n }))) {
      expectJson(await http.post(`${collections}/customers/bulk/insert`, { documents }, auth), 201, "insert customers");
    }
    const sale = (n: number): object => ({ id: `s${n}`, customer: `c${n % customers}`, referrer: `c${n % 100}`, state: n % 2 === 0 ? "open" : "paid", rush: n % 4_000 === 7 });
    for (const documents of batchesOf(orders, sale)) {
      expectJson(await http.post(`${collections}/sales/bulk/insert`, { documents }, auth), 201, "insert sales");
    }

    const cases = [
      { through: "sales", field: "state", value: "open", total: 2_000 },
      { through: "sales", field: "rush", value: true, total: 1 },
      { through: "referred", field: "rush", value: true, total: 1 },
      { through: "referred", field: "state", value: "paid", total: 50 },
    ];
    for (const { through, field, value, total } of cases) {
      const where = { op: "Relation", relationName: through, relationFilter: { op: "Eq", field, value } };
      const started = performance.now();
      const answer = await http.post(`${collections}/customers/query`, { where, limit: 5, includeTotal: true }, auth);
      const took = performance.now() - started;
      equal(expectJson(answer, 200, `customers by ${through}.${field}`)["total"], total, `customers by ${through}.${field}`);
      ok(took < limitMs, `customers by ${through}.${field} took ${took.toFixed(0)}ms`);
    }
  });
}
