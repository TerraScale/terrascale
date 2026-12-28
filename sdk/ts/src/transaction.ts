import { transactionOpToWire, type TransactionOpKind } from './enums.js';
import { CollectionHandle, documentPayloadError, mergeUnsetPatch } from './collection.js';
import type { RequestOptions } from './http.js';
import { fail, type SdkError, type SdkResult } from './result.js';
import type {
  AnyCollectionDef,
  CollectionFieldKey,
  CollectionShape,
  InferInsertInput,
  InferUpdateInput,
} from './schema.js';
import type { TransactionOperation, TransactionRequest, TransactionResponse } from './types.js';

export interface TransactionOptions extends RequestOptions {
  readonly returnDocuments?: boolean;
}

export type TransactionExecutor = (
  request: TransactionRequest,
  options?: RequestOptions,
) => Promise<SdkResult<TransactionResponse>>;

export type CollectionTarget = string | AnyCollectionDef | CollectionHandle<CollectionShape>;

export interface TransactionDeleteOptions {
  readonly ifExists?: boolean;
}

export interface TransactionCreateOptions {
  readonly id?: string;
}

export interface TransactionUpdateOptions<TField extends string = string> {
  readonly unset?: readonly TField[];
}

function collectionName(target: CollectionTarget): string {
  return typeof target === 'string' ? target : target.name;
}

export class TransactionBuilder {
  readonly #execute: TransactionExecutor;
  readonly #operations: TransactionOperation[] = [];
  #error: SdkError | undefined;

  constructor(execute: TransactionExecutor) {
    this.#execute = execute;
  }

  get size(): number {
    return this.#operations.length;
  }

  get operations(): readonly TransactionOperation[] {
    return [...this.#operations];
  }

  get validationError(): SdkError | undefined {
    return this.#error;
  }

  create<TShape extends CollectionShape>(
    collection: CollectionHandle<TShape>,
    data: TShape['insert'],
    options?: TransactionCreateOptions,
  ): this;
  create<TDef extends AnyCollectionDef>(collection: TDef, data: InferInsertInput<TDef>, options?: TransactionCreateOptions): this;
  create(collection: string, data: Record<string, unknown>, options?: TransactionCreateOptions): this;
  create(collection: CollectionTarget, data: object, options?: TransactionCreateOptions): this {
    return this.#pushDocument('create', collection, options?.id, data);
  }

  update<TShape extends CollectionShape>(
    collection: CollectionHandle<TShape>,
    id: string,
    data: TShape['update'],
    options?: TransactionUpdateOptions<TShape['field']>,
  ): this;
  update<TDef extends AnyCollectionDef>(
    collection: TDef,
    id: string,
    data: InferUpdateInput<TDef>,
    options?: TransactionUpdateOptions<CollectionFieldKey<TDef>>,
  ): this;
  update(collection: string, id: string, data: Record<string, unknown>, options?: TransactionUpdateOptions): this;
  update(collection: CollectionTarget, id: string, data: object, options?: TransactionUpdateOptions): this {
    const body = mergeUnsetPatch(data, options?.unset);
    if (!body.ok) {
      return this.#reject(body.error);
    }
    return this.#push('update', collection, id, body.data);
  }

  upsert<TShape extends CollectionShape>(collection: CollectionHandle<TShape>, id: string, data: TShape['insert']): this;
  upsert<TDef extends AnyCollectionDef>(collection: TDef, id: string, data: InferInsertInput<TDef>): this;
  upsert(collection: string, id: string, data: Record<string, unknown>): this;
  upsert(collection: CollectionTarget, id: string, data: object): this {
    return this.#pushDocument('upsert', collection, id, data);
  }

  delete<TShape extends CollectionShape>(collection: CollectionHandle<TShape>, id: string, options?: TransactionDeleteOptions): this;
  delete(collection: CollectionTarget, id: string, options?: TransactionDeleteOptions): this;
  delete(collection: CollectionTarget, id: string, options?: TransactionDeleteOptions): this {
    return this.#push('delete', collection, id, undefined, options?.ifExists);
  }

  toRequest(): TransactionRequest {
    return { operations: [...this.#operations] };
  }

  commit(options?: TransactionOptions): Promise<SdkResult<TransactionResponse>> {
    if (this.#error !== undefined) {
      return Promise.resolve(fail(this.#error));
    }
    const request = this.toRequest();
    return this.#execute(options?.returnDocuments === false ? { ...request, returnDocuments: false } : request, options);
  }

  #reject(error: SdkError): this {
    this.#error ??= error;
    return this;
  }

  #pushDocument(op: TransactionOpKind, collection: CollectionTarget, id: string | undefined, data: object): this {
    const payloadError = documentPayloadError(data, 'Transaction document');
    return payloadError === undefined ? this.#push(op, collection, id, data) : this.#reject(payloadError);
  }

  #push(op: TransactionOpKind, collection: CollectionTarget, id: string | undefined, data: object | undefined, ifExists = false): this {
    this.#operations.push({
      op: transactionOpToWire[op],
      collection: collectionName(collection),
      ...(id === undefined ? {} : { id }),
      ...(data === undefined ? {} : { data }),
      ...(ifExists ? { ifExists } : {}),
    });
    return this;
  }
}
