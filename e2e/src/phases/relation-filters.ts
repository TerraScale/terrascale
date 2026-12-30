import { equal, isObject, ok } from "../assert.ts";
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

  await step("a filter on a parent starts at the parent, and random relation filters find exactly the matching documents", () => parentFilters(http));
}

type Row = { readonly id: string; readonly [field: string]: string | number | null };
type Test = { readonly where: object; readonly matches: (row: Row) => boolean };

const tickets = 1_500;
const perTicket = 4;
const randomFilters = 150;

function randomNumbers(seed: number): (below: number) => number {
  let state = seed;
  return (below) => {
    state = (Math.imul(state, 1_103_515_245) + 12_345) >>> 0;
    return (state >>> 8) % below;
  };
}

const dayOf = (n: number): string => new Date(Date.UTC(2026, 0, 1 + n)).toISOString().slice(0, 10);

const both = (left: Test, right: Test): Test => ({ where: { op: "And", children: [left.where, right.where] }, matches: (row) => left.matches(row) && right.matches(row) });

const either = (left: Test, right: Test): Test => ({ where: { op: "Or", children: [left.where, right.where] }, matches: (row) => left.matches(row) || right.matches(row) });

const not = (inner: Test): Test => ({ where: { op: "Not", children: [inner.where] }, matches: (row) => !inner.matches(row) });

const is = (field: string, value: string | number): Test => ({ where: { op: "Eq", field, value }, matches: (row) => row[field] === value });

const from = (field: string, value: string | number): Test => ({ where: { op: "Gte", field, value }, matches: (row) => row[field] !== null && row[field]! >= value });

const until = (field: string, value: string | number): Test => ({ where: { op: "Lte", field, value }, matches: (row) => row[field] !== null && row[field]! <= value });

const equals = (inner: Test, value: boolean): Test => ({ where: { op: "Eq", args: [inner.where, { value }] }, matches: (row) => inner.matches(row) === value });

const between = (first: number, last: number): Test => both(is("state", "done"), both(from("day", dayOf(first)), until("day", dayOf(last))));

function through(relationName: string, related: readonly Row[], local: string, target: string, inner: Test): Test {
  const keys = new Set(related.filter(inner.matches).map((row) => row[target] ?? null));
  return { where: { op: "Relation", relationName, relationFilter: inner.where }, matches: (row) => row[local] !== null && keys.has(row[local] ?? null) };
}

async function parentFilters(http: HttpClient): Promise<void> {
  const tenant = await createTenant(http, "parents", "ticketdb");
  const auth = { token: tenant.key };
  const collections = "/databases/ticketdb/collections";
  const text = (name: string): object => ({ name, type: "Text" });
  const whole = (name: string): object => ({ name, type: "Whole" });
  const relation = (name: string, targetCollection: string, localField: string): object => ({ name, targetCollection, localField, targetField: "id", many: false });
  const shapes = [
    { name: "shops", mode: "Schema", fields: [text("region")] },
    { name: "tickets", mode: "Schema", fields: [text("shop"), text("state"), text("day")], indexes: [{ name: "by_state_day", fields: ["state", "day"] }], relations: [relation("at", "shops", "shop")] },
    { name: "lines", mode: "Schema", fields: [{ name: "ticket", type: "Ref", refCollection: "tickets" }, whole("no"), text("variant"), whole("qty")], indexes: [{ name: "by_ticket", fields: ["ticket", "no"], unique: true }, { name: "by_variant", fields: ["variant"] }], relations: [relation("parent", "tickets", "ticket")] },
  ];
  for (const shape of shapes) {
    expectJson(await http.post(collections, shape, auth), 201, `POST ${shape.name}`);
  }

  const pick = randomNumbers(29);
  const shopRows: Row[] = Array.from({ length: 12 }, (_, n) => ({ id: `h${n}`, region: `r${n % 4}` }));
  const ticketRows: Row[] = Array.from({ length: tickets }, (_, n) => ({ id: `t${n}`, shop: pick(20) === 0 ? null : `h${pick(12)}`, state: n % 40 === 0 ? "open" : "done", day: dayOf(Math.floor((n * 365) / tickets)) }));
  const lineRows: Row[] = Array.from({ length: tickets * perTicket }, (_, n) => ({ id: `l${n}`, ticket: pick(30) === 0 ? null : `t${Math.floor(n / perTicket)}`, no: n % perTicket, variant: `v${pick(400)}`, qty: pick(20) }));
  const stored = { shops: shopRows, tickets: ticketRows, lines: lineRows };
  for (const [name, rows] of Object.entries(stored)) {
    for (let at = 0; at < rows.length; at += perRequest) {
      expectJson(await http.post(`${collections}/${name}/bulk/insert`, { documents: rows.slice(at, at + perRequest) }, auth), 201, `insert ${name}`);
    }
  }

  const days = through("parent", ticketRows, "ticket", "id", between(330, 334));
  let plan: unknown;
  for (let n = 0; n < 5 && !isObject(plan); n++) {
    const planned = expectJson(await http.post(`${collections}/lines/aggregate`, { where: days.where, groupBy: ["variant"], explain: true }, auth), 200, "days by variant");
    const { access, index } = planned["plan"] as { access: string; index: string };
    plan = access === "indexSearch" && index === "by_ticket" ? { access, index } : undefined;
  }
  ok(isObject(plan), "an aggregate of five days starts at the tickets");
  const own = expectJson(await http.post(`${collections}/lines/aggregate`, { where: both(is("variant", "v7"), days).where, explain: true }, auth), 200, "one variant of five days");
  equal((own["plan"] as { index: string }).index, "by_variant", "a filter with an index of its own keeps it");

  const ticketTest = (depth: number): Test => {
    const first = pick(365);
    const choices = [
      () => between(first, first + pick(40)),
      () => is("state", pick(2) === 0 ? "open" : "done"),
      () => through("at", shopRows, "shop", "id", is("region", `r${pick(5)}`)),
      () => through("lines", lineRows, "id", "ticket", pick(2) === 0 ? is("qty", pick(20)) : is("variant", `v${pick(400)}`)),
      () => not(ticketTest(depth + 1)),
      () => equals(ticketTest(depth + 1), pick(2) === 0),
      () => both(ticketTest(depth + 1), ticketTest(depth + 1)),
      () => either(ticketTest(depth + 1), ticketTest(depth + 1)),
    ];
    return choices[pick(depth < 2 ? choices.length : 4)]!();
  };
  const lineTest = (): Test => {
    const parent = through("parent", ticketRows, "ticket", "id", ticketTest(0));
    const own = pick(2) === 0 ? is("variant", `v${pick(400)}`) : from("qty", pick(20));
    return [parent, not(parent), both(parent, own), either(parent, own), equals(parent, false), equals(parent, true)][pick(6)]!;
  };
  for (let n = 0; n < randomFilters; n++) {
    const name = pick(3) === 0 ? "tickets" : "lines";
    const test = name === "tickets" ? ticketTest(0) : lineTest();
    const sortField = name === "tickets" ? "day" : "qty";
    const label = `${name} where ${JSON.stringify(test.where)}`;
    const expected = stored[name]
      .filter(test.matches)
      .sort((a, b) => (a[sortField]! < b[sortField]! ? 1 : a[sortField]! > b[sortField]! ? -1 : a.id < b.id ? -1 : 1))
      .map((row) => row.id);
    const counted = expectJson(await http.post(`${collections}/${name}/aggregate`, { where: test.where }, auth), 200, label);
    equal(counted["rows"], [{ count: expected.length }], `count of ${label}`);
    const found: string[] = [];
    let cursor: unknown;
    do {
      const page = expectJson(await http.post(`${collections}/${name}/query`, { where: test.where, sort: [{ field: sortField, direction: "Desc" }, { field: "id" }], limit: 100, cursor }, auth), 200, label);
      found.push(...(page["items"] as Row[]).map((row) => row.id));
      cursor = page["nextCursor"];
    } while (typeof cursor === "string" && found.length < 300);
    equal(found, expected.slice(0, found.length), `order of ${label}`);
    ok(found.length >= Math.min(300, expected.length), `pages of ${label}`);
  }
}
