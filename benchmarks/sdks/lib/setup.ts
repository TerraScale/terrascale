import { randomUUID } from "node:crypto";
import fs from "node:fs";
import path from "node:path";

export type Tenant = {
  readonly url: string;
  readonly email: string;
  readonly password: string;
  readonly userToken: string;
  readonly projectId: string;
  readonly apiKey: string;
  readonly database: string;
};

type Json = Record<string, unknown>;

async function call(url: string, method: string, route: string, token: string | null, body?: unknown): Promise<{ status: number; json: Json }> {
  const headers: Record<string, string> = { accept: "application/json" };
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
  const text = await response.text();
  let json: Json = {};
  if (text.length > 0) {
    try {
      json = JSON.parse(text) as Json;
    } catch {
      json = { raw: text };
    }
  }
  return { status: response.status, json };
}

async function expect(url: string, method: string, route: string, token: string | null, status: number, body?: unknown): Promise<Json> {
  const res = await call(url, method, route, token, body);
  if (res.status !== status) {
    throw new Error(`${method} ${route} -> ${res.status} (expected ${status}): ${JSON.stringify(res.json).slice(0, 400)}`);
  }
  return res.json;
}

const text = (value: unknown, label: string): string => {
  if (typeof value !== "string" || value.length === 0) {
    throw new Error(`setup: ${label} missing`);
  }
  return value;
};

export async function createTenant(url: string, database: string): Promise<Tenant> {
  const email = `bench-${randomUUID().slice(0, 8)}@example.com`;
  const password = "correct-horse-battery-staple";
  const registered = await expect(url, "POST", "/auth/register", null, 201, { email, password, name: "SDK Bench" });
  const userToken = text(registered["token"], "register.token");
  const project = await expect(url, "POST", "/projects", userToken, 201, { name: "sdk_bench" });
  const projectId = text(project["id"], "project.id");
  const key = await expect(url, "POST", `/projects/${projectId}/keys`, userToken, 201, { name: "sdk_bench_key" });
  const apiKey = text(key["secret"], "key.secret");
  await expect(url, "POST", `/projects/${projectId}/databases`, apiKey, 201, { name: database });
  return { url, email, password, userToken, projectId, apiKey, database };
}

export function loadSchema(root: string): Json {
  return JSON.parse(fs.readFileSync(path.join(root, "schema.json"), "utf8")) as Json;
}

export async function createCollection(tenant: Tenant, name: string, schema: Json): Promise<void> {
  await expect(
    tenant.url,
    "POST",
    `/projects/${tenant.projectId}/databases/${tenant.database}/collections`,
    tenant.apiKey,
    201,
    { ...schema, name },
  );
}
