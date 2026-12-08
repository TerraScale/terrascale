import { randomUUID } from "node:crypto";

export type Tenant = {
  readonly url: string;
  readonly peerUrl: string;
  readonly edgeUrl: string;
  readonly atlasUrl: string;
  readonly email: string;
  readonly password: string;
  readonly userToken: string;
  readonly projectId: string;
  readonly apiKey: string;
  readonly mainDb: string;
  readonly backupDb: string;
  readonly tieringDb: string;
  readonly replDb: string;
};

export type Json = Record<string, unknown>;

export type ApiResponse = {
  readonly status: number;
  readonly headers: Headers;
  readonly json: Json;
  readonly text: string;
};

export type SseEvent = {
  readonly event: string;
  readonly id: string;
  readonly data: string;
};

export type EventStream = {
  readonly status: number;
  readonly headers: Headers;
  readonly events: readonly SseEvent[];
  until(check: () => boolean, timeoutMs: number, label: string): Promise<void>;
  close(): void;
};

export async function apiCall(
  url: string,
  method: string,
  route: string,
  token: string | null,
  body?: unknown,
  extraHeaders: Readonly<Record<string, string>> = {},
): Promise<ApiResponse> {
  const headers: Record<string, string> = { accept: "application/json", ...extraHeaders };
  if (token !== null) {
    headers["authorization"] = `Bearer ${token}`;
  }
  if (body !== undefined) {
    headers["content-type"] = "application/json";
  }
  const response = await fetch(`${url}${route}`, {
    method,
    headers,
    ...(body === undefined ? {} : { body: JSON.stringify(body) }),
    signal: AbortSignal.timeout(15_000),
  });
  const raw = await response.text();
  const contentType = (response.headers.get("content-type") ?? "").toLowerCase();
  let json: Json = {};
  if (raw.length > 0 && contentType.includes("json")) {
    const parsed: unknown = JSON.parse(raw);
    json = typeof parsed === "object" && parsed !== null && !Array.isArray(parsed) ? (parsed as Json) : { value: parsed };
  } else if (raw.length > 0) {
    json = { raw };
  }
  return { status: response.status, headers: response.headers, json, text: raw };
}

export async function expectApi(
  url: string,
  method: string,
  route: string,
  token: string | null,
  status: number,
  body?: unknown,
  extraHeaders: Readonly<Record<string, string>> = {},
): Promise<Json> {
  const res = await apiCall(url, method, route, token, body, extraHeaders);
  if (res.status !== status) {
    throw new Error(`${method} ${route} -> ${res.status} (expected ${status}): ${res.text.slice(0, 400)}`);
  }
  return res.json;
}

export function itemIds(body: Json): string[] {
  const items = body["items"];
  if (!Array.isArray(items)) {
    return [];
  }
  const ids: string[] = [];
  for (const item of items) {
    if (typeof item === "object" && item !== null && typeof (item as Json)["id"] === "string") {
      ids.push((item as Json)["id"] as string);
    }
  }
  return ids;
}

function parseSseBlock(block: string): SseEvent | null {
  let event = "message";
  let id = "";
  const data: string[] = [];
  for (const line of block.split("\n")) {
    if (line.length === 0 || line.startsWith(":")) {
      continue;
    }
    const colon = line.indexOf(":");
    const name = colon < 0 ? line : line.slice(0, colon);
    const value = colon < 0 ? "" : line.slice(colon + 1).replace(/^ /, "");
    if (name === "event") {
      event = value;
    } else if (name === "id") {
      id = value;
    } else if (name === "data") {
      data.push(value);
    }
  }
  return data.length === 0 && event === "message" ? null : { event, id, data: data.join("\n") };
}

export async function openEventStream(
  fullUrl: string,
  token: string,
  init: { readonly json?: unknown; readonly headers?: Readonly<Record<string, string>> } = {},
): Promise<EventStream> {
  const controller = new AbortController();
  const headers: Record<string, string> = { ...(init.headers ?? {}), accept: "text/event-stream", authorization: `Bearer ${token}` };
  if (init.json !== undefined) {
    headers["content-type"] = "application/json";
  }
  const headerTimer = setTimeout(() => controller.abort(new Error(`event stream ${fullUrl}: no headers within 10000ms`)), 10_000);
  let response: Response;
  try {
    response = await fetch(fullUrl, {
      method: init.json === undefined ? "GET" : "POST",
      headers,
      ...(init.json === undefined ? {} : { body: JSON.stringify(init.json) }),
      signal: controller.signal,
    });
  } finally {
    clearTimeout(headerTimer);
  }
  const contentType = (response.headers.get("content-type") ?? "").toLowerCase();
  if (response.status !== 200 || !contentType.includes("text/event-stream") || response.body === null) {
    const detail = await response.text().catch(() => "");
    controller.abort();
    throw new Error(`event stream ${fullUrl} -> ${response.status} ${contentType}: ${detail.slice(0, 300)}`);
  }
  const events: SseEvent[] = [];
  const waiters = new Set<() => void>();
  let ended: string | null = null;
  const wake = (): void => {
    for (const waiter of [...waiters]) {
      waiter();
    }
  };
  const reader = response.body.getReader();
  void (async () => {
    const decoder = new TextDecoder();
    let buffer = "";
    try {
      while (true) {
        const next = await reader.read();
        if (next.done) {
          break;
        }
        buffer += decoder.decode(next.value, { stream: true }).replace(/\r\n/g, "\n");
        let split = buffer.indexOf("\n\n");
        while (split >= 0) {
          const parsed = parseSseBlock(buffer.slice(0, split));
          buffer = buffer.slice(split + 2);
          if (parsed !== null) {
            events.push(parsed);
          }
          split = buffer.indexOf("\n\n");
        }
        wake();
      }
      ended = "stream ended";
    } catch (error) {
      ended = error instanceof Error ? error.message : String(error);
    }
    wake();
  })();
  return {
    status: response.status,
    headers: response.headers,
    events,
    until(check: () => boolean, timeoutMs: number, label: string): Promise<void> {
      return new Promise<void>((resolve, reject) => {
        let timer: ReturnType<typeof setTimeout> | undefined;
        const probe = (): void => {
          let satisfied: boolean;
          try {
            satisfied = check();
          } catch (error) {
            waiters.delete(probe);
            clearTimeout(timer);
            reject(error instanceof Error ? error : new Error(String(error)));
            return;
          }
          if (satisfied) {
            waiters.delete(probe);
            clearTimeout(timer);
            resolve();
          } else if (ended !== null) {
            waiters.delete(probe);
            clearTimeout(timer);
            reject(new Error(`${label}: event stream closed (${ended}) after ${events.length} events`));
          }
        };
        timer = setTimeout(() => {
          waiters.delete(probe);
          reject(new Error(`${label}: not observed within ${timeoutMs}ms (${events.length} events seen)`));
        }, timeoutMs);
        waiters.add(probe);
        probe();
      });
    },
    close(): void {
      controller.abort();
      void reader.cancel().catch(() => undefined);
    },
  };
}

export function eventDocumentId(event: SseEvent): string | null {
  if (event.data.length === 0 || !event.data.trimStart().startsWith("{")) {
    return null;
  }
  let parsed: unknown;
  try {
    parsed = JSON.parse(event.data);
  } catch {
    return null;
  }
  if (typeof parsed !== "object" || parsed === null) {
    return null;
  }
  const id = (parsed as Json)["documentId"];
  return typeof id === "string" ? id : null;
}

const text = (value: unknown, label: string): string => {
  if (typeof value !== "string" || value.length === 0) {
    throw new Error(`setup: ${label} missing`);
  }
  return value;
};

export async function createFeatureTenant(
  url: string,
  peerUrl: string,
  edgeUrl: string,
  atlasUrl: string,
  tag: string,
): Promise<Tenant> {
  const suffix = randomUUID().slice(0, 8);
  const email = `feat-${tag}-${suffix}@example.com`;
  const password = "correct-horse-battery-staple";
  const registered = await expectApi(url, "POST", "/auth/register", null, 201, { email, password, name: `Feature Bench ${tag}` });
  const userToken = text(registered["token"], "register.token");
  const project = await expectApi(url, "POST", "/projects", userToken, 201, { name: `feat_${tag}_${suffix}` });
  const projectId = text(project["id"], "project.id");
  const key = await expectApi(url, "POST", `/projects/${projectId}/keys`, userToken, 201, {
    name: `feat_${tag}_key`,
    scopes: ["read", "write", "admin"],
  });
  const apiKey = text(key["secret"], "key.secret");
  const mainDb = `main_${tag}`;
  const backupDb = `backup_${tag}`;
  const tieringDb = `tier_${tag}`;
  const replDb = mainDb;
  for (const name of [mainDb, backupDb, tieringDb]) {
    await expectApi(url, "POST", `/projects/${projectId}/databases`, apiKey, 201, { name });
  }
  return {
    url,
    peerUrl,
    edgeUrl,
    atlasUrl,
    email,
    password,
    userToken,
    projectId,
    apiKey,
    mainDb,
    backupDb,
    tieringDb,
    replDb,
  };
}
