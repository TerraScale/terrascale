import { pathOf, unwrapItems, type RequestOptions, type Transport } from './http.js';
import type { SdkResult } from './result.js';
import type { CreatedOAuthClientResponse, CreateOAuthClientRequest, DeletedResponse, OAuthClientInfo } from './types.js';

export class OAuthClientsClient {
  readonly #transport: Transport;

  constructor(transport: Transport) {
    this.#transport = transport;
  }

  create(projectId: string, input: CreateOAuthClientRequest, options?: RequestOptions): Promise<SdkResult<CreatedOAuthClientResponse>> {
    return this.#transport.json<CreatedOAuthClientResponse>({
      method: 'POST',
      path: pathOf('projects', projectId, 'oauth', 'clients'),
      json: {
        name: input.name,
        redirectUris: [...input.redirectUris],
        ...(input.scopes === undefined ? {} : { scopes: input.scopes }),
        ...(input.isPublic === undefined ? {} : { isPublic: input.isPublic }),
      },
      options,
    });
  }

  list(projectId: string, options?: RequestOptions): Promise<SdkResult<OAuthClientInfo[]>> {
    return this.#transport
      .json<unknown>({ method: 'GET', path: pathOf('projects', projectId, 'oauth', 'clients'), options })
      .then((result) => unwrapItems<OAuthClientInfo>(result));
  }

  delete(projectId: string, clientId: string, options?: RequestOptions): Promise<SdkResult<DeletedResponse>> {
    return this.#transport.json<DeletedResponse>({
      method: 'DELETE',
      path: pathOf('projects', projectId, 'oauth', 'clients', clientId),
      options,
    });
  }
}
