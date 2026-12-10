import { DatabaseClient } from './database.js';
import { pathOf, unwrapItems, type RequestOptions, type Transport } from './http.js';
import { pageQuery, unwrapPage, type PageOptions } from './pagination.js';
import type { CreateDatabaseOptions } from './projects.js';
import type { SdkResult } from './result.js';
import type { DatabaseInfo, DeletedResponse } from './types.js';
import type { Page } from './types-account.js';
import type { DatabaseDetails } from './types-data.js';

export class DatabasesClient {
  readonly #transport: Transport;

  constructor(transport: Transport) {
    this.#transport = transport;
  }

  list(options?: PageOptions): Promise<SdkResult<DatabaseInfo[]>> {
    return this.#transport
      .json<unknown>({ method: 'GET', path: '/databases', query: pageQuery(options), options })
      .then((result) => unwrapItems<DatabaseInfo>(result));
  }

  listPage(options?: PageOptions): Promise<SdkResult<Page<DatabaseInfo>>> {
    return this.#transport
      .json<unknown>({ method: 'GET', path: '/databases', query: pageQuery(options), options })
      .then((result) => unwrapPage<DatabaseInfo>(result));
  }

  create(name: string, options?: CreateDatabaseOptions): Promise<SdkResult<DatabaseInfo>> {
    return this.#transport.json<DatabaseInfo>({
      method: 'POST',
      path: '/databases',
      json: { name, ...(options?.regions === undefined ? {} : { regions: [...options.regions] }) },
      options,
    });
  }

  get(name: string, options?: RequestOptions): Promise<SdkResult<DatabaseDetails>> {
    return this.#transport.json<DatabaseDetails>({ method: 'GET', path: pathOf('databases', name), options });
  }

  delete(name: string, options?: RequestOptions): Promise<SdkResult<DeletedResponse>> {
    return this.#transport.json<DeletedResponse>({ method: 'DELETE', idempotent: true, path: pathOf('databases', name), options });
  }

  db(name: string): DatabaseClient {
    return new DatabaseClient(this.#transport, undefined, name);
  }
}
