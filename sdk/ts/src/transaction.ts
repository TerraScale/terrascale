import { transactionOpToWire, type TransactionOpKind } from './enums.js';
import { CollectionHandle } from './collection.js';
import type { RequestOptions } from './http.js';
import type { SdkResult } from './result.js';
import type {
  AnyCollectionDef,
  CollectionShape,
  InferInsertInput,
  InferUpdateInput,
} from './schema.js';
import type { TransactionOperation, TransactionRequest, TransactionResponse } from './types.js';

export type TransactionExecutor = (
  request: TransactionRequest,
  options?: RequestOptions,
) => Promise<SdkResult<TransactionResponse>>;

export type CollectionTarget = string | AnyCollectionDef | CollectionHandle<CollectionShape>;

export interface TransactionCreateOptions {
  readonly id?: string;
}

function collectionName(target: CollectionTarget): string {
  return typeof target === 'string' ? target : target.name;
}

export class TransactionBuilder {
  readonly #execute: TransactionExecutor;
  readonly #operations: TransactionOperation[] = [];

  constructor(execute: TransactionExecutor) {
    this.#execute = execute;
  }

  get size(): number {
    return this.#operations.length;
  }

  get operations(): readonly TransactionOperation[] {
    return [...this.#operations];
  }

  create<TShape extends CollectionShape>(
    collection: CollectionHandle<TShape>,
    data: TShape['insert'],
    options?: TransactionCreateOptions,
  ): this;
  create<TDef extends AnyCollectionDef>(collection: TDef, data: InferInsertInput<TDef>, options?: TransactionCreateOptions): this;
  create(collection: string, data: Record<string, unknown>, options?: TransactionCreateOptions): this;
  create(collection: CollectionTarget, data: object, options?: TransactionCreateOptions): this {
    return this.#push('create', collection, options?.id, data);
  }

  update<TShape extends CollectionShape>(collection: CollectionHandle<TShape>, id: string, data: TShape['update']): this;
  update<TDef extends AnyCollectionDef>(collection: TDef, id: string, data: InferUpdateInput<TDef>): this;
  update(collection: string, id: string, data: Record<string, unknown>): this;
  update(collection: CollectionTarget, id: string, data: object): this {
    return this.#push('update', collection, id, data);
  }

  upsert<TShape extends CollectionShape>(collection: CollectionHandle<TShape>, id: string, data: TShape['insert']): this;
  upsert<TDef extends AnyCollectionDef>(collection: TDef, id: string, data: InferInsertInput<TDef>): this;
  upsert(collection: string, id: string, data: Record<string, unknown>): this;
  upsert(collection: CollectionTarget, id: string, data: object): this {
    return this.#push('upsert', collection, id, data);
  }

  delete(collection: CollectionTarget, id: string): this {
    return this.#push('delete', collection, id, undefined);
  }

  toRequest(): TransactionRequest {
    return { operations: [...this.#operations] };
  }

  commit(options?: RequestOptions): Promise<SdkResult<TransactionResponse>> {
    return this.#execute(this.toRequest(), options);
  }

  #push(op: TransactionOpKind, collection: CollectionTarget, id: string | undefined, data: object | undefined): this {
    this.#operations.push({
      op: transactionOpToWire[op],
      collection: collectionName(collection),
      ...(id === undefined ? {} : { id }),
      ...(data === undefined ? {} : { data }),
    });
    return this;
  }
}
