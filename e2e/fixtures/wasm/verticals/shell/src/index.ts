import { callHostRaw, readInputFrame, writeOutputFrame, type HostFunctionName } from "../../../../../../sdk/guest-ts/src/index.ts";

const encoder = new TextEncoder();
const decoder = new TextDecoder();

type HostReply = {
  ok: boolean;
  result?: unknown;
  error?: { code: string; message: string; retryable: boolean };
};

function readInput() {
  const frame = readInputFrame();
  if (!frame.ok) throw new Error(frame.error.message);
  return frame.data;
}

function callHost(name: HostFunctionName, meta: Record<string, unknown>, body?: Uint8Array): { reply: HostReply; body: Uint8Array } {
  const response = callHostRaw(name, meta, body);
  if (!response.ok) return { reply: { ok: false, error: response.error }, body: new Uint8Array() };
  return { reply: { ok: true, result: response.data.result }, body: response.data.body };
}

function writeOutput(meta: Record<string, unknown>, body?: Uint8Array): number {
  const written = writeOutputFrame(meta, body);
  if (!written.ok) throw new Error(written.error.message);
  return 0;
}

function writeJson(status: number, payload: unknown, extraHeaders: [string, string][] = []): number {
  const body = encoder.encode(JSON.stringify(payload));
  return writeOutput({ status, headers: [["content-type", "application/json"], ...extraHeaders] }, body);
}

function errorStatus(reply: HostReply): number {
  switch (reply.error?.code) {
    case "invalid_request":
      return 400;
    case "not_found":
      return 404;
    case "forbidden":
    case "blocked_address":
      return 403;
    case "conflict":
      return 409;
    case "precondition_failed":
      return 412;
    case "limit_exceeded":
    case "quota_exceeded":
      return 429;
    case "timeout":
      return 504;
    default:
      return 502;
  }
}

function replyJson(reply: HostReply): number {
  if (!reply.ok) {
    return writeJson(errorStatus(reply), { ok: false, error: reply.error });
  }
  return writeJson(200, { ok: true, result: reply.result });
}

function themeBase(meta: Record<string, unknown>): string {
  const shared = meta["sharedAssets"] as Record<string, unknown> | undefined;
  const theme = shared?.["theme"];
  return typeof theme === "string" ? theme : "";
}

export function describe_manifest(): number {
  return writeOutput({
    menu: [
      {
        id: "home",
        path: "/",
        icon: "layout-grid",
        order: 1,
        label: { "pt-BR": "Inicio", en: "Home" },
        permission: "shell.view",
      },
    ],
    permissions: [{ id: "shell.view", label: "View shell" }],
    tools: [
      {
        name: "shell_echo",
        export: "handle_tool",
        description: { "pt-BR": "Retorna o contexto da shell", en: "Returns shell context" },
        input: {
          type: "object",
          properties: {
            op: { type: "string" },
            depth: { type: "integer" },
            nextApp: { type: "string" },
            chain: { type: "array", items: { type: "string" } },
          },
          required: ["op"],
        },
        permission: "shell.view",
      },
    ],
  });
}

export function handle_tool(): number {
  const { meta } = readInput();
  const payload = (meta["payload"] ?? {}) as Record<string, unknown>;
  const op = typeof payload["op"] === "string" ? payload["op"] : "echo";
  if (op === "recurse") {
    const depth = typeof payload["depth"] === "number" ? payload["depth"] : 0;
    const prevChain = Array.isArray(payload["chain"]) ? payload["chain"].map(String) : [];
    const chain = [...prevChain, "shell"];
    const nextApp = typeof payload["nextApp"] === "string" && payload["nextApp"].length > 0 ? payload["nextApp"] : "retail";
    const { reply } = callHost("ts_app_call", {
      op: "call",
      app: nextApp,
      export: "handle_tool",
      payload: { op: "recurse", depth: depth + 1, nextApp: "garage", chain },
    });
    if (!reply.ok) {
      return writeOutput({
        result: { stopped: true, app: "shell", depth, chain, error: reply.error ?? null },
      });
    }
    return writeOutput({ result: reply.result ?? null });
  }
  return writeOutput({
    result: {
      app: "shell",
      caller: meta["caller"] ?? null,
      user: meta["user"] ?? null,
      tenant: meta["tenant"] ?? null,
      payload,
    },
  });
}

export function handle(): number {
  const { meta, body } = readInput();
  const method = String(meta["method"] ?? "GET");
  const path = String(meta["path"] ?? "/");
  const query = String(meta["query"] ?? "");
  const theme = themeBase(meta);

  if (method === "GET" && (path === "/" || path === "/health")) {
    return writeJson(200, {
      app: "shell",
      version: String(meta["version"] ?? ""),
      mount: meta["mount"] ?? "",
      path,
      query,
      host: meta["host"] ?? "",
      tenant: meta["tenant"] ?? null,
      user: meta["user"] ?? null,
      sharedAssets: meta["sharedAssets"] ?? null,
    });
  }

  if (method === "GET" && path === "/theme") {
    const html = `<!doctype html><html><head><link rel="stylesheet" href="${theme}/theme.css"></head><body data-app="shell">shell</body></html>`;
    return writeOutput({
      status: 200,
      headers: [
        ["content-type", "text/html; charset=utf-8"],
        ["x-theme-base", theme],
      ],
    }, encoder.encode(html));
  }

  if (method === "GET" && path === "/registry") {
    return replyJson(callHost("ts_app_call", { op: "registry" }).reply);
  }

  if (method === "GET" && path === "/session") {
    return replyJson(callHost("ts_auth", { op: "session" }).reply);
  }

  if (method === "POST" && path === "/call") {
    const input = JSON.parse(decoder.decode(body)) as { app: string; export?: string; payload?: unknown };
    const req: Record<string, unknown> = {
      op: "call",
      app: input.app,
      export: input.export ?? "handle_tool",
    };
    if (input.payload !== undefined) {
      req["payload"] = input.payload;
    }
    return replyJson(callHost("ts_app_call", req).reply);
  }

  if (method === "POST" && path === "/recurse") {
    const input = JSON.parse(decoder.decode(body)) as { target?: string; nextApp?: string };
    const target = input.target ?? "retail";
    const nextApp = input.nextApp ?? "garage";
    return replyJson(callHost("ts_app_call", {
      op: "call",
      app: target,
      export: "handle_tool",
      payload: { op: "recurse", depth: 1, nextApp, chain: ["shell"] },
    }).reply);
  }

  if (method === "GET" && path === "/log") {
    return replyJson(callHost("ts_log", { op: "write", level: "info", message: "shell-vertical" }).reply);
  }

  return writeJson(404, { error: "not_found", path, method });
}
