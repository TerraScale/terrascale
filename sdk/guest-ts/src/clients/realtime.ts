import { callHost, compactObject } from "../host.ts";
import type { HostError, Result } from "../result.ts";

export interface RealtimePublishResult {
  readonly delivered: "accepted";
}

export interface RealtimeClient {
  publish<T = unknown>(
    room: string,
    event: string,
    data?: T,
    body?: Uint8Array,
  ): Result<RealtimePublishResult, HostError>;
}

export function createRealtimeClient(): RealtimeClient {
  return {
    publish<T = unknown>(room: string, event: string, data?: T, body?: Uint8Array) {
      return callHost<RealtimePublishResult>(
        "ts_realtime",
        compactObject({ op: "publish", room, event, data }),
        body,
      );
    },
  };
}
