import { CollectionHandle, sessionRevision, type CollectionContext, type CreateIndexOptions } from './collection.js';
import { liveCacheIdentity, liveIdentity, type LiveCacheIdentity } from './live/identity.js';
import { streamDocuments, type DatabaseExportOptions, type ExportedDocument } from './database-export.js';
import { toDownloadedObject, type DownloadedObject } from './files.js';
import {
  appendSegment,
  appendStatic,
  scopedPath,
  unwrapItems,
  type RequestOptions,
  type RequestPath,
  type Transport,
} from './http.js';
import { LiveSession, type LiveSessionOptions } from './live/session.js';
import { subscribeTo, type CollectionSubscription, type SubscribeOptions } from './realtime.js';
import { createSdkError, fail, ok, withRetryInfo, type SdkError, type SdkResult } from './result.js';
import {
  isCollectionDef,
  toCreateRequest,
  type AnyCollectionDef,
  type FieldSpec,
  type RelationSpec,
  type ShapeOf,
  type UntypedShape,
} from './schema.js';
import { TransactionBuilder, type TransactionOptions } from './transaction.js';
import { ChannelHandle } from './channel.js';
import { RealtimeChannels, type RealtimeOptions } from './channel-socket.js';
import { NativeQueueHandle, type NativeQueueOptions, type QueueListOptions } from './queue.js';
import { intInRange } from './queue-payload.js';
import { TopicHandle } from './topic.js';
import type { ChannelStats, QueueImportResult, QueueList, TopicList } from './types-queues.js';
import type {
  BackupDeletedResponse,
  BackupInfo,
  BackupList,
  BulkCreateCollectionsResponse,
  CollectionDefinition,
  CreateCollectionRequest,
  DatabaseStorageStatus,
  DeletedResponse,
  EvictDatabaseResponse,
  RestoreBackupResponse,
  TransactionRequest,
  TransactionResponse,
} from './types.js';
import type { DatabaseDetails, HydrateDatabaseResponse, IndexInfo } from './types-data.js';

export const MAX_BULK_COLLECTIONS = 100;

const MAX_PREPARED_OPERATIONS = 250;

const MAX_PREPARED_BYTES = 2 * 1024 * 1024;

const prepareBody = (request: TransactionRequest) => ({ ...request, operations: [], prepare: request.operations });

function canPrepare(request: TransactionRequest): boolean {
  if (request.operations.length === 0 || request.operations.length > MAX_PREPARED_OPERATIONS) {
    return false;
  }
  try {
    return new TextEncoder().encode(JSON.stringify(prepareBody(request))).byteLength <= MAX_PREPARED_BYTES;
  } catch {
    return true;
  }
}

export interface DownloadedBackup extends DownloadedObject {
  readonly backupId: string;
  readonly sha256: string | null;
  readonly fileName: string | null;
}

export interface CreateCollectionsOptions extends RequestOptions {
  readonly skipExisting?: boolean | undefined;
}

export interface CreateBackupOptions extends RequestOptions {
  readonly label?: string | undefined;
}

function fileNameOf(disposition: string | null): string | null {
  if (disposition === null) {
    return null;
  }
  const star = /filename\*=(?:UTF-8'')?([^;]+)/i.exec(disposition);
  if (star?.[1] !== undefined) {
    try {
      return decodeURIComponent(star[1].trim().replace(/^"|"$/g, ''));
    } catch {
      return star[1].trim();
    }
  }
  const plain = /filename=("?)([^";]+)\1/i.exec(disposition);
  return plain?.[2] ?? null;
}

export class DatabaseClient {
  readonly projectId: string;
  readonly name: string;
  readonly #transport: Transport;
  readonly #basePath: RequestPath;
  readonly #collectionsPath: RequestPath;
  readonly #eventsPath: RequestPath;
  readonly #storagePath: RequestPath;
  readonly #backupsPath: RequestPath;
  readonly #transactionsPath: RequestPath;
  readonly #queuesPath: RequestPath;
  readonly #topicsPath: RequestPath;
  readonly #channelsPath: RequestPath;
  #realtime: RealtimeChannels | null = null;

  constructor(transport: Transport, projectId: string | undefined, name: string) {
    this.#transport = transport;
    this.projectId = projectId ?? '';
    this.name = name;
    const basePath = scopedPath(this.projectId, 'databases', this.name);
    this.#basePath = basePath;
    this.#collectionsPath = appendStatic(basePath, '/collections');
    this.#eventsPath = appendStatic(basePath, '/events');
    this.#storagePath = appendStatic(basePath, '/storage');
    this.#backupsPath = appendStatic(basePath, '/backups');
    this.#transactionsPath = appendStatic(basePath, '/transactions');
    this.#queuesPath = appendStatic(basePath, '/queues');
    this.#topicsPath = appendStatic(basePath, '/topics');
    this.#channelsPath = appendStatic(basePath, '/channels');
  }

  get [sessionRevision](): number {
    return this.#transport.sessionRevision;
  }

  get [liveIdentity](): LiveCacheIdentity {
    return liveCacheIdentity(this.#transport, this.projectId, this.name);
  }

  get projectInferred(): boolean {
    return this.projectId === '';
  }

  live(options?: LiveSessionOptions): LiveSession {
    return new LiveSession(this.#transport, (...rest) => this.#path(...rest), options);
  }

  collection<TDef extends AnyCollectionDef>(definition: TDef): CollectionHandle<ShapeOf<TDef>>;
  collection<TData extends object = Record<string, unknown>>(name: string): CollectionHandle<UntypedShape<TData>>;
  collection(target: string | AnyCollectionDef): CollectionHandle<ShapeOf<AnyCollectionDef>> | CollectionHandle<UntypedShape> {
    const ctx: CollectionContext = { transport: this.#transport, projectId: this.projectId, database: this.name, owner: this };
    return typeof target === 'string' ? new CollectionHandle(ctx, target) : new CollectionHandle(ctx, target.name, target);
  }

  get(options?: RequestOptions): Promise<SdkResult<DatabaseDetails>> {
    return this.#transport.json<DatabaseDetails>({ method: 'GET', path: this.#basePath, options });
  }

  subscribe<T = Record<string, unknown>>(options: SubscribeOptions = {}): CollectionSubscription<T> {
    return subscribeTo<T>(this.#transport, this.#eventsPath, options, true);
  }

  streamDocuments(options?: DatabaseExportOptions): AsyncGenerator<SdkResult<ExportedDocument>, void, void> {
    return streamDocuments(this.#transport, appendStatic(this.#basePath, '/export'), options);
  }

  listCollections(options?: RequestOptions): Promise<SdkResult<CollectionDefinition[]>> {
    return this.#transport
      .json<unknown>({ method: 'GET', path: this.#collectionsPath, options })
      .then((result) => unwrapItems<CollectionDefinition>(result));
  }

  createCollection(
    definition: AnyCollectionDef | CreateCollectionRequest,
    options?: RequestOptions,
  ): Promise<SdkResult<CollectionDefinition>> {
    return this.#transport.json<CollectionDefinition>({
      method: 'POST',
      path: this.#collectionsPath,
      atomicWrite: true,
      json: isCollectionDef(definition) ? toCreateRequest(definition) : definition,
      options,
    });
  }

  createCollections(
    definitions: readonly (AnyCollectionDef | CreateCollectionRequest)[],
    options?: CreateCollectionsOptions,
  ): Promise<SdkResult<BulkCreateCollectionsResponse>> {
    if (!Array.isArray(definitions) || definitions.length === 0 || definitions.length > MAX_BULK_COLLECTIONS) {
      return Promise.resolve(
        fail(
          createSdkError(
            'invalid',
            'validation_error',
            `createCollections accepts between 1 and ${MAX_BULK_COLLECTIONS} collections per request.`,
          ),
        ),
      );
    }
    const collections = definitions.map(def => isCollectionDef(def) ? toCreateRequest(def) : def);
    return this.#transport.json<BulkCreateCollectionsResponse>({
      method: 'POST',
      path: appendStatic(this.#collectionsPath, '/bulk/create'),
      atomicWrite: true,
      json: { collections, skipExisting: options?.skipExisting ?? false },
      options,
    });
  }

  getCollection(name: string, options?: RequestOptions): Promise<SdkResult<CollectionDefinition>> {
    return this.#transport.json<CollectionDefinition>({ method: 'GET', path: appendSegment(this.#collectionsPath, name), options });
  }

  dropCollection(name: string, options?: RequestOptions): Promise<SdkResult<DeletedResponse>> {
    return this.#transport.json<DeletedResponse>({
      method: 'DELETE',
      idempotent: true,
      path: appendSegment(this.#collectionsPath, name),
      options,
    });
  }

  addField(collection: string, name: string, spec: FieldSpec, options?: RequestOptions): Promise<SdkResult<CollectionDefinition>> {
    return this.collection(collection).addField(name, spec, options);
  }

  addRelation(collection: string, name: string, spec: RelationSpec, options?: RequestOptions): Promise<SdkResult<CollectionDefinition>> {
    return this.collection(collection).addRelation(name, spec, options);
  }

  dropField(collection: string, field: string, options?: RequestOptions): Promise<SdkResult<CollectionDefinition>> {
    return this.collection(collection).dropField(field, options);
  }

  dropRelation(collection: string, relation: string, options?: RequestOptions): Promise<SdkResult<CollectionDefinition>> {
    return this.collection(collection).dropRelation(relation, options);
  }

  listIndexes(collection: string, options?: RequestOptions): Promise<SdkResult<IndexInfo[]>> {
    return this.collection(collection).listIndexes(options);
  }

  createIndex(
    collection: string,
    name: string,
    fields: readonly string[],
    options?: CreateIndexOptions,
  ): Promise<SdkResult<CollectionDefinition>> {
    return this.collection(collection).createIndex(name, fields, options);
  }

  dropIndex(collection: string, index: string, options?: RequestOptions): Promise<SdkResult<DeletedResponse>> {
    return this.collection(collection).dropIndex(index, options);
  }

  getStorage(options?: RequestOptions): Promise<SdkResult<DatabaseStorageStatus>> {
    return this.#transport.json<DatabaseStorageStatus>({ method: 'GET', path: this.#storagePath, options });
  }

  evict(options?: RequestOptions): Promise<SdkResult<EvictDatabaseResponse>> {
    return this.#transport.json<EvictDatabaseResponse>({ method: 'POST', path: appendStatic(this.#basePath, '/evict'), transfer: true, options });
  }

  hydrate(options?: RequestOptions): Promise<SdkResult<HydrateDatabaseResponse>> {
    return this.#transport.json<HydrateDatabaseResponse>({
      method: 'POST',
      path: appendStatic(this.#basePath, '/hydrate'),
      transfer: true,
      options,
    });
  }

  createBackup(options?: CreateBackupOptions): Promise<SdkResult<BackupInfo>> {
    return this.#transport.json<BackupInfo>({
      method: 'POST',
      path: this.#backupsPath,
      transfer: true,
      json: options?.label === undefined ? {} : { label: options.label },
      options,
    });
  }

  listBackups(options?: RequestOptions): Promise<SdkResult<BackupInfo[]>> {
    return this.#transport
      .json<unknown>({ method: 'GET', path: this.#backupsPath, options })
      .then((result) => unwrapItems<BackupInfo>(result));
  }

  backupList(options?: RequestOptions): Promise<SdkResult<BackupList>> {
    return this.#transport.json<BackupList>({ method: 'GET', path: this.#backupsPath, options });
  }

  async downloadBackup(backupId: string, options?: RequestOptions): Promise<SdkResult<DownloadedBackup>> {
    const opened = await this.#transport.stream({
      method: 'GET',
      path: appendStatic(appendSegment(this.#backupsPath, backupId), '/download'),
      transfer: true,
      options,
    });
    if (!opened.ok) {
      return opened;
    }
    const headers = opened.data.response.headers;
    const download = Object.assign(toDownloadedObject(backupId, opened.data), {
      backupId,
      sha256: headers.get('x-terrascale-sha256'),
      fileName: fileNameOf(headers.get('content-disposition')),
    });
    return ok(download);
  }

  restoreBackup(backupId: string, options?: RequestOptions): Promise<SdkResult<RestoreBackupResponse>> {
    return this.#transport.json<RestoreBackupResponse>({
      method: 'POST',
      path: appendStatic(appendSegment(this.#backupsPath, backupId), '/restore'),
      transfer: true,
      options,
    });
  }

  deleteBackup(backupId: string, options?: RequestOptions): Promise<SdkResult<BackupDeletedResponse>> {
    return this.#transport.json<BackupDeletedResponse>({
      method: 'DELETE',
      idempotent: true,
      path: appendSegment(this.#backupsPath, backupId),
      options,
    });
  }

  beginTransaction(): TransactionBuilder {
    return new TransactionBuilder((request, options) => this.runTransaction(request, options));
  }

  async transaction(
    build: (tx: TransactionBuilder) => void | Promise<void>,
    options?: TransactionOptions,
  ): Promise<SdkResult<TransactionResponse>> {
    const tx = this.beginTransaction();
    await build(tx);
    return tx.commit(options);
  }

  async runTransaction(request: TransactionRequest, options?: RequestOptions): Promise<SdkResult<TransactionResponse>> {
    const limits = this.#transport.transactionLimits(options);
    if (limits && canPrepare(request) && request.operations.every(op => op.op === 'Upsert' && op.id !== undefined && op.ifUpdatedAt === undefined)) {
      return confirmTransaction(request, await this.#recoverableTransaction(request, limits, options));
    }
    const result = await this.#transport.json<TransactionResponse>({
      method: 'POST',
      path: this.#transactionsPath,
      atomicWrite: true,
      json: request,
      options,
    });
    return confirmTransaction(request, result);
  }

  async #recoverableTransaction(
    request: TransactionRequest,
    { deadline, attempts }: { deadline: number | null; attempts: number },
    options?: TransactionOptions,
  ): Promise<SdkResult<TransactionResponse>> {
    const revision = this.#transport.sessionRevision;
    const path = this.#transactionsPath;
    const prepared = await this.#transport.json<{ commitTicket: string }>({
      method: 'POST', path, idempotent: true, options,
      json: prepareBody(request),
    });
    if (!prepared.ok) return prepared;
    const commitTicket = prepared.data?.commitTicket;
    if (typeof commitTicket !== 'string' || !commitTicket) {
      return fail(createSdkError('parse', 'invalid_response', 'Expected a transaction ticket.'));
    }
    let unknown: SdkError | undefined;
    for (let attempt = 1; ; attempt++) {
      if (revision !== this.#transport.sessionRevision) {
        return fail(unknown ?? createSdkError('aborted', 'aborted', 'Session changed before commit.'));
      }
      const timeoutMs = deadline === null ? null : deadline - Date.now();
      if (timeoutMs !== null && timeoutMs <= 0) {
        return fail(unknown ?? createSdkError('timeout', 'timeout', 'Transaction deadline elapsed.'));
      }
      const result = await this.#transport.json<TransactionResponse>({
        method: 'POST', path, atomicWrite: true, json: { operations: [], commitTicket },
        options: { ...options, timeoutMs, maxAttempts: 1 },
      });
      if (result.ok) return result;
      const error = result.error;
      if (error.kind !== 'network' && error.outcomeUnknown !== true) {
        if (unknown) return fail(unknown);
        return error.code === 'transaction_unknown' || error.kind === 'parse' || error.kind === 'aborted'
          ? fail(withRetryInfo(error, false, true)) : result;
      }
      unknown ??= withRetryInfo(error, false, true);
      if (attempt >= attempts || error.kind !== 'network') return fail(unknown);
    }
  }

  topic<T = unknown>(name: string): TopicHandle<T> {
    return new TopicHandle<T>(this.#transport, this.#topicsPath, name);
  }

  topics(options?: RequestOptions): Promise<SdkResult<TopicList>> {
    return this.#transport.json<TopicList>({ method: 'GET', path: this.#topicsPath, options });
  }

  queue<T = unknown>(name: string, options?: NativeQueueOptions): NativeQueueHandle<T> {
    return new NativeQueueHandle<T>(this.#transport, this.#queuesPath, name, options);
  }

  async exportQueues(options?: RequestOptions): Promise<SdkResult<DownloadedObject>> {
    const opened = await this.#transport.stream({
      method: 'GET',
      path: appendStatic(this.#basePath, '/export/queues'),
      accept: 'application/x-ndjson',
      transfer: true,
      options,
    });
    return opened.ok ? ok(toDownloadedObject('queues.ndjson', opened.data)) : opened;
  }

  importQueues(ndjson: string, options?: RequestOptions): Promise<SdkResult<QueueImportResult>> {
    return this.#transport.fastPostJson<QueueImportResult>(appendStatic(this.#queuesPath, '/import'), ndjson, false, options);
  }

  listQueues(options?: QueueListOptions): Promise<SdkResult<QueueList>> {
    const problem = intInRange('limit', options?.limit, 1, 100);
    if (problem !== null) {
      return Promise.resolve(fail(problem));
    }
    return this.#transport.json<QueueList>({
      method: 'GET',
      path: this.#queuesPath,
      query: {
        ...(options?.limit === undefined ? {} : { limit: String(options.limit) }),
        ...(options?.cursor === undefined || options.cursor === '' ? {} : { cursor: options.cursor }),
      },
      options,
    });
  }

  channel<T = unknown, P = unknown>(name: string): ChannelHandle<T, P> {
    return new ChannelHandle<T, P>(this.#transport, this.#channelsPath, name, () => this.#sharedRealtime());
  }

  listChannels(options?: RequestOptions): Promise<SdkResult<ChannelStats[]>> {
    return this.#transport
      .json<unknown>({ method: 'GET', path: this.#channelsPath, options })
      .then((result) => unwrapItems<ChannelStats>(result, 'channels'));
  }

  realtime(options?: RealtimeOptions): RealtimeChannels {
    return new RealtimeChannels(this.#transport, appendStatic(this.#channelsPath, '/socket'), options);
  }

  #sharedRealtime(): RealtimeChannels {
    if (this.#realtime === null || this.#realtime.closed) {
      this.#realtime = this.realtime();
    }
    return this.#realtime;
  }

  #path(...rest: readonly string[]): RequestPath {
    return scopedPath(this.projectId, 'databases', this.name, ...rest);
  }
}

function confirmTransaction(request: TransactionRequest, result: SdkResult<TransactionResponse>): SdkResult<TransactionResponse> {
  if (!result.ok) return result;
  const receipt = result.data;
  const items = receipt?.results;
  if (Array.isArray(items) && items.length === request.operations.length
    && !('committed' in receipt && receipt.committed !== true)
    && request.operations.every((operation, index) => {
      const item = receipt.results[index];
      return item?.op === operation.op && item.collection === operation.collection
        && typeof item.id === 'string' && item.id.length > 0 && (operation.id === undefined || operation.id === item.id)
        && (item.missing === undefined || item.missing === false
          || (item.missing === true && operation.op === 'Delete' && operation.ifExists === true));
    })) return result;
  return fail(withRetryInfo(createSdkError('parse', 'invalid_response', 'Transaction receipt does not match the operations.'), false, true));
}
