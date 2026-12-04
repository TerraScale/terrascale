import { CollectionHandle, type CollectionContext } from './collection.js';
import { pathOf, unwrapItems, type RequestOptions, type Transport } from './http.js';
import type { SdkResult } from './result.js';
import { isCollectionDef, toCreateRequest, type AnyCollectionDef, type ShapeOf, type UntypedShape } from './schema.js';
import { TransactionBuilder } from './transaction.js';
import type {
  CollectionDefinition,
  CreateCollectionRequest,
  DeletedResponse,
  TransactionRequest,
  TransactionResponse,
} from './types.js';

export class DatabaseClient {
  readonly projectId: string;
  readonly name: string;
  readonly #transport: Transport;

  constructor(transport: Transport, projectId: string, name: string) {
    this.#transport = transport;
    this.projectId = projectId;
    this.name = name;
  }

  collection<TDef extends AnyCollectionDef>(definition: TDef): CollectionHandle<ShapeOf<TDef>>;
  collection<TData extends object = Record<string, unknown>>(name: string): CollectionHandle<UntypedShape<TData>>;
  collection(target: string | AnyCollectionDef): CollectionHandle<ShapeOf<AnyCollectionDef>> | CollectionHandle<UntypedShape> {
    const ctx: CollectionContext = { transport: this.#transport, projectId: this.projectId, database: this.name };
    return typeof target === 'string' ? new CollectionHandle(ctx, target) : new CollectionHandle(ctx, target.name, target);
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
    return this.#transport.json<DeletedResponse>({ method: 'DELETE', path: this.#path('collections', name), options });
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

  #path(...rest: readonly string[]): string {
    return pathOf('projects', this.projectId, 'databases', this.name, ...rest);
  }
}
