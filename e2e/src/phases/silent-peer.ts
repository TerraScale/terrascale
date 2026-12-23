import { randomBytes } from "node:crypto";
import fs from "node:fs";
import http from "node:http";
import os from "node:os";
import path from "node:path";
import { arr, ok, obj, str } from "../assert.ts";
import { ClusterNode } from "../cluster.ts";
import type { Context } from "../context.ts";
import { expectJson, HttpClient } from "../http.ts";
import type { Step } from "../runner.ts";
import { reservePorts, resolveDotnetRoot, resolveServerBinary, startLimitMs } from "../server.ts";
import { createTenant } from "../tenant.ts";

const delay = (ms: number): Promise<void> => new Promise((resolve) => setTimeout(resolve, ms));

class SilentDownloads {
  silent = false;
  held = 0;
  closed = 0;
  readonly server: http.Server;

  constructor(target: number) {
    this.server = http.createServer((req, res) => {
      if (this.silent && /^\/internal\/replication\/(blobs|snapshot)\//.test(req.url ?? "")) {
        this.held += 1;
        req.socket.once("close", () => (this.closed += 1));
        return;
      }
      const upstream = http.request({ host: "127.0.0.1", port: target, method: req.method, path: req.url, headers: req.headers }, (answer) => {
        res.writeHead(answer.statusCode ?? 502, answer.headers);
        answer.pipe(res);
      });
      upstream.on("error", () => res.destroy());
      req.pipe(upstream);
    });
  }

  listen(port: number): Promise<void> {
    return new Promise((resolve) => this.server.listen(port, "127.0.0.1", resolve));
  }

  close(): void {
    this.server.closeAllConnections();
    this.server.close();
  }
}

export async function silentPeerPhase(_ctx: Context, step: Step): Promise<void> {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), "terrascale-silent-e2e-"));
  const nodes: ClusterNode[] = [];
  const [pA, iA, pB, iB, proxyPort] = (await reservePorts(5)).ports;
  ok(pA !== undefined && iA !== undefined && pB !== undefined && iB !== undefined && proxyPort !== undefined, "five reserved ports");
  const proxy = new SilentDownloads(iB);
  try {
    await proxy.listen(proxyPort);
    const peerSecret = `silent-peer-${randomBytes(24).toString("hex")}`;
    const secretFile = path.join(root, "peer_secret");
    fs.writeFileSync(secretFile, peerSecret, { mode: 0o600 });
    const masterFile = path.join(root, "master_key");
    fs.writeFileSync(masterFile, `silent-master-${randomBytes(24).toString("hex")}`, { mode: 0o600 });
    const peers = (portOfB: number): string => {
      const file = path.join(root, `peers-${portOfB}.json`);
      fs.writeFileSync(file, JSON.stringify([
        { nodeId: "gru-1", region: "gru", host: "127.0.0.1", internalHttpPort: iA },
        { nodeId: "gru-2", region: "gru", host: "127.0.0.1", internalHttpPort: portOfB },
      ]));
      return file;
    };
    const makeNode = (name: string, port: number, internalPort: number, peersFile: string): ClusterNode => {
      const dataDir = path.join(root, `${name}-data`);
      fs.mkdirSync(dataDir, { recursive: true });
      const node = new ClusterNode(resolveServerBinary(), resolveDotnetRoot(), {
        name, region: "gru", port, internalPort, dataDir,
        env: {
          TS_INTERNAL_PORT: String(internalPort), TS_INTERNAL_BIND: "127.0.0.1", TS_PEER_SECRET_FILE: secretFile, TS_MASTER_KEY_FILE: masterFile,
          TS_PEERS_FILE: peersFile, TS_REPLICATION_INTERVAL_MS: "250", TS_REPLICATION_RPC_TIMEOUT_MS: "3000", TS_OIDC_ISSUER: "http://silent-cluster.test",
          TS_TENANCY_AUTHORITY_NODE: "gru-2", TS_CONTAINERS_AUTHORITY_NODE: "gru-2", TS_S3_LOCAL_DIR: path.join(root, `${name}-s3`),
        },
      });
      nodes.push(node);
      return node;
    };
    const a = makeNode("gru-1", pA, iA, peers(proxyPort));
    const b = makeNode("gru-2", pB, iB, peers(iB));
    const onA = new HttpClient(a.url);
    const onB = new HttpClient(b.url);
    const aInternal = new HttpClient(str(a.internalUrl, "gru-1 internal"));
    const lastHeardOfB = async (): Promise<number> => {
      const status = expectJson(await aInternal.get("/internal/replication/status", { headers: { "x-terrascale-peer-secret": peerSecret } }), 200, "gru-1 replication status");
      const peer = arr(status["peers"], "peers").map((p) => obj(p, "peer")).find((p) => p["node"] === "gru-2");
      return Date.parse(str(peer?.["lastSuccessAt"], "gru-2 lastSuccessAt"));
    };

    await step("a peer that holds file downloads open does not stop replication rounds, and the file arrives once it answers", async () => {
      a.start();
      b.start();
      await Promise.all([a.waitReady(startLimitMs), b.waitReady(startLimitMs)]);
      try {
        const { projectId, key: token } = await createTenant(onB, "silent", "main");
        const bucket = `/projects/${projectId}/buckets/files`;
        expectJson(await onB.post(`/projects/${projectId}/buckets`, { name: "files" }, { token }), 201, "create bucket on gru-2");
        const file = randomBytes(256 * 1024);
        proxy.silent = true;
        expectJson(await onB.send("PUT", `${bucket}/objects/a.bin`, { token, body: file }), 200, "upload on gru-2");
        const asked = Date.now();
        while (proxy.held === 0) {
          ok(Date.now() - asked < 60_000, "gru-1 asks gru-2 for the file bytes within 60 s");
          await onA.binary(`${bucket}/objects/a.bin`, token).catch(() => undefined);
          await delay(500);
        }
        const heldAt = Date.now();
        await delay(8_000);
        ok(Date.now() - (await lastHeardOfB()) < 5_000, "gru-1 still runs rounds with gru-2 while a file download from it is held open");
        while (proxy.closed < proxy.held) {
          ok(Date.now() - heldAt < 30_000, `gru-1 gives up a held download within its 3 s answer limit (held ${proxy.held}, closed ${proxy.closed})`);
          await delay(250);
        }
        proxy.silent = false;
        const healed = Date.now();
        for (;;) {
          const read = await onA.binary(`${bucket}/objects/a.bin`, token);
          if (read.status === 200 && read.bytes.equals(file)) {
            break;
          }
          ok(Date.now() - healed < 90_000, `gru-1 serves the file once gru-2 answers again (last status ${read.status})`);
          await delay(1_000);
        }
      } catch (error) {
        throw new Error(`${error instanceof Error ? error.message : String(error)}\n${a.logs.dump()}`);
      }
    });
  } finally {
    proxy.close();
    await Promise.all(nodes.map((node) => node.stop()));
    fs.rmSync(root, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 });
  }
}
