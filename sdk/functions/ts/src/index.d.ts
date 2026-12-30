export declare const SDK_VERSION: string;

export type Json = null | boolean | number | string | Json[] | { [key: string]: Json };

export interface Document<T = Record<string, Json>> {
  id: string;
  version: string;
  data: T;
  createdAt?: string;
  updatedAt?: string;
}

export interface WriteOptions {
  expectedVersion?: string;
}

export interface InsertOptions {
  id?: string;
}

export interface TenantOptions {
  tenant?: string;
}

export interface Collection {
  get<T = Record<string, Json>>(id: string): Promise<Document<T> | null>;
  query<T = Record<string, Json>>(query?: Record<string, Json>): Promise<Document<T>[]>;
  search<T = Record<string, Json>>(search: Record<string, Json>): Promise<Document<T>[]>;
  vectorSearch<T = Record<string, Json>>(vector: Record<string, Json>): Promise<Document<T>[]>;
  aggregate(aggregate: Record<string, Json>): Promise<Json>;
  insert<T = Record<string, Json>>(data: T, options?: InsertOptions): Promise<Document<T>>;
  update<T = Record<string, Json>>(id: string, data: Partial<T>, options?: WriteOptions): Promise<Document<T>>;
  upsert<T = Record<string, Json>>(id: string, data: T, options?: WriteOptions): Promise<Document<T>>;
  delete(id: string, options?: WriteOptions): Promise<Json | null>;
}

export interface QueueSendOptions {
  delayMs?: number;
  deliverAt?: string;
  deduplicationId?: string;
  key?: string;
  group?: string;
}

export interface Transaction {
  get<T = Record<string, Json>>(collection: string, id: string): Promise<Document<T> | null>;
  query<T = Record<string, Json>>(collection: string, query?: Record<string, Json>): Promise<Document<T>[]>;
  insert<T = Record<string, Json>>(collection: string, data: T, options?: InsertOptions & WriteOptions): Json;
  update<T = Record<string, Json>>(collection: string, id: string, data: Partial<T>, options?: WriteOptions): Json;
  upsert<T = Record<string, Json>>(collection: string, id: string, data: T, options?: WriteOptions): Json;
  delete(collection: string, id: string, options?: WriteOptions): Json;
  enqueue(queue: string, payload: Json, options?: QueueSendOptions): { queue: string; queued: boolean };
  send(queue: string, payload: Json, options?: QueueSendOptions): { queue: string; queued: boolean };
}

export interface TransactionOptions extends TenantOptions {
  attempts?: number;
}

export interface Database {
  collection(name: string): Collection;
  transaction<R>(fn: (tx: Transaction) => Promise<R> | R, options?: TransactionOptions): Promise<R>;
}

export interface Db {
  (database: string, options?: TenantOptions): Database;
  get<T = Record<string, Json>>(database: string, collection: string, id: string, options?: TenantOptions): Promise<Document<T> | null>;
  query<T = Record<string, Json>>(database: string, collection: string, query?: Record<string, Json>, options?: TenantOptions): Promise<Document<T>[]>;
  search<T = Record<string, Json>>(database: string, collection: string, search: Record<string, Json>, options?: TenantOptions): Promise<Document<T>[]>;
  vectorSearch<T = Record<string, Json>>(database: string, collection: string, vector: Record<string, Json>, options?: TenantOptions): Promise<Document<T>[]>;
  aggregate(database: string, collection: string, aggregate: Record<string, Json>, options?: TenantOptions): Promise<Json>;
  insert<T = Record<string, Json>>(database: string, collection: string, data: T, options?: InsertOptions & TenantOptions): Promise<Document<T>>;
  update<T = Record<string, Json>>(database: string, collection: string, id: string, data: Partial<T>, options?: WriteOptions & TenantOptions): Promise<Document<T>>;
  upsert<T = Record<string, Json>>(database: string, collection: string, id: string, data: T, options?: WriteOptions & TenantOptions): Promise<Document<T>>;
  delete(database: string, collection: string, id: string, options?: WriteOptions & TenantOptions): Promise<Json | null>;
  transaction<R>(database: string, fn: (tx: Transaction) => Promise<R> | R, options?: TransactionOptions): Promise<R>;
}

export interface Log {
  debug(message: string, fields?: Record<string, Json>): void;
  info(message: string, fields?: Record<string, Json>): void;
  warn(message: string, fields?: Record<string, Json>): void;
  error(message: string, fields?: Record<string, Json>): void;
}

export interface InvocationInfo {
  readonly id: string;
  readonly attempt: number;
  readonly trigger: "call" | "http" | "schedule" | "change" | "queue" | "job";
  readonly function: string;
  readonly version: string;
  readonly callDepth: number;
  readonly startedAt: string;
}

export interface UserError extends Error {
  readonly code: string;
  readonly status: number;
}

export interface UserErrorConstructor {
  new (code: string, message?: string, status?: number): UserError;
}

export interface FileContent {
  readonly key: string;
  readonly contentType: string;
  readonly size: number;
  readonly base64: string;
  bytes(): Promise<Uint8Array>;
  arrayBuffer(): Promise<ArrayBuffer>;
  text(): Promise<string>;
  json<T = Json>(): Promise<T>;
}

export interface FilePutOptions {
  contentType?: string;
}

export interface FileListOptions {
  prefix?: string;
  limit?: number;
  cursor?: string;
}

export interface FileSignedUrlOptions {
  expiresInSeconds?: number;
  expiresIn?: number;
  disposition?: "attachment" | "inline";
}

export interface SignedUrlResult {
  url: string;
  expiresAt: string;
  bucket: string;
  key: string;
}

export interface Files {
  get(bucket: string, key: string): Promise<FileContent | null>;
  put(bucket: string, key: string, data: string | ArrayBuffer | ArrayBufferView, options?: FilePutOptions): Promise<{ key: string; size: number; sha256: string }>;
  delete(bucket: string, key: string): Promise<Json | null>;
  list(bucket: string, options?: FileListOptions): Promise<{ items: { key: string; size: number; contentType: string; updatedAt: string }[]; nextCursor?: string }>;
  signedUrl(bucket: string, key: string, options?: FileSignedUrlOptions): Promise<SignedUrlResult>;
}

export interface Secrets {
  get(name: string): string | null;
}

export interface FunctionsClient {
  call<A = Json, R = Json>(target: string, args?: A): Promise<R>;
}

export interface QueueClient {
  enqueue(queue: string, payload: Json, options?: QueueSendOptions): Promise<{ id: string; duplicate: boolean }>;
  send(queue: string, payload: Json, options?: QueueSendOptions): Promise<{ id: string; duplicate: boolean }>;
}

export interface Context {
  readonly db: Db;
  readonly files: Files;
  readonly secrets: Secrets;
  readonly fetch: typeof fetch;
  readonly functions: FunctionsClient;
  readonly queue: QueueClient;
  readonly log: Log;
  readonly settings: Readonly<Record<string, string>>;
  readonly invocation: InvocationInfo;
  readonly UserError: UserErrorConstructor;
}

export type CallHandler<A = Json, R = Json | void> = (ctx: Context, args: A) => Promise<R> | R;

export type Access = "public" | "signed-in" | "api-key";

export interface CallOptions {
  access?: Access;
}

export interface HttpOptions {
  path: string;
  methods?: ("GET" | "HEAD" | "POST" | "PUT" | "PATCH" | "DELETE" | "OPTIONS")[];
  access?: Access;
}

export interface ScheduleOptions {
  timezone?: string;
  overlap?: "skip" | "queue" | "allow";
  catchUp?: "latest" | "all" | "none";
}

export interface ChangeOptions {
  database: string;
  collection?: string;
  ops?: ("insert" | "update" | "delete")[];
  batch?: number;
  maxWaitMs?: number;
  concurrency?: number;
  onFailure?: "skip" | "block";
  consistency?: "available" | "strict";
  mode?: "all" | "latest";
  onEpochChange?: "resync" | "block";
  includeOwnWrites?: boolean;
  maxAttempts?: number;
}

export interface QueueOptions {
  queue: string;
  concurrency?: number;
  batchSize?: number;
}

export interface Handler<T extends string, O, F> {
  readonly trigger: T;
  readonly options: Readonly<O>;
  readonly handler: F;
}

export declare function call<A = Json, R = Json | void>(handler: CallHandler<A, R>): Handler<"call", CallOptions, CallHandler<A, R>>;
export declare function call<A = Json, R = Json | void>(options: CallOptions, handler: CallHandler<A, R>): Handler<"call", CallOptions, CallHandler<A, R>>;
export declare function http<F extends (ctx: Context, request: unknown) => unknown>(options: HttpOptions, handler: F): Handler<"http", HttpOptions, F>;
export declare function schedule<F extends (ctx: Context, event: unknown) => unknown>(cron: string, handler: F): Handler<"schedule", ScheduleOptions & { cron: string }, F>;
export declare function schedule<F extends (ctx: Context, event: unknown) => unknown>(cron: string, options: ScheduleOptions, handler: F): Handler<"schedule", ScheduleOptions & { cron: string }, F>;
export declare function onChange<F extends (ctx: Context, event: unknown) => unknown>(options: ChangeOptions, handler: F): Handler<"change", ChangeOptions, F>;
export declare function onQueue<F extends (ctx: Context, event: unknown) => unknown>(options: QueueOptions, handler: F): Handler<"queue", QueueOptions, F>;
export declare function job<F extends (ctx: Context, args: unknown) => unknown>(handler: F): Handler<"job", Record<string, never>, F>;

export interface Resources {
  secrets?: string[];
  databases?: string[];
  buckets?: string[];
  queues?: string[];
}

export declare function defineFunction(resources?: Resources): { readonly resources: Required<Resources> };
