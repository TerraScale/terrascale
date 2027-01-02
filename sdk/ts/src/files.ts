import {
  joinPath,
  keyPath,
  scopedPath,
  unwrapItems,
  type OpenResponse,
  type RequestOptions,
  type RequestPath,
  type Transport,
  type UploadBody,
} from './http.js';
import { headerPairs, withRedactedHeaders } from './http-errors.js';
import { pageQuery, unwrapPage, type PageOptions } from './pagination.js';
import { createSdkError, fail, ok, type SdkResult } from './result.js';
import type { BucketInfo, DeletedResponse, ObjectInfo } from './types.js';
import type { Page } from './types-account.js';
import type { ObjectMetadata } from './types-data.js';

export interface ListObjectsOptions extends PageOptions {
  readonly prefix?: string;
}

export interface PutObjectOptions extends RequestOptions {
  readonly contentType?: string;
  readonly ifNoneMatch?: '*';
  readonly ifMatch?: string;
}

export interface DownloadLinkOptions extends RequestOptions {
  readonly expiresIn?: number;
}

export interface UploadLinkOptions extends RequestOptions {
  readonly expiresIn?: number;
  readonly contentType?: string;
  readonly maxBytes?: number;
  readonly createOnly?: boolean;
}

export interface FileLink {
  readonly url: string;
  readonly method: 'GET' | 'PUT';
  readonly headers: Readonly<Record<string, string>>;
  readonly expiresAt: string;
}

export interface CopyObjectOptions extends RequestOptions {
  readonly sourceBucket?: string;
  readonly ifMatch?: string;
  readonly ifNoneMatch?: '*';
  readonly targetIfMatch?: string;
}

export type ByteRange = string | { readonly start: number; readonly end?: number } | { readonly suffix: number };

export interface GetObjectOptions extends RequestOptions {
  readonly ifNoneMatch?: string;
  readonly ifMatch?: string;
  readonly range?: ByteRange;
  readonly disposition?: 'inline' | 'attachment';
}

export interface HeadObjectOptions extends RequestOptions {
  readonly ifNoneMatch?: string;
  readonly ifMatch?: string;
}

export interface DownloadedObject {
  readonly key: string;
  readonly status: number;
  readonly notModified: boolean;
  readonly partial: boolean;
  readonly contentType: string;
  readonly contentLength: number | null;
  readonly contentRange: string | null;
  readonly etag: string | null;
  readonly lastModified: string | null;
  readonly sha256: string | null;
  readonly headers: Headers;
  readonly body: ReadableStream<Uint8Array> | null;
  readonly bodyUsed: boolean;
  arrayBuffer(): Promise<SdkResult<ArrayBuffer>>;
  bytes(): Promise<SdkResult<Uint8Array>>;
  text(): Promise<SdkResult<string>>;
  blob(): Promise<SdkResult<Blob>>;
  close(): Promise<void>;
}

function parseLength(value: string | null): number | null {
  if (value === null || value.trim() === '') {
    return null;
  }
  const parsed = Number(value);
  return Number.isSafeInteger(parsed) && parsed >= 0 ? parsed : null;
}

function rangeHeader(range: ByteRange): string {
  if (typeof range === 'string') {
    return range.startsWith('bytes=') ? range : `bytes=${range}`;
  }
  if ('suffix' in range) {
    return `bytes=-${range.suffix}`;
  }
  return `bytes=${range.start}-${range.end ?? ''}`;
}

function guardedBody(source: ReadableStream<Uint8Array>, release: () => void): ReadableStream<Uint8Array> {
  const reader = source.getReader();
  return new ReadableStream<Uint8Array>({
    async pull(controller) {
      try {
        const chunk = await reader.read();
        if (chunk.done) {
          release();
          controller.close();
        } else {
          controller.enqueue(chunk.value);
        }
      } catch (cause) {
        release();
        controller.error(cause);
      }
    },
    async cancel(reason) {
      release();
      await reader.cancel(reason).catch(() => undefined);
    },
  });
}

export function toDownloadedObject(key: string, opened: OpenResponse): DownloadedObject {
  const { response, classify, release } = opened;
  const headers = response.headers;
  const notModified = response.status === 304;
  let wrapped: ReadableStream<Uint8Array> | null | undefined;
  if (notModified || response.body === null) {
    release();
  }
  const stream = (): ReadableStream<Uint8Array> | null => {
    if (wrapped === undefined) {
      wrapped = notModified || response.body === null ? null : guardedBody(response.body, release);
    }
    return wrapped;
  };
  const read = async <T>(reader: (source: Response) => Promise<T>): Promise<SdkResult<T>> => {
    try {
      const contentType = headers.get('content-type');
      return ok(await reader(new Response(stream(), contentType === null ? {} : { headers: { 'content-type': contentType } })));
    } catch (cause) {
      return fail(classify(cause));
    } finally {
      release();
    }
  };
  return withRedactedHeaders({
    key,
    status: response.status,
    notModified,
    partial: response.status === 206,
    contentType: headers.get('content-type') ?? 'application/octet-stream',
    contentLength: parseLength(headers.get('content-length')),
    contentRange: headers.get('content-range'),
    etag: headers.get('etag'),
    lastModified: headers.get('last-modified'),
    sha256: headers.get('x-terrascale-sha256'),
    headers,
    get body(): ReadableStream<Uint8Array> | null {
      return stream();
    },
    get bodyUsed(): boolean {
      return wrapped !== undefined && wrapped !== null && wrapped.locked;
    },
    arrayBuffer: () => read((source) => source.arrayBuffer()),
    bytes: () => read(async (source) => new Uint8Array(await source.arrayBuffer())),
    text: () => read((source) => source.text()),
    blob: () => read((source) => source.blob()),
    close: async () => {
      release();
      const body = stream();
      if (body !== null && !body.locked) {
        await body.cancel().catch(() => undefined);
      }
    },
  });
}

export class BucketHandle {
  readonly projectId: string;
  readonly name: string;
  readonly #files: FilesClient;

  constructor(files: FilesClient, name: string) {
    this.#files = files;
    this.projectId = files.projectId;
    this.name = name;
  }

  list(options?: ListObjectsOptions): Promise<SdkResult<ObjectInfo[]>> {
    return this.#files.listObjects(this.name, options);
  }

  listPage(options?: ListObjectsOptions): Promise<SdkResult<Page<ObjectInfo>>> {
    return this.#files.listObjectsPage(this.name, options);
  }

  put(key: string, body: UploadBody, options?: PutObjectOptions): Promise<SdkResult<ObjectInfo>> {
    return this.#files.putObject(this.name, key, body, options);
  }

  get(key: string, options?: GetObjectOptions): Promise<SdkResult<DownloadedObject>> {
    return this.#files.getObject(this.name, key, options);
  }

  head(key: string, options?: HeadObjectOptions): Promise<SdkResult<ObjectMetadata>> {
    return this.#files.headObject(this.name, key, options);
  }

  delete(key: string, options?: RequestOptions): Promise<SdkResult<DeletedResponse>> {
    return this.#files.deleteObject(this.name, key, options);
  }

  downloadLink(key: string, options?: DownloadLinkOptions): Promise<SdkResult<FileLink>> {
    return this.#files.createLink(this.name, 'GET', key, options);
  }

  uploadLink(key: string, options?: UploadLinkOptions): Promise<SdkResult<FileLink>> {
    return this.#files.createLink(this.name, 'PUT', key, options);
  }

  copy(sourceKey: string, key: string, options?: CopyObjectOptions): Promise<SdkResult<ObjectInfo>> {
    return this.#files.copyObject(this.name, sourceKey, key, options);
  }

  drop(options?: RequestOptions): Promise<SdkResult<DeletedResponse>> {
    return this.#files.deleteBucket(this.name, options);
  }
}

export class FilesClient {
  readonly projectId: string;
  readonly #transport: Transport;
  readonly #tenantId: string | undefined;

  constructor(transport: Transport, projectId?: string, tenantId?: string) {
    this.#transport = transport;
    this.projectId = projectId ?? '';
    this.#tenantId = tenantId;
  }

  forTenant(tenantId: string): FilesClient {
    return new FilesClient(this.#transport, this.projectId, tenantId ?? '');
  }

  bucket(name: string): BucketHandle {
    return new BucketHandle(this, name);
  }

  listBuckets(options?: PageOptions): Promise<SdkResult<BucketInfo[]>> {
    return this.#transport
      .json<unknown>({ method: 'GET', path: this.#bucketsPath(), query: pageQuery(options), files: true, options })
      .then((result) => unwrapItems<BucketInfo>(result));
  }

  listBucketsPage(options?: PageOptions): Promise<SdkResult<Page<BucketInfo>>> {
    return this.#transport
      .json<unknown>({ method: 'GET', path: this.#bucketsPath(), query: pageQuery(options), files: true, options })
      .then((result) => unwrapPage<BucketInfo>(result));
  }

  createBucket(name: string, options?: RequestOptions): Promise<SdkResult<BucketInfo>> {
    return this.#transport.json<BucketInfo>({ method: 'POST', path: this.#bucketsPath(), json: { name }, files: true, options });
  }

  deleteBucket(name: string, options?: RequestOptions): Promise<SdkResult<DeletedResponse>> {
    return this.#transport.json<DeletedResponse>({ method: 'DELETE', idempotent: true, path: this.#bucketsPath(name), files: true, options });
  }

  listObjects(bucket: string, options?: ListObjectsOptions): Promise<SdkResult<ObjectInfo[]>> {
    return this.#transport
      .json<unknown>({ method: 'GET', path: this.#bucketsPath(bucket, 'objects'), query: objectsQuery(options), files: true, options })
      .then((result) => unwrapItems<ObjectInfo>(result));
  }

  listObjectsPage(bucket: string, options?: ListObjectsOptions): Promise<SdkResult<Page<ObjectInfo>>> {
    return this.#transport
      .json<unknown>({ method: 'GET', path: this.#bucketsPath(bucket, 'objects'), query: objectsQuery(options), files: true, options })
      .then((result) => unwrapPage<ObjectInfo>(result));
  }

  putObject(bucket: string, key: string, body: UploadBody, options?: PutObjectOptions): Promise<SdkResult<ObjectInfo>> {
    return this.#transport.json<ObjectInfo>({
      method: 'PUT',
      path: this.#objectPath(bucket, key),
      idempotent: options?.ifNoneMatch === undefined && options?.ifMatch === undefined,
      transfer: true,
      files: true,
      body,
      contentType: options?.contentType,
      options: withHeaders(options, { 'if-none-match': options?.ifNoneMatch, 'if-match': options?.ifMatch }),
    });
  }

  async getObject(bucket: string, key: string, options?: GetObjectOptions): Promise<SdkResult<DownloadedObject>> {
    const opened = await this.#transport.stream({
      method: 'GET',
      path: this.#objectPath(bucket, key),
      transfer: true,
      files: true,
      query: { disposition: options?.disposition },
      allowStatus: [304],
      options: withHeaders(options, {
        'if-none-match': options?.ifNoneMatch,
        'if-match': options?.ifMatch,
        range: options?.range === undefined ? undefined : rangeHeader(options.range),
      }),
    });
    return opened.ok ? ok(toDownloadedObject(key, opened.data)) : opened;
  }

  async headObject(bucket: string, key: string, options?: HeadObjectOptions): Promise<SdkResult<ObjectMetadata>> {
    const opened = await this.#transport.stream({
      method: 'HEAD',
      path: this.#objectPath(bucket, key),
      files: true,
      allowStatus: [304],
      options: withHeaders(options, { 'if-none-match': options?.ifNoneMatch, 'if-match': options?.ifMatch }),
    });
    if (!opened.ok) {
      return opened;
    }
    const { response, release } = opened.data;
    release();
    await response.body?.cancel().catch(() => undefined);
    const headers = response.headers;
    return ok(withRedactedHeaders({
      key,
      status: response.status,
      notModified: response.status === 304,
      contentType: headers.get('content-type'),
      contentLength: parseLength(headers.get('content-length')),
      etag: headers.get('etag'),
      lastModified: headers.get('last-modified'),
      sha256: headers.get('x-terrascale-sha256'),
      headers,
    }));
  }

  deleteObject(bucket: string, key: string, options?: RequestOptions): Promise<SdkResult<DeletedResponse>> {
    return this.#transport.json<DeletedResponse>({ method: 'DELETE', idempotent: true, path: this.#objectPath(bucket, key), files: true, options });
  }

  createLink(bucket: string, method: 'GET' | 'PUT', key: string, options?: UploadLinkOptions): Promise<SdkResult<FileLink>> {
    return this.#transport.json<FileLink>({
      method: 'POST',
      path: this.#bucketsPath(bucket, 'links'),
      files: true,
      json: {
        method,
        key,
        expiresIn: options?.expiresIn,
        contentType: options?.contentType,
        maxBytes: options?.maxBytes,
        createOnly: options?.createOnly,
      },
      options,
    });
  }

  copyObject(bucket: string, sourceKey: string, key: string, options?: CopyObjectOptions): Promise<SdkResult<ObjectInfo>> {
    return this.#transport.json<ObjectInfo>({
      method: 'POST',
      path: this.#bucketsPath(bucket, 'copy'),
      transfer: true,
      files: true,
      json: {
        sourceKey,
        key,
        sourceBucket: options?.sourceBucket,
        ifMatch: options?.ifMatch,
        ifNoneMatch: options?.ifNoneMatch,
        targetIfMatch: options?.targetIfMatch,
      },
      options,
    });
  }

  #bucketsPath(...rest: readonly string[]): RequestPath {
    if (this.#tenantId === undefined) {
      return scopedPath(this.projectId, 'buckets', ...rest);
    }
    if (typeof this.#tenantId !== 'string' || !/^[0-9a-f]{32}$/.test(this.#tenantId)) {
      return { invalid: createSdkError('invalid', 'validation_error', 'tenantId must be 32 lowercase hexadecimal characters.') };
    }
    return scopedPath(this.projectId, 'tenants', this.#tenantId, 'buckets', ...rest);
  }

  #objectPath(bucket: string, key: string): RequestPath {
    return joinPath(this.#bucketsPath(bucket, 'objects'), keyPath(key));
  }
}

function objectsQuery(options: ListObjectsOptions | undefined): Readonly<Record<string, string | undefined>> {
  const prefix = options?.prefix;
  return { ...pageQuery(options), prefix: prefix === undefined || prefix === '' ? undefined : prefix };
}

function withHeaders<T extends RequestOptions>(
  options: T | undefined,
  extra: Readonly<Record<string, string | undefined>>,
): RequestOptions | undefined {
  const entries = Object.entries(extra).filter((entry): entry is [string, string] => entry[1] !== undefined);
  if (entries.length === 0) {
    return options;
  }
  let headers: Headers;
  try {
    headers = new Headers(options?.headers);
    for (const [name, value] of entries) {
      headers.set(name, value);
    }
  } catch {
    return { ...options, headers: [...headerPairs(options?.headers), ...entries] };
  }
  return { ...options, headers };
}
