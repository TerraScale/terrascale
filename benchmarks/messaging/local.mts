import { spawn, spawnSync, type ChildProcess } from "node:child_process";
import { randomBytes } from "node:crypto";
import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { setTimeout as delay } from "node:timers/promises";
import { field, str } from "../../e2e/src/assert.ts";
import { ClusterNode } from "../../e2e/src/cluster.ts";
import { expectJson, HttpClient } from "../../e2e/src/http.ts";
import { upgradeToPro } from "../../e2e/src/phases/files-billing.ts";
import { reservePorts, resolveDotnetRoot, resolveServerBinary, serverLimits, ServerProcess } from "../../e2e/src/server.ts";
import { createKey, createTenant } from "../../e2e/src/tenant.ts";
import { parseDurationMs, startRouteRelay, type RouteRelay } from "./relay.mts";

const rttFlag = /^--?regional-rtt-ms(?:=(.*))?$/;
const args: string[] = [];
let regionalRtt: number | undefined;
let crossRegion = false;
let hostCpus: string[] | undefined;
for (let i = 2; i < process.argv.length; i++) {
  const arg = process.argv[i]!;
  const placement = /^--?shared-host-cpus(?:=(.*))?$/.exec(arg);
  if (placement) {
    const cpus = (placement[1] ?? process.argv[++i] ?? "").split(",");
    if (hostCpus || cpus.length !== 3 || new Set(cpus).size !== 3 || cpus.some((cpu) => !/^(0|[1-9]\d{0,5})$/.test(cpu))) {
      console.error("Pass --shared-host-cpus once with three distinct Linux CPU numbers, in broker order.");
      process.exit(2);
    }
    if (process.platform !== "linux" || cpus.some((cpu) => spawnSync("taskset", ["-c", cpu, "true"]).status !== 0)) {
      console.error("--shared-host-cpus needs Linux, taskset and three CPUs available to this user.");
      process.exit(2);
    }
    hostCpus = cpus;
    continue;
  }
  if (/^--?cross-region-pubsub$/.test(arg)) {
    crossRegion = true;
    continue;
  }
  const match = rttFlag.exec(arg);
  if (match === null) {
    args.push(arg);
    continue;
  }
  const raw = match[1] ?? process.argv[++i] ?? "";
  regionalRtt = /^\d+$/.test(raw) ? Number(raw) : Number.NaN;
  if (!(regionalRtt >= 0 && regionalRtt <= 5000)) {
    console.error("--regional-rtt-ms must be a whole number of milliseconds from 0 to 5000.");
    process.exit(2);
  }
}
const reserved = /^--?(?:target|broker-cpu-placement|verify-dispatch|match-native-leaders|simulated-route-rtt-ms|cross-region-pubsub|nats-(?:url|sub-url|replicas|sync-always|server-bin|store-dir)|ts-(?:base-url|sub-base-url|api-key|channel-limits))(?:=|$)/;
if (args.some((arg) => reserved.test(arg))) {
  console.error("The local cluster owns both targets, their endpoints, storage, replication and leader placement. Set NATS_SERVER_BIN to choose the broker binary.");
  process.exit(2);
}
if (crossRegion) {
  if (regionalRtt === undefined || regionalRtt < 1) {
    console.error("--cross-region-pubsub needs --regional-rtt-ms of at least 1 so every message crosses a delayed route.");
    process.exit(2);
  }
  const scenarios = args.filter((arg) => /^--?scenarios(?:=|$)/.test(arg));
  if (scenarios.length === 0) {
    args.push("--scenarios=pubsub-latency,pubsub-throughput");
  } else if (scenarios.some((arg) => !/^--?scenarios=pubsub-(?:latency|throughput)(?:,pubsub-(?:latency|throughput))*$/.test(arg))) {
    console.error("--cross-region-pubsub runs only pubsub-latency and pubsub-throughput. Pass them as --scenarios=a,b.");
    process.exit(2);
  }
}

const brokerBinary = process.env.NATS_SERVER_BIN || "nats-server";
const serverBinary = resolveServerBinary();
const hostLauncher = (index: number) => hostCpus ? ["taskset", "-c", hostCpus[index]!] as const : undefined;
if (hostCpus) {
  process.env.DOTNET_PROCESSOR_COUNT = "1";
  args.push(`--broker-cpu-placement=${hostCpus.join(",")}`);
}
for (const key of Object.keys(process.env)) {
  if (/^(?:TS_|NATS_|SENTRY_)/.test(key)) {
    delete process.env[key];
  }
}
const channelLimits = {
  TS_CHANNELS_INBOUND_RATE: "1000000",
  TS_CHANNELS_INBOUND_BURST: "1000000",
  TS_CHANNELS_SEND_QUEUE: "65536",
};
const channelLimitsLabel = "inbound rate 1,000,000/s, inbound burst 1,000,000, send queue 65,536 frames (defaults 50/s, 100, 256)";
Object.assign(process.env, {
  NO_PROXY: "127.0.0.1,localhost",
  no_proxy: "127.0.0.1,localhost",
  TS_NATS_REPLICAS: "3",
  ...channelLimits,
});

const loopback = "127.0.0.1";
const abort = new AbortController();
const children = new Set<ChildProcess>();
const secret = () => randomBytes(24).toString("hex");
const cluster = "bench_" + secret();
const clientPassword = secret();
const routePassword = secret();
const regions = [
  { name: "gru-1", region: "gru", user: "ts_gru", password: secret() },
  { name: "fra-1", region: "fra", user: "ts_fra", password: secret() },
] as const;
const stop = () => abort.abort();
process.once("SIGINT", stop);
process.once("SIGTERM", stop);

function launch(binary: string, argv: string[], env: NodeJS.ProcessEnv, benchmark = false): Promise<number> {
  abort.signal.throwIfAborted();
  const child = spawn(binary, argv, { env, stdio: benchmark ? "inherit" : "ignore" });
  children.add(child);
  return new Promise<number>((resolve) => {
    child.once("error", (error) => {
      console.error(`Could not run ${binary} (${error.message})`);
      children.delete(child);
      stop();
      resolve(1);
    });
    child.once("exit", (code) => {
      children.delete(child);
      if (!benchmark && !abort.signal.aborted) {
        console.error("A local broker exited unexpectedly.");
        stop();
      }
      resolve(code ?? 1);
    });
  });
}

async function waitForCluster(monitors: number[]): Promise<void> {
  const deadline = Date.now() + 30_000;
  while (Date.now() < deadline) {
    abort.signal.throwIfAborted();
    const leaders = await Promise.all(monitors.map(async (port) => {
      try {
        const response = await fetch(`http://${loopback}:${port}/jsz`, { signal: AbortSignal.timeout(1000) });
        const { meta_cluster: meta } = await response.json() as { meta_cluster?: { leader?: string; cluster_size?: number } };
        return meta?.cluster_size === 3 ? meta.leader : undefined;
      } catch {
        return undefined;
      }
    }));
    if (leaders[0] && new Set(leaders).size === 1) {
      return;
    }
    await delay(100, undefined, { signal: abort.signal });
  }
  throw new Error("The three JetStream nodes did not elect a common leader in 30 seconds.");
}

type Route = { remote_name?: string; port?: number; rtt?: string };

async function verifyRoutes(monitors: number[], names: string[], relays: RouteRelay[], rttMs: number): Promise<string> {
  const deadline = Date.now() + 30_000;
  for (;;) {
    abort.signal.throwIfAborted();
    const problems: string[] = [];
    const rtts: number[] = [];
    let total = 0;
    for (const [index, port] of monitors.entries()) {
      let routes: Route[] = [];
      try {
        const response = await fetch(`http://${loopback}:${port}/routez`, { signal: AbortSignal.timeout(1000) });
        routes = ((await response.json()) as { routes?: Route[] }).routes ?? [];
      } catch {
        problems.push(`${names[index]} monitor unavailable`);
        continue;
      }
      const peers = new Set(routes.map((route) => route.remote_name));
      for (const [peer, name] of names.entries()) {
        if (peer !== index && !peers.has(name)) {
          problems.push(`${names[index]} has no route to ${name}`);
        }
      }
      for (const route of routes) {
        total++;
        const peer = names.indexOf(route.remote_name ?? "");
        const relayed = peer >= 0 && peer !== index && (route.port === relays[peer]!.port || relays[index]!.upstreamPorts.has(route.port ?? -1));
        if (!relayed) {
          problems.push(`${names[index]} route to ${route.remote_name} on port ${route.port} bypasses the relays`);
        }
        const rtt = parseDurationMs(route.rtt ?? "");
        if (rtt === undefined) {
          problems.push(`${names[index]} route to ${route.remote_name} has no RTT yet`);
        } else {
          rtts.push(rtt);
          if (rtt < rttMs * 0.9) {
            problems.push(`${names[index]} route to ${route.remote_name} measures ${route.rtt}, below ${rttMs} ms`);
          }
        }
      }
    }
    if (problems.length === 0) {
      const links = relays.reduce((sum, relay) => sum + relay.links(), 0);
      return `${total / 2} route connections, all through ${links} relay links; route RTT ${Math.min(...rtts).toFixed(1)}-${Math.max(...rtts).toFixed(1)} ms`;
    }
    if (Date.now() > deadline) {
      throw new Error(`Route relays could not be verified: ${problems.slice(0, 4).join("; ")}`);
    }
    await delay(200, undefined, { signal: abort.signal });
  }
}

type Connection = { authorized_user?: string; name?: string };

async function verifyAttachments(monitors: number[], names: string[]): Promise<string> {
  const deadline = Date.now() + 30_000;
  for (;;) {
    abort.signal.throwIfAborted();
    const problems: string[] = [];
    const counts: string[] = [];
    for (const [index, port] of monitors.entries()) {
      let connections: Connection[] = [];
      try {
        const response = await fetch(`http://${loopback}:${port}/connz?auth=true&limit=1024`, { signal: AbortSignal.timeout(1000) });
        connections = ((await response.json()) as { connections?: Connection[] }).connections ?? [];
      } catch {
        problems.push(`${names[index]} monitor unavailable`);
        continue;
      }
      const expected = regions[index]?.user;
      const users = connections.map((connection) => connection.authorized_user ?? "").filter((user) => user.startsWith("ts_"));
      const foreign = users.filter((user) => user !== expected);
      if (foreign.length > 0) {
        problems.push(`${names[index]} serves ${foreign.length} connection(s) from ${[...new Set(foreign)].join(", ")}`);
      }
      if (expected !== undefined && users.length === 0) {
        problems.push(`${names[index]} has no ${expected} connection yet`);
      }
      counts.push(`${names[index]!.slice(-1)}=${users.length}${expected === undefined ? "" : ` ${expected}`}`);
    }
    if (problems.length === 0) {
      return `TerraScale broker connections by broker index: ${counts.join(", ")}`;
    }
    if (Date.now() > deadline) {
      throw new Error(`TerraScale broker attachments could not be verified: ${problems.join("; ")}`);
    }
    await delay(200, undefined, { signal: abort.signal });
  }
}

async function startRegionalApis(root: string, ports: number[], clients: number[], nodes: ClusterNode[]): Promise<{ base: string[]; key: string }> {
  const secrets = join(root, "secrets");
  const mail = join(root, "mail");
  mkdirSync(secrets, { mode: 0o700 });
  mkdirSync(mail);
  const writeSecret = (name: string): string => {
    const file = join(secrets, name);
    writeFileSync(file, secret() + "\n", { mode: 0o600 });
    return file;
  };
  const peersFile = join(root, "peers.json");
  writeFileSync(peersFile, JSON.stringify(regions.map((node, index) => ({ nodeId: node.name, region: node.region, host: loopback, internalHttpPort: ports[index * 2 + 1] }))));
  const shared = {
    TS_MASTER_KEY_FILE: writeSecret("master_key"),
    TS_PEER_SECRET_FILE: writeSecret("peer_secret"),
    TS_PEERS_FILE: peersFile,
    TS_INTERNAL_BIND: loopback,
    TS_REPLICATION_INTERVAL_MS: "250",
    TS_TENANCY_AUTHORITY_NODE: regions[0].name,
    TS_OIDC_ISSUER: "http://messaging-bench.test",
    TS_SMTP_CAPTURE_DIR: mail,
    TS_AUTH_RATE_LIMIT_PER_MINUTE: "6000",
    TS_STRIPE_WEBHOOK_SECRET: serverLimits.stripeWebhookSecret,
    TS_STRIPE_PRICE_PRO: serverLimits.stripeProPriceId,
    TS_NATS_REPLICAS: "3",
    ...channelLimits,
  };
  const dotnetRoot = resolveDotnetRoot();
  for (const [index, node] of regions.entries()) {
    const brokers = Object.fromEntries(regions.map((other, i) => [other.region, `nats://${node.user}:${node.password}@${loopback}:${clients[i]}`]));
    const dataDir = join(root, `${node.name}-data`);
    mkdirSync(dataDir);
    nodes.push(new ClusterNode(serverBinary, dotnetRoot, {
      name: node.name,
      region: node.region,
      port: ports[index * 2]!,
      internalPort: ports[index * 2 + 1]!,
      dataDir,
      env: { ...shared, TS_INTERNAL_PORT: String(ports[index * 2 + 1]), TS_NATS_URL: JSON.stringify(brokers) },
    }));
  }
  for (const [index, node] of nodes.entries()) {
    node.start(hostLauncher(index));
  }
  await Promise.all(nodes.map((node) => node.waitReady(60_000)));
  const [home, away] = nodes.map((node) => new HttpClient(node.url)) as [HttpClient, HttpClient];
  const registered = expectJson(await home.post("/auth/register", { email: `messaging-${secret().slice(0, 8)}@example.com`, password: secret(), name: "messaging" }), 201, "register");
  const userToken = str(registered["token"], "token");
  expectJson(await home.post("/projects", { name: "personal" }, { token: userToken }), 201, "personal project");
  await upgradeToPro(home, str(field(registered, "user.id", "messaging"), "owner"));
  const projectId = str(expectJson(await home.post("/projects", { name: "messaging" }, { token: userToken }), 201, "project")["id"], "project.id");
  const created = expectJson(await home.post(`/projects/${projectId}/databases`, { name: "qdb", regions: regions.map((node) => node.region) }, { token: userToken }), 201, "replicated database");
  const placed = JSON.stringify(Array.isArray(created["regions"]) ? [...created["regions"]].sort() : created["regions"]);
  if (placed !== JSON.stringify(regions.map((node) => node.region).sort())) {
    throw new Error(`The database was placed in ${placed}, expected both regions.`);
  }
  const key = (await createKey(home, { userToken, projectId }, "messaging-key")).secret;
  const deadline = Date.now() + 30_000;
  for (;;) {
    abort.signal.throwIfAborted();
    const listed = await Promise.all([home, away].map(async (http) => {
      const response = await http.get("/databases", { token: key });
      return response.status === 200 && response.text.includes(`"qdb"`);
    }));
    if (listed.every(Boolean)) {
      break;
    }
    if (Date.now() > deadline) {
      throw new Error("The second API did not accept the replicated key and database within 30 seconds.");
    }
    await delay(150, undefined, { signal: abort.signal });
  }
  return { base: nodes.map((node) => `${node.url}/databases/qdb`), key };
}

async function run(): Promise<number> {
  const root = mkdtempSync(join(tmpdir(), "terrascale-messaging-"));
  const exits: Promise<number>[] = [];
  let ports: Awaited<ReturnType<typeof reservePorts>> | undefined;
  let server: ServerProcess | undefined;
  const nodes: ClusterNode[] = [];
  const relays: RouteRelay[] = [];
  const terminate = () => {
    for (const child of children) {
      child.kill("SIGTERM");
    }
  };
  abort.signal.addEventListener("abort", terminate, { once: true });
  try {
    ports = await reservePorts(regionalRtt === undefined ? 9 : crossRegion ? 16 : 12);
    const clients = ports.ports.slice(0, 3);
    const routers = ports.ports.slice(3, 6);
    const monitors = ports.ports.slice(6, 9);
    const names = clients.map((_, index) => `${cluster}_${index}`);
    if (regionalRtt !== undefined) {
      for (const [index, port] of ports.ports.slice(9, 12).entries()) {
        relays.push(await startRouteRelay(loopback, port, routers[index]!, regionalRtt / 2));
      }
    }
    const advertised = regionalRtt === undefined ? routers : relays.map((relay) => relay.port);
    const routes = advertised.map((port) => `nats-route://route:${routePassword}@${loopback}:${port}`);
    for (const [index, port] of clients.entries()) {
      const config = join(root, `node-${index}.conf`);
      writeFileSync(config, JSON.stringify({
        server_name: names[index],
        listen: `${loopback}:${port}`,
        http: `${loopback}:${monitors[index]}`,
        authorization: crossRegion
          ? { users: [{ user: "bench", password: clientPassword }, ...regions.map(({ user, password }) => ({ user, password }))] }
          : { user: "bench", password: clientPassword },
        jetstream: { store_dir: join(root, `store-${index}`) },
        cluster: {
          name: cluster,
          listen: `${loopback}:${routers[index]}`,
          advertise: `${loopback}:${advertised[index]}`,
          no_advertise: true,
          authorization: { user: "route", password: routePassword },
          routes: routes.filter((_, i) => i !== index),
        },
      }), { mode: 0o600 });
      const launcher = hostLauncher(index);
      exits.push(launcher
        ? launch(launcher[0], [...launcher.slice(1), brokerBinary, "-c", config], { ...process.env, GOMAXPROCS: "1" })
        : launch(brokerBinary, ["-c", config], process.env));
    }
    await waitForCluster(monitors);
    if (regionalRtt !== undefined) {
      console.log(`Route relays verified before the run: ${await verifyRoutes(monitors, names, relays, regionalRtt)}.`);
    }
    const url = `nats://bench:${clientPassword}@${loopback}:${clients[0]}`;
    if (crossRegion) {
      const apis = await startRegionalApis(root, ports.ports.slice(12, 16), clients, nodes);
      console.log(`Two replicated TerraScale APIs ready: ${regions[0].name} on broker 0 publishes, ${regions[1].name} on broker 1 subscribes, one tenant and database in both regions. ${await verifyAttachments(monitors, names)}. WebSocket limits raised: ${channelLimitsLabel}.`);
      const finished = launch(join(import.meta.dirname, "messaging-bench"), [
        "--target=both",
        "--nats-replicas=3",
        "--cross-region-pubsub",
        `--simulated-route-rtt-ms=${regionalRtt}`,
        `--nats-sub-url=nats://bench:${clientPassword}@${loopback}:${clients[1]}`,
        `--ts-sub-base-url=${apis.base[1]}`,
        `--ts-channel-limits=${channelLimitsLabel}`,
        ...args,
      ], { ...process.env, NATS_URL: url, TS_DB_BASE_URL: apis.base[0], TS_API_KEY: apis.key }, true);
      exits.push(finished);
      const result = await finished;
      if (abort.signal.aborted) {
        return 1;
      }
      console.log(`After the run: ${await verifyAttachments(monitors, names)}; route relays ${await verifyRoutes(monitors, names, relays, regionalRtt!)}.`);
      for (const node of nodes) {
        if (node.exited !== undefined) {
          throw new Error(`${node.spec.name} exited during the run (code ${String(node.exited.code)}).`);
        }
      }
      return result;
    }
    process.env.TS_NATS_URL = url;
    server = await ServerProcess.create(serverBinary);
    server.start(hostLauncher(0));
    await server.waitUntilReady(30_000);
    const tenant = await createTenant(new HttpClient(server.baseUrl), "messaging", "qdb", true);
    console.log("Local R3 cluster ready. Both targets share three loopback brokers and connect only to the first one. WebSocket rate and burst are 1M, with a 65,536-frame send queue.");
    const regional = regionalRtt === undefined ? [] : ["--match-native-leaders", `--simulated-route-rtt-ms=${regionalRtt}`];
    const finished = launch(join(import.meta.dirname, "messaging-bench"), ["--target=both", "--nats-replicas=3", "--verify-dispatch", ...regional, `--ts-channel-limits=${channelLimitsLabel}`, ...args], {
      ...process.env,
      NATS_URL: url,
      TS_DB_BASE_URL: server.baseUrl + "/databases/qdb",
      TS_API_KEY: tenant.key,
    }, true);
    exits.push(finished);
    const result = await finished;
    if (abort.signal.aborted) {
      return 1;
    }
    if (regionalRtt !== undefined) {
      console.log(`Route relays verified after the run: ${await verifyRoutes(monitors, names, relays, regionalRtt)}.`);
    }
    return result;
  } finally {
    try {
      await Promise.all([server?.stop(), ...nodes.map((node) => node.stop())]);
    } finally {
      stop();
      terminate();
      const timeout = setTimeout(() => {
        for (const child of children) {
          child.kill("SIGKILL");
        }
      }, 5000);
      await Promise.all(exits);
      clearTimeout(timeout);
      await Promise.all(relays.map((relay) => relay.close()));
      await ports?.release();
      rmSync(root, { recursive: true, force: true });
    }
  }
}

try {
  process.exitCode = await run();
} catch (error) {
  if (!abort.signal.aborted || !(error instanceof Error) || error.name !== "AbortError") {
    console.error(error instanceof Error ? error.message : "Local benchmark failed.");
  }
  process.exitCode = 1;
}
