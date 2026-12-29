import { parseJson } from "../numbers.ts";
import { callHostRaw, compactObject } from "../host.ts";
import { GuestHeaders } from "../polyfills.ts";
import { err, hostError, ok, type HostError, type Result } from "../result.ts";
import type { HeaderPair } from "../types.ts";

const textEncoder = new TextEncoder();
const textDecoder = new TextDecoder("utf-8", { fatal: false });

export interface HttpFetchOptions {
  readonly method?: string;
  readonly headers?: GuestHeaders | readonly HeaderPair[] | Readonly<Record<string, string>>;
  readonly secretHeaders?: readonly HeaderPair[] | Readonly<Record<string, string>>;
  readonly timeoutMs?: number;
  readonly clientCertificate?: string;
  readonly body?: Uint8Array | string;
}

export interface HttpFetchResponse {
  readonly status: number;
  readonly ok: boolean;
  readonly headers: GuestHeaders;
  readonly body: Uint8Array;
  text(): string;
  json<T = unknown>(): Result<T, HostError>;
}

export interface HttpFetchClient {
  fetch(url: string, options?: HttpFetchOptions): Result<HttpFetchResponse, HostError>;
}

function toPairs(
  input: GuestHeaders | readonly HeaderPair[] | Readonly<Record<string, string>> | undefined,
): HeaderPair[] | undefined {
  if (!input) {
    return undefined;
  }
  if (input instanceof GuestHeaders) {
    return input.entries();
  }
  if (Array.isArray(input)) {
    return [...(input as readonly HeaderPair[])];
  }
  const record = input as Readonly<Record<string, string>>;
  const out: HeaderPair[] = [];
  for (const key of Object.keys(record)) {
    const value = record[key];
    if (value !== undefined) {
      out.push([key, value]);
    }
  }
  return out;
}

export function createHttpFetchClient(): HttpFetchClient {
  return {
    fetch(url, options) {
      const bodyBytes =
        options?.body === undefined
          ? undefined
          : typeof options.body === "string"
            ? textEncoder.encode(options.body)
            : options.body;
      const response = callHostRaw<{ readonly status: number; readonly headers: readonly HeaderPair[] }>(
        "ts_http_fetch",
        compactObject({
          op: "fetch",
          url,
          method: options?.method,
          headers: toPairs(options?.headers),
          secretHeaders: toPairs(options?.secretHeaders),
          timeoutMs: options?.timeoutMs,
          clientCertificate: options?.clientCertificate,
        }),
        bodyBytes,
      );
      if (!response.ok) {
        return response;
      }
      const status = response.data.result.status;
      const headers = new GuestHeaders(response.data.result.headers);
      const body = response.data.body;
      return ok({
        status,
        ok: status >= 200 && status < 300,
        headers,
        body,
        text() {
          return textDecoder.decode(body);
        },
        json<T = unknown>() {
          try {
            return ok(parseJson(textDecoder.decode(body)) as T);
          } catch {
            return err(hostError("upstream_failed", "Response body is not valid JSON."));
          }
        },
      });
    },
  };
}
