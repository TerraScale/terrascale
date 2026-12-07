import { CollectionHandle, type CollectionContext, type CreateIndexOptions } from './collection.js';
import { toDownloadedObject, type DownloadedObject } from './files.js';
import { scopedPath, unwrapItems, type RequestOptions, type RequestPath, type Transport } from './http.js';
import { LiveSession, type LiveSessionOptions } from './live/session.js';
import { subscribeTo, type CollectionSubscription, type SubscribeOptions } from './realtime.js';
import { ok, type SdkResult } from './result.js';
import {
  isCollectionDef,
  toCreateRequest,
  toFieldDefinition,
  toRelationDefinition,
  type AnyCollectionDef,
  type FieldSpec,
  type RelationSpec,
  type ShapeOf,
  type UntypedShape,
} from './schema.js';
import { TransactionBuilder } from './transaction.js';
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

  constructor(transport: Transport, projectId: string | undefined, name: string) {
    this.#transport = transport;
    this.projectId = projectId ?? '';
    this.name = name;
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
    const ctx: CollectionContext = { transport: this.#transport, projectId: this.projectId, database: this.name };
    return typeof target === 'string' ? new CollectionHandle(ctx, target) : new CollectionHandle(ctx, target.name, target);
  }

  get(options?: RequestOptions): Promise<SdkResult<DatabaseDetails>> {
    return this.#transport.json<DatabaseDetails>({ method: 'GET', path: this.#path(), options });
  }

  subscribe<T = Record<string, unknown>>(options: SubscribeOptions = {}): CollectionSubscription<T> {
    return subscribeTo<T>(this.#transport, this.#path('events'), options, true);
  }

  listCollections(options?: RequestOptions): Promise<SdkResult<CollectionDefinition[]>> {
    return this.#transport
      .json<unknown>({ method: 'GET', path: this.#path('collections'), options })
      .then((result) => unwrapItems<CollectionDefinition>(result));
  }

  createCollection(
    definition: AnyCollectionDef | CreateCollectionRequest,
    options?: RequestOptions,
  ): Promise<SdkResult<CollectionDefinition>> {
    return this.#transport.json<CollectionDefinition>({
      method: 'POST',
      path: this.#path('collections'),
      json: isCollectionDef(definition) ? toCreateRequest(definition) : definition,
      options,
    });
  }

  getCollection(name: string, options?: RequestOptions): Promise<SdkResult<CollectionDefinition>> {
    return this.#transport.json<CollectionDefinition>({ method: 'GET', path: this.#path('collections', name), options });
  }

  dropCollection(name: string, options?: RequestOptions): Promise<SdkResult<DeletedResponse>> {
    return this.#transport.json<DeletedResponse>({ method: 'DELETE', idempotent: true, path: this.#path('collections', name), options });
  }

  addField(collection: string, name: string, spec: FieldSpec, options?: RequestOptions): Promise<SdkResult<CollectionDefinition>> {
    return this.#transport.json<CollectionDefinition>({
      method: 'POST',
      path: this.#path('collections', collection, 'fields'),
      json: { field: toFieldDefinition(name, spec) },
      options,
    });
  }

  addRelation(collection: string, name: string, spec: RelationSpec, options?: RequestOptions): Promise<SdkResult<CollectionDefinition>> {
    return this.#transport.json<CollectionDefinition>({
      method: 'POST',
      path: this.#path('collections', collection, 'relations'),
      json: { relation: toRelationDefinition(name, spec) },
      options,
    });
  }

  dropField(collection: string, field: string, options?: RequestOptions): Promise<SdkResult<CollectionDefinition>> {
    return this.#transport.json<CollectionDefinition>({
      method: 'DELETE', idempotent: true,
      path: this.#path('collections', collection, 'fields', field),
      options,
    });
  }

  dropRelation(collection: string, relation: string, options?: RequestOptions): Promise<SdkResult<CollectionDefinition>> {
    return this.#transport.json<CollectionDefinition>({
      method: 'DELETE', idempotent: true,
      path: this.#path('collections', collection, 'relations', relation),
      options,
    });
  }

  listIndexes(collection: string, options?: RequestOptions): Promise<SdkResult<IndexInfo[]>> {
    return this.#transport
      .json<unknown>({ method: 'GET', path: this.#path('collections', collection, 'indexes'), options })
      .then((result) => unwrapItems<IndexInfo>(result));
  }

  createIndex(
    collection: string,
    name: string,
    fields: readonly string[],
    options?: CreateIndexOptions,
  ): Promise<SdkResult<CollectionDefinition>> {
    return this.#transport.json<CollectionDefinition>({
      method: 'POST',
      path: this.#path('collections', collection, 'indexes'),
      json: { name, fields: [...fields], unique: options?.unique ?? false },
      options,
    });
  }

  dropIndex(collection: string, index: string, options?: RequestOptions): Promise<SdkResult<DeletedResponse>> {
    return this.#transport.json<DeletedResponse>({
      method: 'DELETE', idempotent: true,
      path: this.#path('collections', collection, 'indexes', index),
      options,
    });
  }

  getStorage(options?: RequestOptions): Promise<SdkResult<DatabaseStorageStatus>> {
    return this.#transport.json<DatabaseStorageStatus>({ method: 'GET', path: this.#path('storage'), options });
  }

  evict(options?: RequestOptions): Promise<SdkResult<EvictDatabaseResponse>> {
    return this.#transport.json<EvictDatabaseResponse>({ method: 'POST', path: this.#path('evict'), transfer: true, options });
  }

  hydrate(options?: RequestOptions): Promise<SdkResult<HydrateDatabaseResponse>> {
    return this.#transport.json<HydrateDatabaseResponse>({ method: 'POST', path: this.#path('hydrate'), transfer: true, options });
  }

  createBackup(options?: CreateBackupOptions): Promise<SdkResult<BackupInfo>> {
    return this.#transport.json<BackupInfo>({
      method: 'POST',
      path: this.#path('backups'),
      transfer: true,
      json: options?.label === undefined ? {} : { label: options.label },
      options,
    });
  }

  listBackups(options?: RequestOptions): Promise<SdkResult<BackupInfo[]>> {
    return this.#transport
      .json<unknown>({ method: 'GET', path: this.#path('backups'), options })
      .then((result) => unwrapItems<BackupInfo>(result));
  }

  backupList(options?: RequestOptions): Promise<SdkResult<BackupList>> {
    return this.#transport.json<BackupList>({ method: 'GET', path: this.#path('backups'), options });
  }

  async downloadBackup(backupId: string, options?: RequestOptions): Promise<SdkResult<DownloadedBackup>> {
    const opened = await this.#transport.stream({ method: 'GET', path: this.#path('backups', backupId, 'download'), transfer: true, options });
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
      path: this.#path('backups', backupId, 'restore'),
      transfer: true,
      options,
    });
  }

  deleteBackup(backupId: string, options?: RequestOptions): Promise<SdkResult<BackupDeletedResponse>> {
    return this.#transport.json<BackupDeletedResponse>({ method: 'DELETE', idempotent: true, path: this.#path('backups', backupId), options });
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
      path: this.#path('transactions'),
      json: request,
      options,
    });
  }

  #path(...rest: readonly string[]): RequestPath {
    return scopedPath(this.projectId, 'databases', this.name, ...rest);
  }
}
