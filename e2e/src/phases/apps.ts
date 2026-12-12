import { execFile } from "node:child_process";
import { mkdtemp, readFile, rm } from "node:fs/promises";
import { request, type IncomingMessage } from "node:http";
import { tmpdir } from "node:os";
import path from "node:path";
import { text } from "node:stream/consumers";
import { promisify } from "node:util";
import { equal, ok, str } from "../assert.ts";
import type { Context } from "../context.ts";
import { expectJson, expectStatus } from "../http.ts";
import type { Step } from "../runner.ts";
import { cliDll, serverIdentity } from "../server.ts";

const run = promisify(execFile);

let starterPromise: Promise<Buffer> | undefined;

export function buildStarter(name = "brew"): Promise<Buffer> {
  if (starterPromise !== undefined) {
    return starterPromise;
  }
  starterPromise = (async () => {
    const root = await mkdtemp(path.join(tmpdir(), "terrascale-e2e-app-"));
    try {
      const cwd = path.join(root, name);
      await run("dotnet", [cliDll, "new", cwd]);
      await run("dotnet", [cliDll, "build", cwd]);
      return await readFile(path.join(cwd, "bin", `${name}.wasm`));
    } finally {
      await rm(root, { recursive: true, force: true });
    }
  })();
  return starterPromise;
}

export async function appsPhase(ctx: Context, step: Step): Promise<void> {
  await step("deploy the starter, vote and retain the active app and state after a rejected release", async () => {
    const { http } = ctx;
    const { token } = await ctx.ensureSession();
    const { a } = await ctx.ensureProjects();
    const name = "brew";
    const app = `/projects/${a.id}/apps/${name}`;
    const component = await buildStarter(name);
    const placement = { regions: [serverIdentity.region], primaryRegion: serverIdentity.region };
    const deploy = (bytes: Buffer) => http.post(`${app}/deploy`, { component: bytes.toString("base64"), placement }, { token });
    const deployed = expectJson(await deploy(component), 200, "deploy starter");
    try {
      const version = str(deployed["version"], "deployed version");
      const origin = new URL(str(deployed["url"], "app URL"));
      const visit = async (method: "GET" | "POST", route: string): Promise<string> => {
        const headers = method === "POST"
          ? { Host: origin.host, Origin: origin.origin, "Content-Type": "application/x-www-form-urlencoded" }
          : { Host: origin.host };
        const response = await new Promise<IncomingMessage>((resolve, reject) => {
          request(http.baseUrl + route, { method, headers, signal: AbortSignal.timeout(15_000) }, resolve)
            .on("error", reject).end();
        });
        const body = await text(response);
        equal(response.statusCode, 200, `${method} ${route} ${body.slice(0, 200)}`);
        equal(response.headers["x-app-version"], version, "active app version");
        equal(response.headers["x-app-primary-region"], serverIdentity.region, "app writer region");
        return body;
      };

      const page = await visit("GET", "/");
      const action = str(/action="(\/_actions\/coffee\?[^"]+)"/.exec(page)?.[1], "coffee form action");
      const voted = await visit("POST", action.replaceAll("&amp;", "&"));
      ok(voted.includes("1 vote in total"), "starter shows the recorded vote");
      const rejected = expectJson(await deploy(component.subarray(0, 8)), 400, "deploy truncated starter");
      equal(rejected["code"], "invalid_app", "rejected release");
      equal(JSON.parse(await visit("GET", "/api/results")), { coffee: 1, tea: 0, total: 1 }, "retained poll results");
    } finally {
      expectStatus(await http.delete(app, { token }), 200, "delete starter");
    }
  });
}
