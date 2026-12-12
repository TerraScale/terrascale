import { pathOf, type RequestOptions, type RequestPath, type Transport } from './http.js';
import { abortedError } from './http-errors.js';
import { createSdkError, fail, ok, type SdkResult } from './result.js';
import type { DeletedResponse } from './types.js';
import type {
  DeletedAppResponse,
  DeployAppRequest,
  DeployStackRequest,
  HostedAppInfo,
  HostedAppList,
  InvokeAppRequest,
  InvokeAppResponse,
  RollbackAppRequest,
  RollbackStackRequest,
  StackInfo,
  StackList,
} from './types-compute.js';

export const APP_REGION_HEADER = 'x-app-region';
export const APP_PRIMARY_REGION_HEADER = 'x-app-primary-region';
export const MAX_APP_PACKAGE_BYTES = 1024 * 1024;
export const MAX_APP_COMPONENT_BYTES = 4 * MAX_APP_PACKAGE_BYTES;
const ENCODING_CHUNK = 3 * 4096;

async function packComponent(bytes: Uint8Array): Promise<Uint8Array> {
  if (bytes.length <= 32768 || bytes[0] !== 0 || bytes[1] !== 97 || bytes[2] !== 115 || bytes[3] !== 109 ||
      typeof CompressionStream !== 'function' || typeof Blob !== 'function' || typeof Response !== 'function') {
    return bytes;
  }
  try {
    const source = new Blob([new Uint8Array(bytes)]).stream();
    const packed = await new Response(source.pipeThrough(new CompressionStream('gzip'))).arrayBuffer();
    return packed.byteLength < bytes.length ? new Uint8Array(packed) : bytes;
  } catch {
    return bytes;
  }
}

async function encodeComponent(component: Uint8Array): Promise<SdkResult<string>> {
  if (!(component instanceof Uint8Array) || component.length === 0 || component.length > MAX_APP_COMPONENT_BYTES) {
    return fail(createSdkError('invalid', 'validation_error', 'Provide a nonempty Wasm component of at most 4 MiB.'));
  }
  const bytes = await packComponent(component);
  if (bytes.length > MAX_APP_PACKAGE_BYTES) {
    return fail(createSdkError('invalid', 'validation_error', 'The Wasm package must fit in 1 MiB after gzip compression.'));
  }
  if (typeof btoa !== 'function') {
    return fail(createSdkError('invalid', 'validation_error', 'This runtime needs btoa to encode a Wasm package.'));
  }
  try {
    let encoded = '';
    for (let offset = 0; offset < bytes.length; offset += ENCODING_CHUNK) {
      encoded += btoa(String.fromCharCode(...bytes.subarray(offset, offset + ENCODING_CHUNK)));
    }
    return ok(encoded);
  } catch (cause) {
    return fail(createSdkError('invalid', 'validation_error', 'Could not encode the Wasm component.', null, cause));
  }
}

export class AppsClient {
  readonly projectId: string;
  readonly #transport: Transport;

  constructor(transport: Transport, projectId: string) {
    this.#transport = transport;
    this.projectId = projectId ?? '';
  }

  list(options?: RequestOptions): Promise<SdkResult<HostedAppList>> {
    return this.#transport.json<HostedAppList>({ method: 'GET', path: this.#path(), options });
  }

  get(name: string, options?: RequestOptions): Promise<SdkResult<HostedAppInfo>> {
    return this.#transport.json<HostedAppInfo>({ method: 'GET', path: this.#path(name), options });
  }

  async deploy(name: string, input: DeployAppRequest, options?: RequestOptions): Promise<SdkResult<HostedAppInfo>> {
    const path = this.#path(name, 'deploy');
    if (typeof path !== 'string') {
      return fail(path.invalid);
    }
    if (options?.signal?.aborted) {
      return fail(abortedError(options.signal.reason));
    }
    const encoded = await encodeComponent(input?.component);
    if (!encoded.ok) {
      return encoded;
    }
    return this.#transport.json<HostedAppInfo>({
      method: 'POST',
      path,
      json: { ...input, component: encoded.data },
      options,
    });
  }

  rollback(name: string, input: RollbackAppRequest = {}, options?: RequestOptions): Promise<SdkResult<HostedAppInfo>> {
    return this.#transport.json<HostedAppInfo>({ method: 'POST', path: this.#path(name, 'rollback'), json: input ?? {}, options });
  }

  invoke(name: string, input: InvokeAppRequest, options?: RequestOptions): Promise<SdkResult<InvokeAppResponse>> {
    if (input === null || typeof input !== 'object') {
      return Promise.resolve(fail(createSdkError('invalid', 'validation_error', 'Provide an invoke request with path and body.')));
    }
    return this.#transport.json<InvokeAppResponse>({ method: 'POST', path: this.#path(name, 'invoke'), json: input, options });
  }

  delete(name: string, options?: RequestOptions): Promise<SdkResult<DeletedAppResponse>> {
    return this.#transport.json<DeletedAppResponse>({ method: 'DELETE', idempotent: true, path: this.#path(name), options });
  }

  #path(...segments: string[]): RequestPath {
    return pathOf('projects', this.projectId, 'apps', ...segments);
  }
}

export class StacksClient {
  readonly projectId: string;
  readonly #transport: Transport;

  constructor(transport: Transport, projectId: string) {
    this.#transport = transport;
    this.projectId = projectId ?? '';
  }

  list(options?: RequestOptions): Promise<SdkResult<StackList>> {
    return this.#transport.json<StackList>({ method: 'GET', path: this.#path(), options });
  }

  get(name: string, options?: RequestOptions): Promise<SdkResult<StackInfo>> {
    return this.#transport.json<StackInfo>({ method: 'GET', path: this.#path(name), options });
  }

  deploy(name: string, input: DeployStackRequest, options?: RequestOptions): Promise<SdkResult<StackInfo>> {
    const path = this.#path(name, 'deploy');
    if (typeof path !== 'string') {
      return Promise.resolve(fail(path.invalid));
    }
    if (!input?.spec || name !== input.spec.name) {
      return Promise.resolve(fail(createSdkError('invalid', 'validation_error', 'The stack name must match spec.name.')));
    }
    return this.#transport.json<StackInfo>({ method: 'POST', path, json: input, options });
  }

  rollback(name: string, input: RollbackStackRequest = {}, options?: RequestOptions): Promise<SdkResult<StackInfo>> {
    return this.#transport.json<StackInfo>({ method: 'POST', path: this.#path(name, 'rollback'), json: input ?? {}, options });
  }

  delete(name: string, options?: RequestOptions): Promise<SdkResult<DeletedResponse>> {
    return this.#transport.json<DeletedResponse>({ method: 'DELETE', idempotent: true, path: this.#path(name), options });
  }

  #path(...segments: string[]): RequestPath {
    return pathOf('projects', this.projectId, 'stacks', ...segments);
  }
}
