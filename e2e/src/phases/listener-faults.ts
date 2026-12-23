import { equal, ok } from "../assert.ts";
import { expectJson, HttpClient } from "../http.ts";
import { nextFrame } from "../live-wire.ts";
import type { Step } from "../runner.ts";
import { startProbedServer } from "../server-probe.ts";
import { SseStream } from "../sse.ts";
import { createTenant } from "../tenant.ts";

const collection = "faulty";
const faultEvent = '"EventId":7010,';

const delay = (ms: number): Promise<void> => new Promise((resolve) => setTimeout(resolve, ms));

export async function listenerFaultsStep(step: Step): Promise<void> {
  await step("a commit listener that throws never fails the write or the listeners after it, and repeated faults are logged once a minute", async () => {
    const server = await startProbedServer(() => Promise.resolve({ TS_E2E_FAULTY_COLLECTION: collection }));
    try {
      const http = new HttpClient(server.baseUrl);
      const { key: token, projectId } = await createTenant(http, "faults", "faultdb");
      const faults = (): string[] => server.logs.dump().split("\n").filter((line) => line.includes(faultEvent));
      equal(faults(), [], "no listener fails without the faulty one");
      expectJson(await http.post("/databases/faultdb/collections", { name: collection, mode: "Schemaless" }, { token }), 201, "create collection");
      const stream = await SseStream.open(http.baseUrl, "/databases/faultdb/live", { token, json: { queries: { rows: { collection } } } });
      try {
        await nextFrame(stream, "first result");
        for (const id of ["d1", "d2", "d3"]) {
          expectJson(await http.post(`/databases/faultdb/collections/${collection}/documents`, { id, note: `note-${id}` }, { token }), 201, `insert ${id}`);
          await stream.next(`live ${id}`, (event) => event.event === "live" && event.data.includes(`note-${id}`), 3_000);
        }
      } finally {
        stream.close();
      }
      const deadline = Date.now() + 3_000;
      while (faults().length === 0 && Date.now() < deadline) {
        await delay(20);
      }
      const [line] = faults();
      ok(line !== undefined && line.includes("FaultyListener.Fail") && line.includes(projectId) && line.includes("faulty e2e listener"), `the log names the listener, the database and the fault: ${line ?? "no line"}`);
      equal(faults().length, 1, "log lines for the same fault within a minute");
    } finally {
      await server.stop();
    }
  });
}
