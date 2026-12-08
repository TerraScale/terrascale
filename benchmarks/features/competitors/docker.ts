import { spawnSync } from "node:child_process";
import { createHash, randomBytes } from "node:crypto";
import fs from "node:fs";
import net from "node:net";
import path from "node:path";

export function freePort(): Promise<number> {
  return new Promise((resolve, reject) => {
    const srv = net.createServer();
    srv.unref();
    srv.on("error", reject);
    srv.listen(0, "127.0.0.1", () => {
      const addr = srv.address();
      if (addr === null || typeof addr === "string") {
        srv.close();
        reject(new Error("could not allocate free loopback port"));
        return;
      }
      const port = addr.port;
      srv.close(() => resolve(port));
    });
  });
}

export function docker(args: readonly string[], allowFail = false): { status: number; stdout: string; stderr: string } {
  const res = spawnSync("docker", args, { encoding: "utf8" });
  const status = res.status ?? 1;
  const stdout = (res.stdout ?? "").trim();
  const stderr = (res.stderr ?? "").trim();
  if (!allowFail && status !== 0) {
    throw new Error(`docker ${args.join(" ")} failed (${status}): ${stderr || stdout}`);
  }
  return { status, stdout, stderr };
}

export class DockerStack {
  readonly id: string;
  readonly network: string;
  readonly #containers: string[] = [];
  #cleaned = false;

  private constructor(id: string) {
    this.id = id;
    this.network = `tsb-net-${id}`;
  }

  static create(prefix: string): DockerStack {
    const id = `${prefix}-${randomBytes(4).toString("hex")}`;
    const stack = new DockerStack(id);
    docker(["network", "create", stack.network]);
    return stack;
  }

  name(suffix: string): string {
    return `tsb-${this.id}-${suffix}`;
  }

  runDetached(suffix: string, args: readonly string[]): string {
    const containerName = this.name(suffix);
    this.#containers.push(containerName);
    docker(["run", "-d", "--name", containerName, "--network", this.network, ...args]);
    return containerName;
  }

  runOnce(args: readonly string[]): string {
    return docker(["run", "--rm", "--network", this.network, ...args]).stdout;
  }

  logs(suffix: string): string {
    const res = docker(["logs", "--tail", "80", this.name(suffix)], true);
    return `${res.stdout}\n${res.stderr}`.trim();
  }

  cleanup(): void {
    if (this.#cleaned) {
      return;
    }
    this.#cleaned = true;
    for (const container of [...this.#containers].reverse()) {
      docker(["rm", "-fv", container], true);
    }
    docker(["network", "rm", this.network], true);
  }
}

export async function ensureBinary(
  cacheDir: string,
  binaryName: string,
  archiveUrl: string,
  expectedSha256: string,
  extractCmd: (archivePath: string, destDir: string) => void,
): Promise<string> {
  const binDir = path.join(cacheDir, "bin");
  fs.mkdirSync(binDir, { recursive: true });
  const target = path.join(binDir, binaryName);
  if (fs.existsSync(target)) {
    return target;
  }
  const archivePath = path.join(binDir, `${binaryName}.archive`);
  const res = await fetch(archiveUrl, { redirect: "follow", signal: AbortSignal.timeout(120_000) });
  if (!res.ok) {
    throw new Error(`download ${archiveUrl} failed: ${res.status}`);
  }
  const bytes = new Uint8Array(await res.arrayBuffer());
  const actualSha = createHash("sha256").update(bytes).digest("hex");
  if (actualSha !== expectedSha256) {
    throw new Error(`sha256 mismatch for ${binaryName}: expected ${expectedSha256}, got ${actualSha}`);
  }
  fs.writeFileSync(archivePath, bytes);
  try {
    extractCmd(archivePath, binDir);
  } finally {
    fs.rmSync(archivePath, { force: true });
  }
  if (!fs.existsSync(target)) {
    throw new Error(`extraction did not produce ${target}`);
  }
  fs.chmodSync(target, 0o755);
  return target;
}

export async function waitFor(label: string, timeoutMs: number, probe: () => Promise<boolean>): Promise<void> {
  const deadline = Date.now() + timeoutMs;
  let lastErr = "not ready";
  while (Date.now() < deadline) {
    try {
      if (await probe()) {
        return;
      }
    } catch (error) {
      lastErr = error instanceof Error ? error.message : String(error);
    }
    await new Promise((resolve) => setTimeout(resolve, 150));
  }
  throw new Error(`timed out waiting for ${label} after ${timeoutMs}ms (${lastErr})`);
}
