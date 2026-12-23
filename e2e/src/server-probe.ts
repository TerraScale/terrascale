import { execFile } from "node:child_process";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { promisify } from "node:util";
import { resolveServerBinary, ServerProcess } from "./server.ts";

const run = promisify(execFile);
const project = fileURLToPath(new URL("../probe", import.meta.url));
const assembly = "TerraScale.E2e.Probe";

let built: Promise<string> | undefined;

async function build(binary: string): Promise<string> {
  try {
    await run("dotnet", ["build", path.join(project, `${assembly}.csproj`), "-c", "Release", "--nologo", `-p:ServerDirectory=${path.dirname(binary)}`]);
  } catch (error) {
    throw new Error(`the server probe did not build: ${error instanceof Error && "stdout" in error ? String(error.stdout) : String(error)}`);
  }
  return path.join(project, "bin", "Release", "net11.0", `${assembly}.dll`);
}

export async function startProbedServer(configure: (server: ServerProcess) => Promise<Readonly<Record<string, string>>>): Promise<ServerProcess> {
  const binary = resolveServerBinary();
  const probe = await (built ??= build(binary));
  const server = await ServerProcess.create(binary);
  try {
    server.start({ ...(await configure(server)), DOTNET_STARTUP_HOOKS: probe, ASPNETCORE_HOSTINGSTARTUPASSEMBLIES: assembly });
    await server.waitUntilReady(60_000);
    return server;
  } catch (error) {
    const log = server.logs.dump();
    await server.stop();
    throw new Error(`probed server failed to start: ${error instanceof Error ? error.message : String(error)}\n${log}`);
  }
}
