import { transactionOpToWire, type TransactionOpKind } from './enums.js';
import { CollectionHandle, documentPayloadError, mergeUnsetPatch } from './collection.js';
import type { RequestOptions } from './http.js';
import { createSdkError, fail, type SdkError, type SdkResult } from './result.js';
import type {
  AnyCollectionDef,
  CollectionFieldKey,
  CollectionShape,
  InferInsertInput,
  InferUpdateInput,
} from './schema.js';
import type { TransactionOperation, TransactionRequest, TransactionResponse } from './types.js';
import type { NativeQueueHandle } from './queue.js';
import { toSendPayload } from './queue-payload.js';
import type { TopicHandle } from './topic.js';
import type { QueueSendOptions } from './types-queues.js';

export interface TransactionOptions extends RequestOptions {
  readonly returnDocuments?: boolean | undefined;
}

export type TransactionExecutor = (
  request: TransactionRequest,
  options?: RequestOptions,
) => Promise<SdkResult<TransactionResponse>>;

export type CollectionTarget = string | AnyCollectionDef | CollectionHandle<CollectionShape>;

export interface TransactionCreateOptions {
  readonly id?: string | undefined;
}

export interface TransactionUpdateOptions<TField extends string = string> {
  readonly ifUpdatedAt?: string | undefined;
  readonly unset?: readonly TField[] | undefined;
}

export interface TransactionUpsertOptions {
  readonly ifUpdatedAt?: string | undefined;
}

export interface TransactionDeleteOptions {
  readonly ifUpdatedAt?: string | undefined;
  readonly ifExists?: boolean | undefined;
}

function collectionName(target: CollectionTarget): string {
  return typeof target === 'string' ? target : target.name;
}

export class TransactionBuilder {
  readonly #execute: TransactionExecutor;
  readonly #operations: TransactionOperation[] = [];
  #returnDocuments: boolean | undefined;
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
    return this.#push('update', collection, id, body.data, false, options?.ifUpdatedAt);
  }

  upsert<TShape extends CollectionShape>(
    collection: CollectionHandle<TShape>,
    id: string,
    data: TShape['insert'],
    options?: TransactionUpsertOptions,
  ): this;
  upsert<TDef extends AnyCollectionDef>(collection: TDef, id: string, data: InferInsertInput<TDef>, options?: TransactionUpsertOptions): this;
  upsert(collection: string, id: string, data: Record<string, unknown>, options?: TransactionUpsertOptions): this;
  upsert(collection: CollectionTarget, id: string, data: object, options?: TransactionUpsertOptions): this {
    return this.#pushDocument('upsert', collection, id, data, options?.ifUpdatedAt);
  }

  delete<TShape extends CollectionShape>(collection: CollectionHandle<TShape>, id: string, options?: TransactionDeleteOptions): this;
  delete(collection: CollectionTarget, id: string, options?: TransactionDeleteOptions): this;
  delete(collection: CollectionTarget, id: string, options?: TransactionDeleteOptions): this {
    return this.#push('delete', collection, id, undefined, options?.ifExists === true, options?.ifUpdatedAt);
  }

  check<TShape extends CollectionShape>(collection: CollectionHandle<TShape>, id: string, ifUpdatedAt: string): this;
  check(collection: CollectionTarget, id: string, ifUpdatedAt: string): this;
  check(collection: CollectionTarget, id: string, ifUpdatedAt: string): this {
    if (!id || !ifUpdatedAt) {
      return this.#reject(createSdkError('invalid', 'validation_error', 'Check requires id and ifUpdatedAt.'));
    }
    return this.#push('check', collection, id, undefined, false, ifUpdatedAt);
  }

  enqueue<T>(queue: string | NativeQueueHandle<T>, body: T, options?: QueueSendOptions): this {
    const payload = toSendPayload(body, options);
    if (!payload.ok) {
      return this.#reject(payload.error);
    }
    return this.#push('enqueue', typeof queue === 'string' ? queue : queue.name, undefined, payload.data);
  }

  publish<T>(topic: string | TopicHandle<T>, body: T, options?: QueueSendOptions): this {
    const payload = toSendPayload(body, options);
    if (!payload.ok) {
      return this.#reject(payload.error);
    }
    return this.#push('publish', typeof topic === 'string' ? topic : topic.name, undefined, payload.data);
  }

  ack(queue: string | NativeQueueHandle<unknown>, id: string, lease: string): this {
    if (!id || !lease) {
      return this.#reject(createSdkError('invalid', 'validation_error', 'Ack requires id and lease.'));
    }
    return this.#push('ack', typeof queue === 'string' ? queue : queue.name, id, { lease });
  }

  returnDocuments(enabled: boolean): this {
    this.#returnDocuments = enabled;
    return this;
  }

  toRequest(options?: { readonly returnDocuments?: boolean | undefined }): TransactionRequest {
    const returnDocuments = options?.returnDocuments ?? this.#returnDocuments;
    return {
      operations: [...this.#operations],
      ...(returnDocuments === undefined ? {} : { returnDocuments }),
    };
  }

  commit(options?: TransactionOptions): Promise<SdkResult<TransactionResponse>> {
    if (this.#error !== undefined) {
      return Promise.resolve(fail(this.#error));
    }
    const returnDocuments = options?.returnDocuments ?? this.#returnDocuments;
    const request = this.toRequest(returnDocuments === false ? { returnDocuments: false } : undefined);
    return this.#execute(request, options);
  }

  #reject(error: SdkError): this {
    this.#error ??= error;
    return this;
  }

  #pushDocument(
    op: TransactionOpKind,
    collection: CollectionTarget,
    id: string | undefined,
    data: object,
    ifUpdatedAt?: string,
  ): this {
    const payloadError = documentPayloadError(data, 'Transaction document');
    return payloadError === undefined ? this.#push(op, collection, id, data, false, ifUpdatedAt) : this.#reject(payloadError);
  }

  #push(
    op: TransactionOpKind,
    collection: CollectionTarget,
    id: string | undefined,
    data: object | undefined,
    ifExists = false,
    ifUpdatedAt?: string,
  ): this {
    const operation: { -readonly [K in keyof TransactionOperation]: TransactionOperation[K] } = {
      op: transactionOpToWire[op],
      collection: collectionName(collection),
    };
    if (id !== undefined) {
      operation.id = id;
    }
    if (data !== undefined) {
      operation.data = data;
    }
    if (ifExists) {
      operation.ifExists = true;
    }
    if (ifUpdatedAt !== undefined) {
      operation.ifUpdatedAt = ifUpdatedAt;
    }
    this.#operations.push(operation);
    return this;
  }
}
