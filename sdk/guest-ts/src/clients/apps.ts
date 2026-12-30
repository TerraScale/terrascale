import { callHostRaw, compactObject } from "../host.ts";
import { ok, type HostError, type Result } from "../result.ts";
import type { CallerMeta, InstanceMeta, TenantMeta } from "../types.ts";

export interface AppCallCaller {
  readonly app: string;
}

export interface AppCallInput {
  readonly instance?: InstanceMeta;
  readonly payload: unknown;
  readonly caller: AppCallCaller;
  readonly user: CallerMeta | null;
  readonly tenant: TenantMeta | null;
}

export interface AppCallResponse {
  readonly result: unknown;
  readonly body: Uint8Array;
}

export interface RegistryMenuEntry {
  readonly id: unknown;
  readonly path: unknown;
  readonly icon?: unknown;
  readonly order?: unknown;
  readonly label: unknown;
  readonly permission?: unknown;
}

export interface RegistryPermissionEntry {
  readonly id: unknown;
  readonly label: unknown;
}

export interface RegistryToolEntry {
  readonly name: unknown;
  readonly export: unknown;
  readonly description: unknown;
  readonly input: unknown;
  readonly permission?: unknown;
}

export interface RegistryAppEntry {
  readonly untrusted?: boolean;
  readonly app: string;
  readonly mount: string;
  readonly version: string;
  readonly menu: readonly RegistryMenuEntry[];
  readonly permissions: readonly RegistryPermissionEntry[];
  readonly tools: readonly RegistryToolEntry[];
}

export interface AppRegistryResponse {
  readonly untrusted?: boolean;
  readonly permissionsNote?: string;
  readonly trustNote?: string;
  readonly apps: readonly RegistryAppEntry[];
}

export interface AppsClient {
  call(
    app: string,
    exportName: string,
    payload?: unknown,
    body?: Uint8Array,
  ): Result<AppCallResponse, HostError>;
  registry(): Result<AppRegistryResponse, HostError>;
}

export function createAppsClient(): AppsClient {
  return {
    call(app, exportName, payload, body) {
      const response = callHostRaw<{ readonly result: unknown }>(
        "ts_app_call",
        compactObject({
          op: "call",
          app,
          export: exportName,
          payload,
        }),
        body,
      );
      if (!response.ok) {
        return response;
      }
      const raw = response.data.result;
      const result =
        typeof raw === "object" && raw !== null && "result" in raw
          ? (raw as { readonly result: unknown }).result
          : raw;
      return ok({ result, body: response.data.body });
    },
    registry() {
      const response = callHostRaw<AppRegistryResponse>("ts_app_call", { op: "registry" });
      if (!response.ok) {
        return response;
      }
      return ok(response.data.result);
    },
  };
}
