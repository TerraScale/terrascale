import { equal, obj } from "../assert.ts";
import type { Context } from "../context.ts";
import type { HttpResponse } from "../http.ts";
import type { Step } from "../runner.ts";
import { startStrongCluster, waitFor } from "../strong-cluster.ts";

type Values = Record<string, unknown>;
const seconds = Number(process.env["TS_E2E_MODEL_SECONDS"] ?? 25);
const base = "/databases/model";
const pick = <T>(items: readonly T[]): T => items[Math.floor(Math.random() * items.length)]!;
const shown = (values: Values | undefined): string => JSON.stringify(Object.entries(values ?? {}).filter(([, v]) => v !== null && v !== undefined).sort());

async function compareWithModel(mode: "strong" | "regional", regions: readonly string[]): Promise<string> {
  const cluster = await startStrongCluster(regions, () => 0.5);
  const token = cluster.tenant.key;
  const model = new Map<string, Values>();
  const types = new Map<string, string>([["k", "Text"]]);
  let count = 0;
  let moves = 0;
  const send = (method: string, path: string, json?: unknown): Promise<HttpResponse> => waitFor(`${method} ${path}`, 60_000, async () => {
    const res = await pick(cluster.clients).send(method, base + path, { token, ...(json === undefined ? {} : { json }) });
    if (res.status === 503) throw new Error(res.text);
    return res;
  }, 15);
  const must = async (allowed: readonly number[], method: string, path: string, json?: unknown): Promise<void> => {
    const res = await send(method, path, json);
    if (!allowed.includes(res.status)) throw new Error(`operation ${count} ${method} ${path}: ${res.status} ${res.text}`);
  };
  const valueOf = (type: string, i: number): unknown => (type === "Whole" ? i : type === "Bool" ? i % 2 === 0 : type === "Ref" ? pick(["p0", "p1", "p2"]) : `v${i}`);
  const document = (i: number): Values => Object.fromEntries([...types].filter(([name]) => name === "k" || Math.random() < 0.6).map(([name, type]) => [name, valueOf(type, i)]));
  const id = (): string => `d${Math.floor(Math.random() * 60)}`;
  const put = async (target: string, values: Values): Promise<void> => {
    await must([200, 201], "PUT", `/collections/c/documents/${target}`, values);
    model.set(target, values);
  };
  const changeField = async (i: number): Promise<void> => {
    const name = `f${Math.floor(Math.random() * 5)}`;
    if (types.get(name) === "Ref") return;
    const add = async (type: string): Promise<void> => {
      await must([200], "POST", "/collections/c/fields", { field: { name, type, ...(type === "Ref" ? { refCollection: "parents" } : {}) } });
      types.set(name, type);
    };
    if (!types.has(name)) return add(Math.random() < 0.1 ? "Ref" : pick(["Text", "Whole", "Bool"]));
    await must([200], "DELETE", `/collections/c/fields/${name}`);
    types.delete(name);
    for (const values of model.values()) delete values[name];
    if (Math.random() < 0.3) return;
    const type = pick(["Text", "Whole", "Bool"]);
    await add(type);
    for (let n = 0; n < 2; n++) await put(id(), { k: `again-${i}`, [name]: valueOf(type, i + n) });
  };
  const step = async (): Promise<void> => {
    const i = count++;
    const kind = Math.random();
    if (kind < 0.12) return changeField(i);
    if (kind < 0.5) return put(id(), document(i));
    const target = id();
    if (kind < 0.75) {
      const patch = document(i);
      const known = model.get(target);
      await must(known === undefined ? [404] : [200], "PATCH", `/collections/c/documents/${target}`, patch);
      if (known !== undefined) Object.assign(known, patch);
    } else if (kind < 0.85) {
      await must([200, 204, 404], "DELETE", `/collections/c/documents/${target}`);
      model.delete(target);
    } else {
      const other = id();
      const [first, second] = [document(i), document(i + 1)];
      await must([200], "POST", "/transactions", { operations: [{ op: "Upsert", collection: "c", id: target, data: first }, { op: "Upsert", collection: "c", id: other, data: second }] });
      model.set(target, first);
      model.set(other, second);
    }
  };
  try {
    const created = await cluster.clients[0]!.post("/databases", { name: "model", regions: [...new Set(regions)], consistency: mode }, { token });
    equal(created.status, 201, `create ${mode} database`);
    await must([201], "POST", "/collections", { name: "parents", mode: "Schema", fields: [{ name: "t", type: "Text" }] });
    for (const parent of ["p0", "p1", "p2"]) await must([201], "POST", "/collections/parents/documents", { id: parent, t: "x" });
    await must([201], "POST", "/collections", { name: "c", mode: "Schema", fields: [{ name: "k", type: "Text", required: true }] });
    cluster.losePushes(0.3);
    const end = Date.now() + seconds * 1_000;
    while (Date.now() < end || moves < 3) {
      for (let n = 0; n < 30; n++) await step();
      if (await cluster.move("model", pick(cluster.nodes).spec.name) === 200) moves++;
      for (const [target, values] of model) {
        const res = await send("GET", `/collections/c/documents/${target}`);
        const got = res.status === 200 ? shown(obj(obj(res.body, "document")["data"], "data")) : String(res.status);
        equal(got, shown(values), `${mode}: ${target} after ${count} operations and ${moves} moves`);
      }
    }
    return `${mode}: ${count} operations, ${moves} moves, ${model.size} documents equal to what was confirmed`;
  } finally {
    await cluster.stop();
  }
}

export async function consistencyModelPhase(_ctx: Context, step: Step): Promise<void> {
  await step("consistency: with lost pushes, schema changes and owner moves every document equals what was confirmed", async () => {
    const results = await Promise.all([compareWithModel("strong", ["gru", "gru", "sjc"]), compareWithModel("regional", ["gru", "gru", "gru"])]);
    for (const result of results) console.log(`      ${result}`);
  });
}
