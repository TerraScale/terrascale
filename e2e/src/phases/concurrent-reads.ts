import { equal, ok } from "../assert.ts";
import { expectJson, expectStatus, type HttpClient, type HttpResponse } from "../http.ts";
import type { Step } from "../runner.ts";
import { createTenant } from "../tenant.ts";

const batches = 6;
const lettersPerBatch = 40;
const text = "the quick brown fox jumps over the lazy dog ".repeat(500);
const matchesNothing = { $or: Array.from({ length: 200 }, (_, i) => ({ text: { contains: `unwritten word ${i}` } })) };

export async function concurrentReadsStep(http: HttpClient, step: Step): Promise<void> {
  await step("reads stay responsive under concurrent load", async () => {
    const tenant = await createTenant(http, "concurrent", "shopdb");
    const auth = { token: tenant.key };
    const letters = "/databases/archivedb/collections/letters";
    const orders = "/databases/shopdb/collections/orders";
    expectJson(await http.post("/databases", { name: "archivedb" }, auth), 201, "POST archivedb");
    expectJson(await http.post("/databases/archivedb/collections", { name: "letters", mode: "Schemaless" }, auth), 201, "POST letters");
    expectJson(await http.post("/databases/shopdb/collections", { name: "orders", mode: "Schemaless" }, auth), 201, "POST orders");
    expectJson(await http.post(`${orders}/documents`, { id: "o1", total: 42 }, auth), 201, "POST o1");
    for (let i = 0; i < batches; i += 1) {
      const documents = Array.from({ length: lettersPerBatch }, () => ({ text }));
      expectJson(await http.post(`${letters}/bulk/insert`, { documents }, auth), 201, `insert letters, batch ${i}`);
    }

    const session = { headers: { cookie: `ts_session=${tenant.userToken}` } };
    const answered: number[] = [];
    let running = true;
    const readOrder = async (): Promise<void> => {
      while (running) {
        expectJson(await http.get(`${orders}/documents/o1`, auth), 200, "GET o1");
        answered.push(performance.now());
      }
    };
    const browse = async (): Promise<void> => {
      while (running) {
        expectStatus(await http.get(`/app/projects?projectId=${tenant.projectId}`, session), 200, "GET /app/projects");
      }
    };
    const started = performance.now();
    let took = 0;
    const queryLetters = async (): Promise<HttpResponse> => {
      try {
        return await http.post(`${letters}/query`, { where: matchesNothing }, auth);
      } finally {
        took = performance.now() - started;
        running = false;
      }
    };
    const [query] = await Promise.all([queryLetters(), readOrder(), browse(), browse(), browse()]);
    if (query.status === 504) {
      equal(expectJson(query, 504, "letters query")["code"], "query_timeout", "letters query code");
    } else {
      equal(expectJson(query, 200, "letters query")["items"], [], "letters query items");
    }
    const late = answered.filter((at) => at > started + took * 0.5 && at < started + took * 0.9);
    ok(late.length > 0, `${answered.length} order reads finished beside a query of ${took.toFixed(0)}ms, none of them in its later part`);
  });
}
