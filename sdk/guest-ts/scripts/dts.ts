import { existsSync, readFileSync } from "node:fs";
import { dirname, resolve } from "node:path";
import { fileURLToPath } from "node:url";

const SDK_SRC_DIR = resolve(dirname(fileURLToPath(import.meta.url)), "..", "src");

const EXPORT_NAME_RE = /^[a-z][a-z0-9_]{0,63}$/;
const EXPORT_FN_RE = /^\s*export\s+(?:async\s+)?function\s+([A-Za-z0-9_$]+)\s*\(/gm;
const EXPORT_CONST_FN_RE = /^\s*export\s+const\s+([A-Za-z0-9_$]+)\s*=\s*(?:async\s+)?(?:\([^)]*\)|[A-Za-z0-9_$]+)\s*=>/gm;
const RELATIVE_IMPORT_RE = /(?:import|export)\s+(?:type\s+)?(?:[\s\S]*?\s+from\s+)?["'](\.[^"']+)["']/g;

const ALL_HOST_FUNCTIONS = [
  "ts_db",
  "ts_files",
  "ts_queues",
  "ts_jobs",
  "ts_auth",
  "ts_secrets",
  "ts_http_fetch",
  "ts_crypto",
  "ts_realtime",
  "ts_log",
  "ts_app_call",
  "ts_telemetry",
] as const;

const ENV_TO_HOST: Readonly<Record<string, (typeof ALL_HOST_FUNCTIONS)[number]>> = {
  db: "ts_db",
  files: "ts_files",
  queues: "ts_queues",
  jobs: "ts_jobs",
  auth: "ts_auth",
  secrets: "ts_secrets",
  http: "ts_http_fetch",
  crypto: "ts_crypto",
  realtime: "ts_realtime",
  log: "ts_log",
  apps: "ts_app_call",
  telemetry: "ts_telemetry",
};

const FACTORY_TO_HOST: Readonly<Record<string, (typeof ALL_HOST_FUNCTIONS)[number]>> = {
  createDbClient: "ts_db",
  createFilesClient: "ts_files",
  createQueuesClient: "ts_queues",
  createJobsClient: "ts_jobs",
  createAuthClient: "ts_auth",
  createSecretsClient: "ts_secrets",
  createHttpFetchClient: "ts_http_fetch",
  createCryptoClient: "ts_crypto",
  createRealtimeClient: "ts_realtime",
  createLogClient: "ts_log",
  createAppsClient: "ts_app_call",
  createTelemetryClient: "ts_telemetry",
  captureError: "ts_telemetry",
  trackEvent: "ts_telemetry",
  recordMetric: "ts_telemetry",
  startSpan: "ts_telemetry",
  setTelemetryTags: "ts_telemetry",
};

export interface DtsAnalysis {
  readonly exports: readonly string[];
  readonly hostFunctions: readonly string[];
}

function isExposableName(name: string): boolean {
  if (!EXPORT_NAME_RE.test(name)) {
    return false;
  }
  if (name === "handle" || name === "render" || name === "describe_manifest") {
    return false;
  }
  return !name.startsWith("on_") && !name.startsWith("payment_");
}

function findManifestExposes(entryPath: string): string[] {
  let dir = dirname(resolve(entryPath));
  for (let i = 0; i < 6; i++) {
    const candidate = resolve(dir, "terrascale.app.json");
    if (existsSync(candidate)) {
      const parsed = JSON.parse(readFileSync(candidate, "utf8")) as { exposes?: unknown };
      if (Array.isArray(parsed.exposes)) {
        return parsed.exposes.filter((item): item is string => typeof item === "string");
      }
      return [];
    }
    const parent = dirname(dir);
    if (parent === dir) break;
    dir = parent;
  }
  return [];
}

export function extractExports(
  entrySource: string,
  entryPath?: string,
  explicitExposes?: readonly string[],
): string[] {
  const found = new Set<string>();
  let match: RegExpExecArray | null;
  EXPORT_FN_RE.lastIndex = 0;
  while ((match = EXPORT_FN_RE.exec(entrySource)) !== null) {
    if (match[1]) {
      found.add(match[1]);
    }
  }
  EXPORT_CONST_FN_RE.lastIndex = 0;
  while ((match = EXPORT_CONST_FN_RE.exec(entrySource)) !== null) {
    if (match[1]) {
      found.add(match[1]);
    }
  }
  const hasDescribe =
    found.has("describe_manifest") ||
    /\bdescribe_manifest\b/.test(entrySource) ||
    /\bapp\.describe\s*\(/.test(entrySource);
  if (hasDescribe) {
    found.add("describe_manifest");
  }
  const hasPayment =
    found.has("payment_quote") ||
    found.has("payment_confirm") ||
    /\bapp\.payment\s*\(/.test(entrySource);
  if (hasPayment) {
    found.add("payment_quote");
    found.add("payment_confirm");
  }
  const exposes =
    explicitExposes && explicitExposes.length > 0
      ? explicitExposes
      : entryPath
        ? findManifestExposes(entryPath)
        : [];
  for (const name of exposes) {
    if (!isExposableName(name)) {
      throw new Error(
        `Invalid exposed export '${name}'. Exposed exports must match ${EXPORT_NAME_RE.source} and cannot be handle, render, describe_manifest, on_*, or payment_*.`,
      );
    }
    found.add(name);
  }
  const names = [...found];
  for (const name of names) {
    if (!EXPORT_NAME_RE.test(name)) {
      throw new Error(
        `Invalid export name '${name}'. Guest exports must match ${EXPORT_NAME_RE.source}.`,
      );
    }
  }
  if (!found.has("handle")) {
    throw new Error("Entry module must export function 'handle'.");
  }
  names.sort((a, b) => {
    if (a === "handle") return -1;
    if (b === "handle") return 1;
    return a.localeCompare(b);
  });
  return names;
}

function resolveImportPath(fromFile: string, specifier: string): string | null {
  const base = resolve(dirname(fromFile), specifier);
  const candidates = [
    base,
    `${base}.ts`,
    `${base}.mts`,
    `${base}.tsx`,
    `${base}.js`,
    resolve(base, "index.ts"),
    resolve(base, "index.js"),
  ];
  for (const candidate of candidates) {
    if (existsSync(candidate)) {
      return candidate;
    }
  }
  return null;
}

function collectLocalSources(entryPath: string): string[] {
  const visited = new Set<string>();
  const queue = [resolve(entryPath)];
  const sources: string[] = [];

  while (queue.length > 0) {
    const file = queue.pop()!;
    if (visited.has(file) || !existsSync(file)) {
      continue;
    }
    visited.add(file);
    const content = readFileSync(file, "utf8");
    sources.push(content);
    RELATIVE_IMPORT_RE.lastIndex = 0;
    let match: RegExpExecArray | null;
    while ((match = RELATIVE_IMPORT_RE.exec(content)) !== null) {
      const spec = match[1];
      if (!spec) continue;
      const target = resolveImportPath(file, spec);
      if (target && !target.includes("node_modules") && !target.startsWith(SDK_SRC_DIR)) {
        queue.push(target);
      }
    }
  }
  return sources;
}

export function detectHostFunctions(entryPath: string, explicitHosts?: readonly string[]): string[] {
  if (explicitHosts && explicitHosts.length > 0) {
    const unique = new Set<string>();
    for (const host of explicitHosts) {
      const trimmed = host.trim();
      if (trimmed.length > 0) {
        unique.add(trimmed);
      }
    }
    return ALL_HOST_FUNCTIONS.filter((h) => unique.has(h)).concat(
      [...unique].filter((h) => !(ALL_HOST_FUNCTIONS as readonly string[]).includes(h)),
    );
  }

  const combined = collectLocalSources(entryPath).join("\n");
  const found = new Set<string>();

  for (const hostName of ALL_HOST_FUNCTIONS) {
    if (new RegExp(`\\b${hostName}\\b`).test(combined)) {
      found.add(hostName);
    }
  }
  for (const [envProp, hostName] of Object.entries(ENV_TO_HOST)) {
    if (new RegExp(`\\benv\\.${envProp}\\b`).test(combined)) {
      found.add(hostName);
    }
  }
  for (const [factory, hostName] of Object.entries(FACTORY_TO_HOST)) {
    if (new RegExp(`\\b${factory}\\b`).test(combined)) {
      found.add(hostName);
    }
  }

  return ALL_HOST_FUNCTIONS.filter((h) => found.has(h));
}

export function renderPluginDts(analysis: DtsAnalysis): string {
  const lines: string[] = [];
  lines.push("declare module 'main' {");
  for (const name of analysis.exports) {
    lines.push(`  export function ${name}(): number;`);
  }
  lines.push("}");
  lines.push("", "declare module 'terrascale' {");
  lines.push("  export function input_len(): number;");
  lines.push("  export function input_read(ptr: number): void;");
  lines.push("  export function response_read(ptr: number): void;");
  lines.push("  export function output_write(ptr: number, length: number): void;");
  lines.push("  export function error_write(ptr: number, length: number): void;");
  for (const fn of analysis.hostFunctions) {
    lines.push(`  export function ${fn}(ptr: number, length: number): number;`);
  }
  lines.push("}", "");
  return lines.join("\n");
}
