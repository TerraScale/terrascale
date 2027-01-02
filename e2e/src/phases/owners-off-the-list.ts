import fs from "node:fs";
import path from "node:path";
import { equal, ok } from "../assert.ts";
import { expectJson } from "../http.ts";
import type { Step } from "../runner.ts";
import { startLimitMs } from "../server.ts";
import { delay, startStrongCluster, waitFor } from "../strong-cluster.ts";

export async function databasesOfAServerOffTheList(step: Step): Promise<void> {
  const cluster = await startStrongCluster(["gru", "gru"]);
  try {
    const { nodes, clients } = cluster;
    const auth = { token: cluster.tenant.key };
    const [listed, removed] = [nodes[0]!, nodes[1]!];
    const names = Array.from({ length: 6 }, (_, i) => `quiet${i}`);
    const listFile = path.join(path.dirname(listed.spec.dataDir), `peers-${listed.spec.name}.json`);
    const full = fs.readFileSync(listFile, "utf8");
    const list = (text: string): void => {
      fs.writeFileSync(`${listFile}.new`, text);
      fs.renameSync(`${listFile}.new`, listFile);
    };
    const alone = JSON.stringify((JSON.parse(full) as { nodeId: string }[]).filter((server) => server.nodeId === listed.spec.name));
    const served = (name: string): number => nodes.reduce((sum, node) => sum + node.logs.dump().split("\n").filter((line) => line.includes(" is served here at term ") && line.includes(`_${name} `)).length, 0);
    const answers = async (name: string): Promise<string> => (await Promise.all(clients.map((client) => client.get(`/databases/${name}/collections/c/documents/first`, { ...auth, timeoutMs: 10_000 }).then((res) => String(res.status), String)))).join(" ");
    const moved = async (name: string, to: string): Promise<void> => waitFor(`${name} at ${to}`, 60_000, async () => equal(await cluster.move(name, to), 200, "moved"));

    await step("a server that the others took off their list leaves a database that is only read with the server that took it, and both answer for it", async () => {
      for (const name of names) {
        await waitFor(`create ${name}`, 60_000, async () => expectJson(await clients[0]!.post("/databases", { name, regions: ["gru"], consistency: "regional" }, auth), 201, name));
        await waitFor(`collection of ${name}`, 40_000, async () => expectJson(await clients[0]!.post(`/databases/${name}/collections`, { name: "c", mode: "Schemaless" }, auth), 201, "c"));
        await waitFor(`document of ${name}`, 40_000, async () => expectJson(await clients[0]!.post(`/databases/${name}/collections/c/documents`, { id: "first" }, auth), 201, "first"));
      }
      for (const [i, name] of names.entries()) await moved(name, nodes[i % 2]!.spec.name);
      await delay(3_000);
      ok(names.every((name) => served(name) > 0), "the log says where each database is served");
      const before = new Map(names.map((name) => [name, served(name)]));
      let reading = true;
      const readers = clients.flatMap((client) => names.map(async (name) => {
        while (reading) {
          await client.get(`/databases/${name}/collections/c/documents/first`, { ...auth, timeoutMs: 10_000 }).catch(() => undefined);
          await delay(250);
        }
      }));
      list(alone);
      await delay(25_000);
      reading = false;
      await Promise.all(readers);
      const changes = names.map((name) => served(name) - before.get(name)!);
      ok(changes.every((count) => count <= 1), `changes of the server within 25 s: ${changes.join(", ")}`);
      for (const name of names) await waitFor(`${name} is served`, 10_000, async () => equal(await answers(name), "200 200", name));
      list(full);
      for (const name of names) await waitFor(`${name} takes writes at both`, 40_000, async () => {
        for (const [i, client] of clients.entries()) equal((await client.send("PUT", `/databases/${name}/collections/c/documents/after-${i}`, { ...auth, json: { i } })).status, 200, name);
      });
    });

    await step("a database whose server refuses the other one and cannot serve it any more is taken by the other one as soon as somebody asks for it", async () => {
      const name = names[0]!;
      await moved(name, listed.spec.name);
      await waitFor("the second copy", 40_000, () => {
        const notes = fs.readdirSync(path.join(removed.spec.dataDir, "strong")).filter((file) => file.endsWith(".log") && fs.readFileSync(path.join(removed.spec.dataDir, "strong", file)).includes(`"${name}"`));
        if (notes.length === 0) throw new Error("no notes yet");
        return Promise.resolve();
      });
      await delay(2_000);
      await listed.kill();
      const notes = path.join(listed.spec.dataDir, "strong");
      for (const file of fs.readdirSync(notes)) fs.rmSync(path.join(notes, file), { recursive: true, force: true });
      list(alone);
      listed.start();
      await listed.waitReady(startLimitMs);
      await waitFor(`${name} is served by the removed server`, 45_000, async () => equal((await clients[1]!.get(`/databases/${name}/collections/c/documents/first`, { ...auth, timeoutMs: 5_000 })).status, 200, name));
      equal((await clients[1]!.send("PUT", `/databases/${name}/collections/c/documents/first`, { ...auth, json: { again: true } })).status, 200, "a write there");
      list(full);
      await waitFor("both answer", 60_000, async () => equal(await answers(name), "200 200", name));
    });
  } finally {
    await cluster.stop();
  }
}
