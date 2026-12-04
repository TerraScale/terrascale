import { keyPath, pathOf, unwrapItems, type OpenResponse, type RequestOptions, type Transport, type UploadBody } from './http.js';
import { fail, ok, type SdkResult } from './result.js';
import type { BucketInfo, DeletedResponse, ObjectInfo } from './types.js';

export interface ListObjectsOptions extends RequestOptions {
  readonly prefix?: string;
}

export interface PutObjectOptions extends RequestOptions {
  readonly contentType?: string;
}

export interface DownloadedObject {
  readonly key: string;
  readonly contentType: string;
  readonly contentLength: number | null;
  readonly headers: Headers;
  readonly body: ReadableStream<Uint8Array> | null;
  readonly bodyUsed: boolean;
  arrayBuffer(): Promise<SdkResult<ArrayBuffer>>;
  bytes(): Promise<SdkResult<Uint8Array>>;
  text(): Promise<SdkResult<string>>;
  blob(): Promise<SdkResult<Blob>>;
}

function parseLength(value: string | null): number | null {
  if (value === null || value.trim() === '') {
    return null;
  }
  const parsed = Number(value);
  return Number.isSafeInteger(parsed) && parsed >= 0 ? parsed : null;
}

export function toDownloadedObject(key: string, opened: OpenResponse): DownloadedObject {
  const { response, classify, release } = opened;
  const read = async <T>(reader: () => Promise<T>): Promise<SdkResult<T>> => {
    try {
      return ok(await reader());
    } catch (cause) {
      return fail(classify(cause));
    } finally {
      release();
    }
  };
  return {
    key,
    contentType: response.headers.get('content-type') ?? 'application/octet-stream',
    contentLength: parseLength(response.headers.get('content-length')),
    headers: response.headers,
    body: response.body,
    get bodyUsed(): boolean {
      return response.bodyUsed;
    },
    arrayBuffer: () => read(() => response.arrayBuffer()),
    bytes: () => read(async () => new Uint8Array(await response.arrayBuffer())),
    text: () => read(() => response.text()),
    blob: () => read(() => response.blob()),
  };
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

  put(key: string, body: UploadBody, options?: PutObjectOptions): Promise<SdkResult<ObjectInfo>> {
    return this.#files.putObject(this.name, key, body, options);
  }

  get(key: string, options?: RequestOptions): Promise<SdkResult<DownloadedObject>> {
    return this.#files.getObject(this.name, key, options);
  }

  delete(key: string, options?: RequestOptions): Promise<SdkResult<DeletedResponse>> {
    return this.#files.deleteObject(this.name, key, options);
  }

  drop(options?: RequestOptions): Promise<SdkResult<DeletedResponse>> {
    return this.#files.deleteBucket(this.name, options);
  }
}

export class FilesClient {
  readonly projectId: string;
  readonly #transport: Transport;

  constructor(transport: Transport, projectId: string) {
    this.#transport = transport;
    this.projectId = projectId;
  }

  bucket(name: string): BucketHandle {
    return new BucketHandle(this, name);
  }

  listBuckets(options?: RequestOptions): Promise<SdkResult<BucketInfo[]>> {
    return this.#transport
      .json<unknown>({ method: 'GET', path: this.#bucketsPath(), options })
      .then((result) => unwrapItems<BucketInfo>(result));
  }

  createBucket(name: string, options?: RequestOptions): Promise<SdkResult<BucketInfo>> {
    return this.#transport.json<BucketInfo>({ method: 'POST', path: this.#bucketsPath(), json: { name }, options });
  }

  deleteBucket(name: string, options?: RequestOptions): Promise<SdkResult<DeletedResponse>> {
    return this.#transport.json<DeletedResponse>({ method: 'DELETE', path: this.#bucketsPath(name), options });
  }

  listObjects(bucket: string, options?: ListObjectsOptions): Promise<SdkResult<ObjectInfo[]>> {
    const prefix = options?.prefix;
    return this.#transport
      .json<unknown>({
        method: 'GET',
        path: this.#bucketsPath(bucket, 'objects'),
        query: { prefix: prefix === undefined || prefix === '' ? undefined : prefix },
        options,
      })
      .then((result) => unwrapItems<ObjectInfo>(result));
  }

  putObject(bucket: string, key: string, body: UploadBody, options?: PutObjectOptions): Promise<SdkResult<ObjectInfo>> {
    return this.#transport.json<ObjectInfo>({
      method: 'PUT',
      path: this.#objectPath(bucket, key),
      body,
      contentType: options?.contentType,
      options,
    });
  }

  async getObject(bucket: string, key: string, options?: RequestOptions): Promise<SdkResult<DownloadedObject>> {
    const opened = await this.#transport.stream({ method: 'GET', path: this.#objectPath(bucket, key), options });
    return opened.ok ? ok(toDownloadedObject(key, opened.data)) : opened;
  }

  deleteObject(bucket: string, key: string, options?: RequestOptions): Promise<SdkResult<DeletedResponse>> {
    return this.#transport.json<DeletedResponse>({ method: 'DELETE', path: this.#objectPath(bucket, key), options });
  }

  #bucketsPath(...rest: readonly string[]): string {
    return pathOf('projects', this.projectId, 'buckets', ...rest);
  }

  #objectPath(bucket: string, key: string): string {
    return `${this.#bucketsPath(bucket, 'objects')}/${keyPath(key)}`;
  }
}
