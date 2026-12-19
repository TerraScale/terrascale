import { invalidHeadersError, invalidTokenError, isHeaderValue } from './http-errors.js';
import { pathOf, unwrapItems, type RequestOptions, type Transport } from './http.js';
import { pageQuery, unwrapPage, type PageOptions } from './pagination.js';
import { fail, type SdkResult } from './result.js';
import type { CreatedOAuthClientResponse, CreateOAuthClientRequest, DeletedResponse, OAuthClientInfo } from './types.js';
import type {
  ExchangeCodeRequest,
  OAuthRevokeResponse,
  OAuthTokenResponse,
  OidcUserInfo,
  Page,
  RefreshTokenRequest,
  RevokeTokenRequest,
  UpdateOAuthClientRequest,
} from './types-account.js';

const FORM_CONTENT_TYPE = 'application/x-www-form-urlencoded';

function form(fields: Readonly<Record<string, string | undefined>>): string {
  const body = new URLSearchParams();
  for (const [name, value] of Object.entries(fields)) {
    if (value !== undefined && value !== '') {
      body.append(name, value);
    }
  }
  return body.toString();
}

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

  list(projectId: string, options?: PageOptions): Promise<SdkResult<OAuthClientInfo[]>> {
    return this.#transport
      .json<unknown>({ method: 'GET', path: pathOf('projects', projectId, 'oauth', 'clients'), query: pageQuery(options), options })
      .then((result) => unwrapItems<OAuthClientInfo>(result));
  }

  listPage(projectId: string, options?: PageOptions): Promise<SdkResult<Page<OAuthClientInfo>>> {
    return this.#transport
      .json<unknown>({ method: 'GET', path: pathOf('projects', projectId, 'oauth', 'clients'), query: pageQuery(options), options })
      .then((result) => unwrapPage<OAuthClientInfo>(result));
  }

  update(
    projectId: string,
    clientId: string,
    input: UpdateOAuthClientRequest,
    options?: RequestOptions,
  ): Promise<SdkResult<OAuthClientInfo>> {
    return this.#transport.json<OAuthClientInfo>({
      method: 'PATCH',
      path: pathOf('projects', projectId, 'oauth', 'clients', clientId),
      json: {
        ...(input.name === undefined ? {} : { name: input.name }),
        ...(input.redirectUris === undefined ? {} : { redirectUris: [...input.redirectUris] }),
      },
      options,
    });
  }

  rotateSecret(projectId: string, clientId: string, options?: RequestOptions): Promise<SdkResult<CreatedOAuthClientResponse>> {
    return this.#transport.json<CreatedOAuthClientResponse>({
      method: 'POST',
      path: pathOf('projects', projectId, 'oauth', 'clients', clientId, 'rotate-secret'),
      options,
    });
  }

  delete(projectId: string, clientId: string, options?: RequestOptions): Promise<SdkResult<DeletedResponse>> {
    return this.#transport.json<DeletedResponse>({
      method: 'DELETE',
      idempotent: true,
      path: pathOf('projects', projectId, 'oauth', 'clients', clientId),
      options,
    });
  }

  exchangeCode(input: ExchangeCodeRequest, options?: RequestOptions): Promise<SdkResult<OAuthTokenResponse>> {
    return this.#transport.json<OAuthTokenResponse>({
      method: 'POST',
      path: '/oauth/token',
      body: form({
        grant_type: 'authorization_code',
        code: input.code,
        redirect_uri: input.redirectUri,
        code_verifier: input.codeVerifier,
        client_id: input.clientId,
        client_secret: input.clientSecret,
      }),
      contentType: FORM_CONTENT_TYPE,
      options,
    });
  }

  refreshToken(input: RefreshTokenRequest, options?: RequestOptions): Promise<SdkResult<OAuthTokenResponse>> {
    return this.#transport.json<OAuthTokenResponse>({
      method: 'POST',
      path: '/oauth/token',
      body: form({
        grant_type: 'refresh_token',
        refresh_token: input.refreshToken,
        scope: input.scope,
        client_id: input.clientId,
        client_secret: input.clientSecret,
      }),
      contentType: FORM_CONTENT_TYPE,
      options,
    });
  }

  revokeToken(input: RevokeTokenRequest, options?: RequestOptions): Promise<SdkResult<OAuthRevokeResponse>> {
    return this.#transport.json<OAuthRevokeResponse>({
      method: 'POST',
      path: '/oauth/revoke',
      body: form({
        token: input.token,
        token_type_hint: input.tokenTypeHint,
        client_id: input.clientId,
        client_secret: input.clientSecret,
      }),
      contentType: FORM_CONTENT_TYPE,
      options,
    });
  }

  getUserInfo(accessToken?: string, options?: RequestOptions): Promise<SdkResult<OidcUserInfo>> {
    let headers: Headers;
    try {
      headers = new Headers(options?.headers);
    } catch {
      return Promise.resolve(fail(invalidHeadersError(options?.headers)));
    }
    if (accessToken !== undefined && accessToken !== '') {
      if (!isHeaderValue(accessToken)) {
        return Promise.resolve(fail(invalidTokenError(false)));
      }
      try {
        headers.set('authorization', `Bearer ${accessToken}`);
      } catch {
        return Promise.resolve(fail(invalidTokenError(false)));
      }
    }
    return this.#transport.json<OidcUserInfo>({ method: 'GET', path: '/oauth/userinfo', options: { ...options, headers } });
  }
}
