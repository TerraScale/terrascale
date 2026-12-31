import { onStop, callHostRaw, readInputFrame, writeOutputFrame, type HostFunctionName } from "../../../../../sdk/guest-ts/src/index.ts";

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

let visits = 0;
let counterId = "";

export function on_stop() {
  return onStop(({ reason }) => {
    if (visits === 0) return;
    const saved = callHost("ts_db", { op: "insert", database: "main", collection: "stops", id: counterId, data: { reason, visits } });
    if (!saved.reply.ok) throw new Error(saved.reply.error?.message);
  });
}

export function handle(): number {
  const { meta, body } = readInput();
  const method = String(meta["method"] ?? "GET");
  const path = String(meta["path"] ?? "/");
  const query = String(meta["query"] ?? "");
  const params = new URLSearchParams(query);
  const version = String(meta["version"] ?? "");

  if (path === "/counter") {
    const instance = meta["instance"] as { id: string };
    counterId = instance.id;
    return writeJson(200, { version, visits: ++visits, instance });
  }

  if (method === "GET" && (path === "/" || path === "/health")) {
    return writeJson(200, {
      app: "ts",
      version,
      mount: meta["mount"] ?? "",
      path,
      query,
      host: meta["host"] ?? "",
      tenant: meta["tenant"] ?? null,
      user: meta["user"] ?? null,
    });
  }

  if (method === "POST" && path === "/db") {
    const payload = JSON.parse(decoder.decode(body)) as { database?: string; collection: string; id?: string; data: unknown };
    const req: Record<string, unknown> = {
      op: "insert",
      database: payload.database ?? "main",
      collection: payload.collection,
      data: payload.data,
    };
    if (payload.id) {
      req["id"] = payload.id;
    }
    return replyJson(callHost("ts_db", req).reply);
  }

  if (method === "GET" && path === "/db") {
    const database = params.get("database") ?? "main";
    const collection = params.get("collection") ?? "notes";
    const id = params.get("id");
    const req: Record<string, unknown> = id
      ? { op: "get", database, collection, id }
      : { op: "query", database, collection, limit: 50 };
    return replyJson(callHost("ts_db", req).reply);
  }

  if (method === "POST" && path === "/files") {
    return replyJson(callHost("ts_files", {
      op: "put",
      bucket: "files",
      key: params.get("key") ?? "",
      contentType: params.get("contentType") ?? "application/octet-stream",
    }, body).reply);
  }

  if (method === "GET" && path === "/files") {
    const { reply, body: data } = callHost("ts_files", {
      op: "get",
      bucket: "files",
      key: params.get("key") ?? "",
    });
    if (!reply.ok) {
      return replyJson(reply);
    }
    const info = (reply.result ?? {}) as { sha256?: string; sizeBytes?: number; contentType?: string };
    return writeOutput({
      status: 200,
      headers: [
        ["content-type", info.contentType ?? "application/octet-stream"],
        ["x-file-sha256", info.sha256 ?? ""],
        ["x-file-size", String(info.sizeBytes ?? data.length)],
      ],
    }, data);
  }

  if (method === "POST" && path === "/preview-job") {
    return replyJson(callHost("ts_jobs", { op: "schedule", export: "on_job", delaySeconds: 600 }).reply);
  }

  if (method === "GET" && path === "/secrets") {
    return replyJson(callHost("ts_secrets", { op: "get", name: params.get("name") ?? "" }).reply);
  }

  if (method === "POST" && path === "/crypto/sign-xml") {
    const { reply, body: signed } = callHost("ts_crypto", {
      op: "signXml",
      certificate: params.get("cert") ?? "",
      referenceId: params.get("ref") ?? "",
      algorithm: params.get("alg") ?? "rsa-sha256",
    }, body);
    if (!reply.ok) {
      return replyJson(reply);
    }
    const info = (reply.result ?? {}) as { certificateNotAfter?: string };
    return writeOutput({
      status: 200,
      headers: [
        ["content-type", "application/xml"],
        ["x-cert-not-after", info.certificateNotAfter ?? ""],
      ],
    }, signed);
  }

  if (method === "POST" && path === "/fetch") {
    const payload = JSON.parse(decoder.decode(body)) as {
      url: string;
      method?: string;
      clientCertificate?: string;
      headers?: [string, string][];
      secretHeaders?: [string, string][];
      body?: string;
    };
    const req: Record<string, unknown> = { op: "fetch", url: payload.url };
    if (payload.method) req["method"] = payload.method;
    if (payload.clientCertificate) req["clientCertificate"] = payload.clientCertificate;
    if (payload.headers) req["headers"] = payload.headers;
    if (payload.secretHeaders) req["secretHeaders"] = payload.secretHeaders;
    const reqBody = payload.body ? encoder.encode(payload.body) : undefined;
    const { reply, body: respBody } = callHost("ts_http_fetch", req, reqBody);
    if (!reply.ok) {
      return writeJson(errorStatus(reply), { ok: false, error: reply.error });
    }
    const info = (reply.result ?? {}) as { status?: number; headers?: [string, string][] };
    return writeJson(200, {
      ok: true,
      status: info.status ?? 0,
      headers: info.headers ?? [],
      body: decoder.decode(respBody),
    });
  }

  return writeJson(404, { error: "not_found", path, method });
}
