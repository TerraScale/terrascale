import { DatabaseClient } from './database.js';
import { FilesClient } from './files.js';
import { pathOf, unwrapItems, type RequestOptions, type Transport } from './http.js';
import { WebhooksClient } from './webhooks.js';
import type { SdkResult } from './result.js';
import type { ApiKeyInfo, CreatedApiKeyResponse, DatabaseInfo, DeletedResponse, ProjectInfo } from './types.js';

export class ProjectsClient {
  readonly #transport: Transport;

  constructor(transport: Transport) {
    this.#transport = transport;
  }

  list(options?: RequestOptions): Promise<SdkResult<ProjectInfo[]>> {
    return this.#transport
      .json<unknown>({ method: 'GET', path: '/projects', options })
      .then((result) => unwrapItems<ProjectInfo>(result));
  }

  create(name: string, options?: RequestOptions): Promise<SdkResult<ProjectInfo>> {
    return this.#transport.json<ProjectInfo>({ method: 'POST', path: '/projects', json: { name }, options });
  }

  delete(projectId: string, options?: RequestOptions): Promise<SdkResult<DeletedResponse>> {
    return this.#transport.json<DeletedResponse>({ method: 'DELETE', path: pathOf('projects', projectId), options });
  }

  listKeys(projectId: string, options?: RequestOptions): Promise<SdkResult<ApiKeyInfo[]>> {
    return this.#transport
      .json<unknown>({ method: 'GET', path: pathOf('projects', projectId, 'keys'), options })
      .then((result) => unwrapItems<ApiKeyInfo>(result));
  }

  createKey(projectId: string, name: string, options?: RequestOptions): Promise<SdkResult<CreatedApiKeyResponse>> {
    return this.#transport.json<CreatedApiKeyResponse>({
      method: 'POST',
      path: pathOf('projects', projectId, 'keys'),
      json: { name },
      options,
    });
  }

  deleteKey(projectId: string, keyId: string, options?: RequestOptions): Promise<SdkResult<DeletedResponse>> {
    return this.#transport.json<DeletedResponse>({
      method: 'DELETE',
      path: pathOf('projects', projectId, 'keys', keyId),
      options,
    });
  }

  revokeKey(projectId: string, keyId: string, options?: RequestOptions): Promise<SdkResult<DeletedResponse>> {
    return this.deleteKey(projectId, keyId, options);
  }

  listDatabases(projectId: string, options?: RequestOptions): Promise<SdkResult<DatabaseInfo[]>> {
    return this.#transport
      .json<unknown>({ method: 'GET', path: pathOf('projects', projectId, 'databases'), options })
      .then((result) => unwrapItems<DatabaseInfo>(result));
  }

  createDatabase(projectId: string, name: string, options?: RequestOptions): Promise<SdkResult<DatabaseInfo>> {
    return this.#transport.json<DatabaseInfo>({
      method: 'POST',
      path: pathOf('projects', projectId, 'databases'),
      json: { name },
      options,
    });
  }

  deleteDatabase(projectId: string, database: string, options?: RequestOptions): Promise<SdkResult<DeletedResponse>> {
    return this.#transport.json<DeletedResponse>({
      method: 'DELETE',
      path: pathOf('projects', projectId, 'databases', database),
      options,
    });
  }

  db(projectId: string, database: string): DatabaseClient {
    return new DatabaseClient(this.#transport, projectId, database);
  }

  files(projectId: string): FilesClient {
    return new FilesClient(this.#transport, projectId);
  }

  webhooks(projectId: string): WebhooksClient {
    return new WebhooksClient(this.#transport, projectId);
  }
}
