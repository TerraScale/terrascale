import fs from "node:fs";
import path from "node:path";
import { resolveDotnetRoot } from "./server.ts";

export function resolvePreviousServerBinary(): string | undefined {
  const fromEnv = process.env["TS_PREVIOUS_SERVER_BIN"];
  if (fromEnv === undefined || fromEnv.length === 0) {
    if (process.env["GITHUB_ACTIONS"] === "true") {
      throw new Error("TS_PREVIOUS_SERVER_BIN is not set, so the steps beside the live server would not run; add this phase to phasesBesideTheLiveServer in e2e/run.ts");
    }
    return undefined;
  }
  const resolved = path.resolve(fromEnv);
  if (!fs.existsSync(resolved)) {
    throw new Error(`TS_PREVIOUS_SERVER_BIN points to a missing file: ${resolved}`);
  }
  return resolved;
}

export function resolveRuntimeOf(binary: string): string | undefined {
  const own = path.join(path.dirname(binary), "dotnet");
  return fs.existsSync(own) ? own : resolveDotnetRoot();
}
