import { readFileSync, readdirSync, readlinkSync } from "node:fs";
import { execFileSync } from "node:child_process";
import { Api, decoded, header, type Reply } from "./lib/client.ts";
import { median } from "./lib/measure.ts";

const [port, pid, volume = "2000"] = process.argv.slice(2);
const token = process.env.TS_LOCAL_KEY;
if (!port || !pid || !/^\d+$/.test(port) || !/^\d+$/.test(pid) || !token || !Number.isFinite(+volume) || +volume <= 0) {
  throw new Error("Supply TS_LOCAL_KEY and run bun unit-cost.ts <local port> <server pid> [monthly operations in millions]");
}
const proc = `/proc/${pid}`;
const args = readFileSync(`${proc}/cmdline`, "utf8").split("\0");
if (!args.includes("local") || args[args.indexOf("--port") + 1] !== port) throw new Error("Expected make local with explicit port");
const socket = readFileSync(`${proc}/net/tcp`, "utf8").split("\n").map(row => row.trim().split(/\s+/))
  .find(fields => fields[1] === "0100007F:" + Number(port).toString(16).toUpperCase().padStart(4, "0") && fields[3] === "0A")?.[9];
if (!socket || !readdirSync(`${proc}/fd`).some(fd => {
  try { return readlinkSync(`${proc}/fd/${fd}`) === `socket:[${socket}]`; } catch { return false; }
})) throw new Error("The local server must own the loopback listener");
const ticks = Number(execFileSync("getconf", ["CLK_TCK"], { encoding: "utf8" }));
const cpu = () => {
  const stats = readFileSync(`${proc}/stat`, "utf8").split(" ");
  return (Number(stats[13]) + Number(stats[14])) * 1e6 / ticks;
};
const api = new Api(`http://127.0.0.1:${port}`, token);
const name = "cost" + Date.now();
const db = `/databases/${name}`;
const base = `${db}/collections/items`;
const volumeM = Number(volume);
const assumptions = {
  ociMonthly: 85.87696, cloudflareMonthly: 45, otherMonthly: 10, cpuMultiplier: 2, wireMultiplier: 1.2,
  existingCores: 4, currentCpu: 0.109204, targetCpu: 0.5, monthlyHours: 730, additionalCoreMonthly: 15.995,
  egressPerGiB: 0.01675, objectCallsPerMillionUsd: 0.34, cardFraction: 0.0399, writeFraction: 0.1,
  replicationBytesPerWrite: 4096, objectCallsPerWrite: 0.01, hotFraction: 0.8, copies: 4, indexFactor: 1.2,
  volumeGiBMonth: 0.0425, objectGiBMonth: 0.0255,
};
const a = assumptions;
const goals = { operationsPerMillionUsd: 0.01, storagePerGiBMonthUsd: 0.05, contributionMargin: 0.9 };
const price = (cpuUs: number, responseBytes: number, writes: number) => {
  const seconds = a.monthlyHours * 3600;
  const headroom = a.existingCores * (a.targetCpu - a.currentCpu) * seconds;
  const extraNodes = Math.max(0, Math.ceil((volumeM * cpuUs * a.cpuMultiplier - headroom) / (seconds * a.targetCpu)));
  const fixed = (a.ociMonthly + a.cloudflareMonthly + a.otherMonthly + extraNodes * a.additionalCoreMonthly) / volumeM;
  const transfer = (responseBytes * a.wireMultiplier + writes * a.replicationBytesPerWrite) * 1e6 / 2 ** 30 * a.egressPerGiB;
  const objects = writes * a.objectCallsPerWrite * a.objectCallsPerMillionUsd;
  const spareCapacityCost = transfer + objects;
  const cost = fixed + spareCapacityCost;
  const scaleOutCost = spareCapacityCost + cpuUs * a.cpuMultiplier * a.additionalCoreMonthly / (seconds * a.targetCpu);
  const margins = [0.75, 0.65].map(rate => {
    const margin = 1 - a.cardFraction - cost / rate;
    const spareCapacityMargin = 1 - a.cardFraction - spareCapacityCost / rate;
    const scaleOutMargin = 1 - a.cardFraction - scaleOutCost / rate;
    return { rate, margin, meets90: margin >= goals.contributionMargin,
      spareCapacityMargin, spareCapacityMeets90: spareCapacityMargin >= goals.contributionMargin,
      scaleOutMargin, scaleOutMeets90: scaleOutMargin >= goals.contributionMargin };
  });
  return { extraNodes, fixed, transfer, objects, spareCapacityCost, scaleOutCost, cost, cent: cost <= goals.operationsPerMillionUsd, margins };
};
const storageCost = a.hotFraction * a.copies * a.indexFactor * a.volumeGiBMonth + (1 - a.hotFraction) * a.objectGiBMonth;
const storage = { costBeforeBackups: storageCost, meetsBeforeBackups: storageCost <= goals.storagePerGiBMonthUsd,
  maxHotFractionWithoutBackups: (goals.storagePerGiBMonthUsd - a.objectGiBMonth) / (a.copies * a.indexFactor * a.volumeGiBMonth - a.objectGiBMonth) };
const documents = Array.from({ length: 4000 }, (_, i) => ({ id: "r" + i, n: i, body: "local document ".repeat(28) }));
const operations = documents.slice(0, 50).map(({ id, ...data }) => ({ op: "Upsert", collection: "items", id, data }));
const results = [];
const mixed = [];
let nextId = 0;
try {
  await api.expect(201, { method: "POST", path: "/databases", json: { name } });
  await api.expect(201, { method: "POST", path: db + "/collections", json: { name: "items", mode: "Schemaless" } });
  for (let i = 0; i < documents.length; i += 100) {
    await api.expect(201, { method: "POST", path: base + "/bulk/insert", json: { documents: documents.slice(i, i + 100) } });
  }
  for (const encoding of ["gzip", "br"]) {
    const headers = { "accept-encoding": encoding, "cf-ray": "8f00000000000000-GRU" };
    const samples = [];
    for (const workload of ["read", "compact-upsert"]) {
      const write = workload === "compact-upsert";
      const count = write ? 15 : 500;
      const units = count * (write ? operations.length : 1);
      const rounds = [];
      for (let round = 0; round < 4; round++) {
        const offset = nextId;
        const start = cpu();
        const replies: Reply[] = [];
        for (let i = 0; i < count; i++) {
          replies.push(await api.expect(200, write
            ? { method: "POST", path: db + "/transactions", headers, json: { operations, returnDocuments: false } }
            : { method: "GET", path: base + "/documents/r" + nextId++, headers }));
        }
        const cpuUs = (cpu() - start) / units;
        for (const [i, reply] of replies.entries()) {
          const data = JSON.parse(decoded(reply).toString());
          if (write ? data.results.length !== operations.length || operations.some((op, j) =>
            data.results[j].id !== op.id || data.results[j].document != null || !data.results[j].updatedAt)
            : data.id !== "r" + (offset + i) || data.data.n !== offset + i || data.data.body !== documents[offset + i]?.body) {
            throw new Error("Unexpected document or version");
          }
        }
        if (round) rounds.push({ cpuUs, bytes: replies.reduce((sum, r) => sum + r.wireBytes, 0) / units,
          actual: header(replies[0]!, "content-encoding") ?? "identity" });
      }
      const cpuUs = median(rounds.map(r => r.cpuUs));
      const bytes = median(rounds.map(r => r.bytes));
      samples.push({ cpuUs, bytes });
      results.push({ workload, encoding, cpuUs, bytes, rounds, estimate: price(cpuUs, bytes, write ? 1 : 0) });
    }
    const [read, write] = samples;
    if (!read || !write) throw new Error("Missing read or write sample");
    const mix = (x: number, y: number) => x * (1 - a.writeFraction) + y * a.writeFraction;
    mixed.push({ encoding, ...price(mix(read.cpuUs, write.cpuUs), mix(read.bytes, write.bytes), a.writeFraction) });
  }
  console.log(JSON.stringify({ volumeM, assumptions, goals, storage, mixed, results }, null, 2));
} finally {
  api.close();
}
