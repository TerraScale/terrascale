import { callHost, compactObject } from "../host.ts";
import type { HostError, Result } from "../result.ts";

export interface QueueSendOptions {
  readonly delaySeconds?: number;
  readonly dedupeKey?: string;
}

export interface QueueSendResult {
  readonly id: string;
  readonly visibleAt?: string;
  readonly deduplicated?: boolean;
  readonly state?: string;
}

export interface QueueMessage<T = unknown> {
  readonly id: string;
  readonly queue: string;
  readonly payload: T;
  readonly attempt: number;
  readonly maxAttempts: number;
  readonly enqueuedAt: string;
  readonly expiresAt: string;
  readonly lease: string;
  readonly key?: string;
  readonly lastError?: string;
}

export interface QueueReceiveOptions {
  readonly max?: number;
  readonly leaseSeconds?: number;
}

export interface QueueReceiveResult<T = unknown> {
  readonly messages: readonly QueueMessage<T>[];
}

export interface QueueAckResult {
  readonly id: string;
  readonly acked: boolean;
}

export interface QueueRetryResult {
  readonly id: string;
  readonly retried: boolean;
  readonly attempt?: number;
  readonly visibleAt?: string;
  readonly deadLettered?: boolean;
  readonly reason?: string;
  readonly attempts?: number;
}

export interface QueueDeadLetterResult {
  readonly id: string;
  readonly deadLettered: boolean;
  readonly reason?: string;
  readonly attempts: number;
}

export interface QueueExtendResult {
  readonly id: string;
  readonly lease: string;
  readonly expiresAt: string;
}

export interface QueueClient<T = unknown> {
  send(payload: T, options?: QueueSendOptions): Result<QueueSendResult, HostError>;
  receive(options?: QueueReceiveOptions): Result<QueueReceiveResult<T>, HostError>;
  ack(id: string, lease: string): Result<QueueAckResult, HostError>;
  retry(id: string, lease: string, options?: { readonly delaySeconds?: number; readonly error?: string }): Result<QueueRetryResult, HostError>;
  deadLetter(id: string, lease: string, reason?: string): Result<QueueDeadLetterResult, HostError>;
  extend(id: string, lease: string, leaseSeconds: number): Result<QueueExtendResult, HostError>;
}

export interface QueuesClient {
  queue<T = unknown>(name: string, database?: string): QueueClient<T>;
}

export function createQueuesClient(): QueuesClient {
  return {
    queue<T = unknown>(name: string, database?: string): QueueClient<T> {
      const base = (): Record<string, unknown> =>
        database === undefined ? { queue: name } : { queue: name, database };

      return {
        send(payload, options) {
          return callHost<QueueSendResult>(
            "ts_queues",
            compactObject({
              ...base(),
              op: "send",
              payload,
              delaySeconds: options?.delaySeconds,
              dedupeKey: options?.dedupeKey,
            }),
          );
        },
        receive(options) {
          return callHost<QueueReceiveResult<T>>(
            "ts_queues",
            compactObject({
              ...base(),
              op: "receive",
              max: options?.max,
              leaseSeconds: options?.leaseSeconds,
            }),
          );
        },
        ack(id, lease) {
          return callHost<QueueAckResult>(
            "ts_queues",
            compactObject({ ...base(), op: "ack", id, lease }),
          );
        },
        retry(id, lease, options) {
          return callHost<QueueRetryResult>(
            "ts_queues",
            compactObject({
              ...base(),
              op: "retry",
              id,
              lease,
              delaySeconds: options?.delaySeconds,
              error: options?.error,
            }),
          );
        },
        deadLetter(id, lease, reason) {
          return callHost<QueueDeadLetterResult>(
            "ts_queues",
            compactObject({ ...base(), op: "deadLetter", id, lease, reason }),
          );
        },
        extend(id, lease, leaseSeconds) {
          return callHost<QueueExtendResult>(
            "ts_queues",
            compactObject({ ...base(), op: "extend", id, lease, leaseSeconds }),
          );
        },
      };
    },
  };
}
