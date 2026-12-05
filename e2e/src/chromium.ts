import { spawnSync, type ChildProcess } from "node:child_process";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";

const runs = (binary: string): boolean => spawnSync(binary, ["--version"], { stdio: "ignore", timeout: 15_000 }).status === 0;

const onPath = (name: string): string | undefined => {
  const found = spawnSync("which", [name], { encoding: "utf8" });
  return found.status === 0 && found.stdout.trim().length > 0 ? found.stdout.trim() : undefined;
};

const newestFirst = (dir: string, pattern: RegExp, binaries: (entry: string) => string[]): string[] => {
  if (!fs.existsSync(dir)) {
    return [];
  }
  const version = (entry: string): number[] => (pattern.exec(entry)?.[1] ?? "0").split(".").map(Number);
  const compare = (a: number[], b: number[]): number => a.reduce((acc, n, i) => (acc !== 0 ? acc : (b[i] ?? 0) - n), 0);
  return fs.readdirSync(dir).filter((entry) => pattern.test(entry)).sort((a, b) => compare(version(a), version(b))).flatMap(binaries);
};

export function findChromium(): string | undefined {
  const fromEnv = process.env["TS_E2E_BROWSER"];
  if (fromEnv !== undefined && fromEnv.length > 0) {
    return fs.existsSync(fromEnv) ? fromEnv : onPath(fromEnv);
  }
  const playwright = path.join(os.homedir(), ".cache", "ms-playwright");
  const candidates = (): Iterable<string | undefined> => [
    ...["chromium", "google-chrome", "chromium-browser"].map(onPath),
    ...newestFirst(playwright, /^chromium-(\d+)$/, (e) => ["chrome-linux64", "chrome-linux"].map((d) => path.join(playwright, e, d, "chrome"))),
    ...newestFirst("/nix/store", /^[a-z0-9]{32}-chromium-(\d+(?:\.\d+)+)$/, (e) => [path.join("/nix/store", e, "bin", "chromium")]),
  ];
  for (const candidate of candidates()) {
    if (candidate !== undefined && fs.existsSync(candidate) && runs(candidate)) {
      return candidate;
    }
  }
  return undefined;
}

export const waitForDevtools = (child: ChildProcess, timeoutMs: number): Promise<string> =>
  new Promise((resolve, reject) => {
    let output = "";
    const timer = setTimeout(() => finish(new Error(`chromium did not expose DevTools within ${timeoutMs}ms: ${output.slice(-600)}`)), timeoutMs);
    const onData = (chunk: Buffer): void => {
      output += chunk.toString("utf8");
      const match = /DevTools listening on (ws:\/\/\S+)/.exec(output);
      if (match?.[1] !== undefined) {
        finish(match[1]);
      }
    };
    const onExit = (code: number | null): void => finish(new Error(`chromium exited with code ${String(code)}: ${output.slice(-600)}`));
    const finish = (value: string | Error): void => {
      clearTimeout(timer);
      child.stderr?.off("data", onData);
      child.off("exit", onExit);
      if (value instanceof Error) {
        reject(value);
      } else {
        resolve(value);
      }
    };
    child.stderr?.on("data", onData);
    child.once("exit", onExit);
  });
