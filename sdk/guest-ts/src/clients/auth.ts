import { callHost } from "../host.ts";
import type { HostError, Result } from "../result.ts";
import type { CallerMeta, TenantMeta } from "../types.ts";

export interface SessionInfo {
  readonly user: CallerMeta | null;
  readonly tenant: TenantMeta | null;
}

export interface FeatureFlagResult<T = unknown> {
  readonly enabled: boolean;
  readonly value?: T;
}

export interface AuthClient {
  session(): Result<SessionInfo, HostError>;
  feature<T = unknown>(key: string): Result<FeatureFlagResult<T>, HostError>;
}

export function createAuthClient(): AuthClient {
  return {
    session() {
      return callHost<SessionInfo>("ts_auth", { op: "session" });
    },
    feature<T = unknown>(key: string) {
      return callHost<FeatureFlagResult<T>>("ts_auth", { op: "feature", key });
    },
  };
}

export const signInUrl = (page = "/"): string => "/_auth/login?page=" + encodeURIComponent(page);
export const signOutUrl = (page = "/"): string => "/_auth/logout?page=" + encodeURIComponent(page);
