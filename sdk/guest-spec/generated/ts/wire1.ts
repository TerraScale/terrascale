export interface FilesGetInput {
  readonly op: "get";
  readonly bucket: string;
  readonly key: string;
  readonly offset?: number;
  readonly length?: number;
}

export interface FilesGetOutput {
  readonly key: string;
  readonly sizeBytes: number;
  readonly sha256: string;
  readonly contentType: string;
  readonly etag: string;
  readonly updatedAt: string;
}

export interface FilesHeadInput {
  readonly op: "head";
  readonly bucket: string;
  readonly key: string;
}

export interface FilesHeadOutputValue {
  readonly key: string;
  readonly sizeBytes: number;
  readonly sha256: string;
  readonly contentType: string;
  readonly etag: string;
  readonly updatedAt: string;
}

export type FilesHeadOutput = FilesHeadOutputValue | null;

export interface FilesListInput {
  readonly op: "list";
  readonly bucket: string;
  readonly prefix?: string;
  readonly limit?: number;
  readonly cursor?: string;
}

export interface FilesListOutputItemsItem {
  readonly key: string;
  readonly sizeBytes: number;
  readonly sha256: string;
  readonly contentType: string;
  readonly etag: string;
  readonly updatedAt: string;
}

export interface FilesListOutput {
  readonly items: ReadonlyArray<FilesListOutputItemsItem>;
  readonly nextCursor?: string | null;
}

export interface FilesDeleteInput {
  readonly op: "delete";
  readonly bucket: string;
  readonly key: string;
}

export interface FilesDeleteOutput {
  readonly deleted: boolean;
}

export interface QueuesSendInput {
  readonly op: "send";
  readonly database?: string;
  readonly queue: string;
  readonly payload?: unknown;
  readonly delaySeconds?: number;
  readonly dedupeKey?: string;
}

export interface QueuesSendOutput {
  readonly id: string;
  readonly visibleAt?: string;
  readonly deduplicated: boolean;
  readonly state?: string;
}

export interface QueuesReceiveInput {
  readonly op: "receive";
  readonly database?: string;
  readonly queue: string;
  readonly max?: number;
  readonly leaseSeconds?: number;
}

export interface QueuesReceiveOutputMessagesItem {
  readonly id: string;
  readonly queue: string;
  readonly payload: unknown;
  readonly attempt: number;
  readonly maxAttempts: number;
  readonly enqueuedAt: string;
  readonly expiresAt: string;
  readonly lease: string;
  readonly key?: string;
  readonly lastError?: string;
}

export interface QueuesReceiveOutput {
  readonly messages: ReadonlyArray<QueuesReceiveOutputMessagesItem>;
}

export interface QueuesAckInput {
  readonly op: "ack";
  readonly database?: string;
  readonly queue: string;
  readonly id: string;
  readonly lease: string;
}

export interface QueuesAckOutput {
  readonly id: string;
  readonly acked: boolean;
}

export interface QueuesRetryInput {
  readonly op: "retry";
  readonly database?: string;
  readonly queue: string;
  readonly id: string;
  readonly lease: string;
  readonly delaySeconds?: number;
  readonly error?: string;
}

export interface QueuesRetryOutput {
  readonly id: string;
  readonly retried: boolean;
  readonly attempt?: number;
  readonly visibleAt?: string;
  readonly deadLettered?: boolean;
  readonly reason?: string;
  readonly attempts?: number;
}

export interface QueuesDeadLetterInput {
  readonly op: "deadLetter";
  readonly database?: string;
  readonly queue: string;
  readonly id: string;
  readonly lease: string;
  readonly reason?: string;
}

export interface QueuesDeadLetterOutput {
  readonly id: string;
  readonly deadLettered: boolean;
  readonly reason: string;
  readonly attempts: number;
}

export interface QueuesExtendInput {
  readonly op: "extend";
  readonly database?: string;
  readonly queue: string;
  readonly id: string;
  readonly lease: string;
  readonly leaseSeconds: number;
}

export interface QueuesExtendOutput {
  readonly id: string;
  readonly lease: string;
  readonly expiresAt: string;
}

export interface JobsScheduleInput {
  readonly op: "schedule";
  readonly export: string;
  readonly payload?: unknown;
  readonly runAt?: string | number;
  readonly delaySeconds?: number;
  readonly maxAttempts?: number;
  readonly dedupeKey?: string;
}

export interface JobsScheduleOutput {
  readonly id: string;
  readonly dueAt: string;
  readonly deduplicated: boolean;
}

export interface JobsCancelInput {
  readonly op: "cancel";
  readonly id: string;
}

export interface JobsCancelOutput {
  readonly id: string;
  readonly cancelled: boolean;
  readonly alreadyCancelled: boolean;
}

export interface JobsGetInput {
  readonly op: "get";
  readonly id: string;
}

export interface JobsGetOutput {
  readonly id: string;
  readonly export: string;
  readonly payload: unknown;
  readonly dueAt: string;
  readonly state: string;
  readonly attempts: number;
  readonly maxAttempts: number;
  readonly createdAt: string;
  readonly updatedAt: string;
  readonly dedupeKey?: string;
  readonly lastError?: string;
  readonly finishedAt?: string;
}

export interface AuthSessionInput {
  readonly op: "session";
}

export interface AuthSessionOutputUserValue {
  readonly id: string;
  readonly email?: string;
}

export interface AuthSessionOutputTenantValue {
  readonly id: string;
  readonly externalId: string;
  readonly slug?: string | null;
}

export interface AuthSessionOutput {
  readonly user?: AuthSessionOutputUserValue | null;
  readonly tenant?: AuthSessionOutputTenantValue | null;
}

export interface AuthFeatureInput {
  readonly op: "feature";
  readonly key: string;
}

export interface AuthFeatureOutput {
  readonly enabled: boolean;
}

export interface SecretsGetInput {
  readonly op: "get";
  readonly name: string;
}

export interface SecretsGetOutput {
  readonly value: string;
}
