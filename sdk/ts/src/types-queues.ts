export type QueueMessageState = 'ready' | 'delayed' | 'in_flight' | 'dead';

export type QueuePurgeState = 'ready' | 'delayed' | 'dead';

export interface QueueStats {
  readonly name: string;
  readonly ready: number;
  readonly delayed: number;
  readonly inFlight: number;
  readonly dead: number;
  readonly expiredLeases: number;
  readonly oldestReadyAt?: string | null;
  readonly oldestExpiredLeaseAt?: string | null;
  readonly lastReceivedAt?: string | null;
  readonly maxAttempts: number;
  readonly visibilitySeconds: number;
  readonly enqueued: number;
  readonly acknowledged: number;
}

export interface QueueList {
  readonly queues: readonly QueueStats[];
  readonly nextCursor?: string | null;
}

export interface QueueConfiguration {
  readonly maxAttempts?: number;
  readonly visibilitySeconds?: number;
}

export interface QueueSendOptions {
  readonly delayMs?: number;
  readonly deliverAt?: string | Date;
  readonly deduplicationId?: string;
  readonly group?: string;
}

export interface QueueBatchMessage<T = unknown> extends QueueSendOptions {
  readonly body: T;
}

export interface QueueSendPayload {
  readonly body: unknown;
  readonly delayMs?: number;
  readonly deliverAt?: string;
  readonly deduplicationId?: string;
  readonly group?: string;
}

export interface QueueSent {
  readonly id: string;
  readonly duplicate: boolean;
}

export interface QueueBatchSent {
  readonly messages: readonly QueueSent[];
}

export interface QueueLeaseRef {
  readonly id: string;
  readonly lease: string;
}

export interface QueueDelivery<T = unknown> extends QueueLeaseRef {
  readonly body: T;
  readonly group?: string | null;
  readonly attempt: number;
  readonly enqueuedAt: string;
  readonly expiresAt: string;
}

export interface QueueReceiveResponse<T = unknown> {
  readonly messages: readonly QueueDelivery<T>[];
}

export interface QueueMutation {
  readonly id: string;
  readonly expiresAt?: string | null;
}

export interface QueueAckBatchResponse {
  readonly acknowledged: number;
  readonly lost: readonly string[];
}

export interface QueueMessageInfo<T = unknown> {
  readonly id: string;
  readonly body: T;
  readonly state: QueueMessageState;
  readonly group?: string | null;
  readonly attempt: number;
  readonly enqueuedAt: string;
  readonly dueAt?: string | null;
  readonly expiresAt?: string | null;
  readonly lastError?: string | null;
  readonly deadReason?: string | null;
}

export interface QueueMessagesResponse<T = unknown> {
  readonly messages: readonly QueueMessageInfo<T>[];
  readonly nextCursor?: string | null;
}

export type QueueReplayRequest =
  | { readonly id: string }
  | { readonly ids: readonly string[] }
  | { readonly all: true };

export interface QueueReplayResponse {
  readonly replayed: number;
  readonly notFound: readonly string[];
}

export interface QueuePurgeResponse {
  readonly purged: number;
}

export interface QueueDeletedResponse {
  readonly name: string;
  readonly deleted: boolean;
  readonly deletedMessages: number;
}

export interface ChannelStats {
  readonly name: string;
  readonly subscribers: number;
  readonly present: number;
  readonly published: number;
}

export interface ChannelList {
  readonly channels: readonly ChannelStats[];
}

export interface ChannelPublished {
  readonly published: boolean;
}

export interface PresenceMember<T = unknown> {
  readonly id: string;
  readonly data: T;
}

export type ChannelClientOp = 'subscribe' | 'unsubscribe' | 'broadcast' | 'track' | 'untrack';

export type ChannelServerOp = 'subscribed' | 'unsubscribed' | 'broadcast' | 'presence' | 'error';

export interface ChannelClientFrame {
  readonly op: ChannelClientOp;
  readonly channel: string;
  readonly event?: string;
  readonly data?: unknown;
}

export interface ChannelServerFrame {
  readonly op: ChannelServerOp;
  readonly channel: string;
  readonly event?: string;
  readonly data?: unknown;
  readonly code?: string;
  readonly message?: string;
}

export interface ChannelBroadcast<T = unknown> {
  readonly channel: string;
  readonly event: string;
  readonly data: T;
}
