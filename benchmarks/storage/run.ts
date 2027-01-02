import { verifyLog } from "./verify.ts";
import { Database } from "bun:sqlite";
import { createHash } from "node:crypto";
import { mkdtempSync, writeFileSync } from "node:fs";
import { join, resolve } from "node:path";
import { measureDatabase } from "../../scripts/storage-inventory.ts";
import { createServer } from "node:net";

const [binary, variant, directory] = Bun.argv.slice(2);
if (!binary || !directory || !variant || !["baseline", "compressed", "selective"].includes(variant)) throw Error("Expected server executable, baseline|compressed|selective and output directory.");
const root = mkdtempSync(join(resolve(directory), variant + "-"));
const listener = createServer();
await new Promise<void>(done => listener.listen(0, "127.0.0.1", done));
const address = listener.address();
if (!address || typeof address === "string") throw Error("Port unavailable");
await new Promise<void>(done => listener.close(() => done()));
const url = "http://127.0.0.1:" + address.port;
const key = "ts_key_" + crypto.randomUUID();
const child = Bun.spawn([resolve(binary), "local", "--port", String(address.port), "--data", root, "--key", key], {
  stdout: "ignore", stderr: "inherit", env: { ...process.env, TS_OPLOG_COMPRESSION: variant === "baseline" ? "none" : "zstd", TS_COMPACT_STORAGE: variant === "baseline" ? "false" : "true" },
});
const count = 12000;
const modes = ["audit", "random", "small"];
const results = [];
const hash = (s: string) => createHash("sha256").update(s).digest("hex");
function row(mode: string, i: number) {
  const label = "event" + i;
  if (mode === "small") return { label, ok: true, quantity: i };
  if (mode === "random") return { label, detail: Array.from({length: 12}, (_,j) => hash(i + "/" + j)).join(" ") };
  return { label, detail: "verified record " + hash(String(i)), changes: Array.from({length: 8}, (_,j) => ({ field: "line" + j, from: i + j, to: i + j + 1, action: "quantity adjusted", service: "orders", enabled: true })) };
}
async function request(path: string, body?: unknown) {
  const result = await fetch(url + path, { method: body ? "POST" : "GET", headers: { authorization: "Bearer " + key, "content-type": "application/json" }, body: body ? JSON.stringify(body) : undefined });
  if (!result.ok) throw Error(path + " " + result.status + " " + (await result.text()).slice(0, 240));
  return result;
}
try {
  for (let i = 0; i < 600; i++) {
    if (child.exitCode !== null) throw Error("Server stopped");
    if (await fetch(url + "/ready").then(r => r.ok).catch(() => false)) break;
    await Bun.sleep(100);
  }
  await request("/databases", {name:"warmup"});
  await request("/databases/warmup/collections", {name:"events",mode:"Hybrid",fields:[{name:"label",type:"Text",searchable:true}]});
  for (let batch = 0; batch < 10; batch++) {
    const operations = Array.from({length:100},(_,i)=>({op:"Create", collection:"events", id:"x"+(batch*100+i), data:row("audit",i)}));
    await (await request("/databases/warmup/transactions",{operations,returnDocuments:false})).arrayBuffer();
  }
  for (const mode of modes) {
    const base = "/databases/" + mode;
    await request("/databases", { name: mode });
    await request(base + "/collections", { name: "events", mode: "Hybrid", fields: [{name:"label", type:"Text", searchable:true}], ...(variant === "selective" ? {searchUndeclared:false} : {}) });
    const expected = new Map<string,string>();
    const times = [];
    for (let start=0;start<count;start+=100) {
      const operations = Array.from({length:100}, (_,j) => {
        const i = start+j;
        const id = "id" + i;
        const data = row(mode,i);
        expected.set(id, hash(JSON.stringify(data)));
        return {op:"Create",collection:"events", id, data};
      });
      const t = performance.now();
      await (await request(base + "/transactions", {operations,returnDocuments:false})).arrayBuffer();
      times.push(performance.now()-t);
    }
    const data = await (await request(base + "/export")).text();
    const items = data.trim().split("\n").map(s=>JSON.parse(s));
    if (!items.pop()?.end || items.length !== count) throw Error("Incomplete export");
    for (const item of items) {
      if (expected.get(item.id) !== hash(JSON.stringify(item.data))) throw Error("Export mismatch " + item.id);
      expected.delete(item.id);
    }
    if (expected.size) throw Error("Missing records");
    const search = async (query:string) => (await (await request(base + "/collections/events/search", {query,limit:1,includeTotal:true})).json()).total;
    if (await search("event11999") !== 1) throw Error("Declared search missing");
    if (mode === "audit" && await search("verified") !== (variant === "selective" ? 0 : count)) throw Error("Extra search mismatch");
    times.sort((a,b)=>a-b);
    results.push({mode,count,writeMs:times.reduce((a,b)=>a+b,0),p95Ms:times[Math.ceil(times.length*.95)-1],exportVerified:true});
  }
} finally {
  child.kill("SIGTERM");
  await child.exited;
}
for (const result of results) {
  const file = Array.from(new Bun.Glob("**/*_" + result.mode + ".db").scanSync(root))[0];
  if (!file) throw Error("Missing database");
  const path = join(root,file);
  const db = new Database(path, {readonly:true});
  const inventory = measureDatabase(path);
  if (inventory.walBytes !== 0) throw Error("Archive measurement requires a checkpointed file.");
  const snapshot = await Bun.file(path).arrayBuffer();
  const archive = Bun.zstdCompressSync(new Uint8Array(snapshot), {level:6});
  if (!Buffer.from(Bun.zstdDecompressSync(archive)).equals(Buffer.from(snapshot))) throw Error("Archive mismatch");
  if (db.query("pragma integrity_check").values()[0][0] !== "ok") throw Error("Failed integrity");
  const log = db.query<{ops:number;packed:number;stored:number}, []>("SELECT count(*) AS ops,sum(typeof(payload)='blob') AS packed,sum(length(CAST(payload AS BLOB))) AS stored FROM _ts_oplog WHERE kind='doc_insert'").get();
  if (log?.ops !== count || (variant !== "baseline" && !log.packed)) throw Error("Unexpected operation count or inactive compression");
  Object.assign(result,{verifiedOperations: verifyLog(db, count), ...inventory, ...log, archiveBytes:archive.length, autoVacuum:db.query("PRAGMA auto_vacuum").values()[0][0]});
  db.close();
}
const report = {variant,root,results};
writeFileSync(join(directory,variant+".json"), JSON.stringify(report,null,2));
console.log(report);
