import { readFileSync } from "node:fs";
import { assumptions, price, tcpSample } from "./lib/cost.ts";
import { median } from "./lib/measure.ts";

type Sample = {
  profile: string;
  mode: string;
  lanes: number;
  round: number;
  count: number;
  bytes: number;
  cpuUs: number;
  p50: number;
  p95: number;
  perSecond: number;
};
type Workload = { encoding: string; workload: string; cpuUs: number; bytes: number };
const [transportFile, ...workloadFiles] = process.argv.slice(2);
if (!transportFile || !workloadFiles.length) {
  throw new Error("Usage: bun transport-cost.ts <transport.jsonl> <unit-cost.json> [...]");
}
const samples: Sample[] = readFileSync(transportFile, "utf8").trim().split("\n").map(line => JSON.parse(line));
const runs: Workload[][] = workloadFiles.map(file => JSON.parse(readFileSync(file, "utf8")).results);
const lanes = samples[0]?.lanes;
if (samples.length !== 27 || !lanes || samples.some(row => row.lanes !== lanes || row.count !== samples[0]?.count)) {
  throw new Error("Compare one concurrency and sample count per file");
}
const medianWorkload = (name: string, metric: "bytes" | "cpuUs") => median(runs.map(run => {
  const row = run.find(r => r.encoding === "br" && r.workload === name);
  if (!row || !Number.isFinite(row[metric]) || row[metric] <= 0) throw new Error("Invalid workload data");
  return row[metric];
}));
const setting = (name: string, fallback: number) => {
  const n = Number(process.env[name] ?? fallback);
  if (!Number.isFinite(n) || n < 0) throw new Error("Invalid setting " + name);
  return n;
};
const peers = setting("REMOTE_PEERS", tcpSample.peerCount);
const volumeM = setting("MONTHLY_MILLIONS", 2000);
const setupBytes = setting("SETUP_BYTES_PER_PUSH", tcpSample.upgradeBytes / tcpSample.pushesPerConnection);
const readHeaderSavings = setting("PRIOR_READ_HEADER_SAVINGS", 0);
const writes = setting("WRITE_FRACTION", assumptions.writeFraction);
const mix = (r: number, w: number) => r * (1 - writes) + w * writes;
const readBytes = medianWorkload("read", "bytes") - readHeaderSavings;
if (!Number.isInteger(peers) || !volumeM || writes > 1 || readBytes <= 0) throw new Error("Invalid model parameters");
const responseBytes = mix(readBytes, medianWorkload("compact-upsert", "bytes"));
const cpuUs = mix(medianWorkload("read", "cpuUs"), medianWorkload("compact-upsert", "cpuUs"));
const conditions = ["local", "wan", "loss"].flatMap(profile => ["tcp", "tls", "quic"].map(mode => {
  const rows = samples.filter(x => x.profile === profile && x.mode === mode);
  if (rows.length !== 3 || new Set(rows.map(x => x.round)).size !== 3) throw new Error("Expected three rounds per transport and profile");
  const metric = (key: "bytes" | "cpuUs" | "p50" | "p95" | "perSecond") => median(rows.map(x => {
    if (!Number.isFinite(x[key]) || x[key] < 0) throw new Error("Invalid transport data");
    return x[key];
  }));
  const replicationBytesPerWrite = peers * (metric("bytes") + setupBytes);
  const estimate = (extraCpu: number) => price(volumeM, cpuUs + extraCpu, responseBytes, writes,
    { ...assumptions, replicationBytesPerWrite });
  return { profile, mode, lanes, replicationBytesPerWrite, bytes: metric("bytes"), cpuUs: metric("cpuUs"),
    p50: metric("p50"), p95: metric("p95"), perSecond: metric("perSecond"), currentCapacity: estimate(0),
    withTransportCpu: estimate(writes * peers * metric("cpuUs")) };
}));
const regional = price(volumeM, cpuUs, responseBytes, writes, { ...assumptions, replicationBytesPerWrite: 0, egressPerGiB: 0.025 });
const plans = [
  ["Free", 3, 5, 0, false],
  ["Hobby", 10, 10, 3, false],
  ["Pro", 100, 50, 29, true],
  ["Enterprise", 1000, 100, 999 + 1000 * 0.65 + 100 * 0.8, true],
] as const;
const multi = conditions.find(x => x.profile === "wan" && x.mode === "tcp")!.currentCapacity;
const margins = plans.flatMap(([plan, ops, gib, list, replicated]) => (plan === "Enterprise" ? [1] : [0.2, 1]).map(usage => {
  const hot = assumptions.hotFraction;
  const storage = gib * usage * (hot * (replicated ? 4 : 2) * assumptions.indexFactor * assumptions.volumeGiBMonth
    + (1 - hot) * assumptions.objectGiBMonth);
  const operations = ops * usage * (replicated ? multi : regional).cost;
  const fees = list ? list * assumptions.cardFraction + 0.078 : 0;
  const cost = storage + operations + fees;
  return { plan, usage, list, operations, storage, fees, cost, margin: list ? 1 - cost / list : null };
}));
console.log(JSON.stringify({ volumeM, peers, writes, setupBytes, readHeaderSavings, responseBytes, cpuUs, conditions, margins }, null, 2));
