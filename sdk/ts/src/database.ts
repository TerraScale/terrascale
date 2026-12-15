import { CollectionHandle, sessionRevision, type CollectionContext, type CreateIndexOptions } from './collection.js';
import { liveCacheIdentity, liveIdentity, type LiveCacheIdentity } from './live/identity.js';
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
import { ok, type SdkResult } from './result.js';
import {
  isCollectionDef,
  toCreateRequest,
  type AnyCollectionDef,
  type FieldSpec,
  type RelationSpec,
  type ShapeOf,
  type UntypedShape,
} from './schema.js';
import { TransactionBuilder } from './transaction.js';
import { ChannelHandle } from './channel.js';
import { RealtimeChannels, type RealtimeOptions } from './channel-socket.js';
import { QueueHandle } from './queue.js';
import type { ChannelStats, QueueStats } from './types-queues.js';
import type {
  BackupDeletedResponse,
  BackupInfo,
  BackupList,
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

export interface DownloadedBackup extends DownloadedObject {
  readonly backupId: string;
  readonly sha256: string | null;
  readonly fileName: string | null;
}

export interface CreateBackupOptions extends RequestOptions {
  readonly label?: string;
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
      json: isCollectionDef(definition) ? toCreateRequest(definition) : definition,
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
    options?: RequestOptions,
  ): Promise<SdkResult<TransactionResponse>> {
    const tx = this.beginTransaction();
    await build(tx);
    return tx.commit(options);
  }

  runTransaction(request: TransactionRequest, options?: RequestOptions): Promise<SdkResult<TransactionResponse>> {
    return this.#transport.json<TransactionResponse>({
      method: 'POST',
      path: this.#transactionsPath,
      json: request,
      options,
    });
  }

  queue<T = unknown>(name: string): QueueHandle<T> {
    return new QueueHandle<T>(this.#transport, this.#queuesPath, name);
  }

  listQueues(options?: RequestOptions): Promise<SdkResult<QueueStats[]>> {
    return this.#transport
      .json<unknown>({ method: 'GET', path: this.#queuesPath, options })
      .then((result) => unwrapItems<QueueStats>(result, 'queues'));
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
