import { callHost } from "../host.ts";
import { ok, type HostError, type Result } from "../result.ts";

export interface SecretsClient {
  get(name: string): Result<string, HostError>;
}

export function createSecretsClient(): SecretsClient {
  return {
    get(name) {
      const result = callHost<{ readonly value: string }>("ts_secrets", { op: "get", name });
      if (!result.ok) {
        return result;
      }
      return ok(result.data.value);
    },
  };
}
