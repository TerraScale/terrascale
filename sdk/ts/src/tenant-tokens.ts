import { createSdkError, fail, ok, type SdkResult } from './result.js';

export const TENANT_TOKEN_PREFIX = 'ts_tt_';
export const TENANT_TOKEN_DEFAULT_SECONDS = 900;
export const TENANT_TOKEN_MAX_SECONDS = 3600;

export type TenantTokenScope = 'db:read' | 'db:write' | 'db:admin' | 'live:subscribe';

export interface TenantTokenMinterOptions {
  readonly apiKeySecret: string;
  readonly keyId: string;
  readonly projectId: string;
  readonly defaultScopes?: readonly TenantTokenScope[];
  readonly now?: () => number;
}

export interface MintTenantTokenOptions {
  readonly scopes?: readonly TenantTokenScope[];
  readonly lifetimeSeconds?: number;
}

const ALLOWED: ReadonlySet<string> = new Set(['db:read', 'db:write', 'db:admin', 'live:subscribe']);
const LABEL = 'terrascale:tenant-token:v1';

export class TenantTokenMinter {
  readonly keyId: string;
  readonly projectId: string;
  readonly #defaultScopes: readonly TenantTokenScope[];
  readonly #now: () => number;
  readonly #signingKey: Promise<CryptoKey>;

  private constructor(options: TenantTokenMinterOptions, signingKey: Promise<CryptoKey>) {
    this.keyId = options.keyId;
    this.projectId = options.projectId;
    this.#defaultScopes = options.defaultScopes ?? ['db:read', 'db:write'];
    this.#now = options.now ?? Date.now;
    this.#signingKey = signingKey;
  }

  static create(options: TenantTokenMinterOptions): SdkResult<TenantTokenMinter> {
    const subtle = globalThis.crypto?.subtle;
    if (subtle === undefined) {
      return fail(createSdkError('invalid', 'crypto_unavailable', 'WebCrypto (globalThis.crypto.subtle) is not available.'));
    }
    if (!options.apiKeySecret.startsWith('ts_key_') || options.keyId === '' || options.projectId === '') {
      return fail(createSdkError('invalid', 'invalid_request', 'A tenant token minter needs the ts_key_ secret, its key id and its project id.'));
    }
    const encoder = new TextEncoder();
    const signingKey = subtle
      .importKey('raw', encoder.encode(options.apiKeySecret), { name: 'HMAC', hash: 'SHA-256' }, false, ['sign'])
      .then((root) => subtle.sign('HMAC', root, encoder.encode(LABEL)))
      .then((derived) => subtle.importKey('raw', derived, { name: 'HMAC', hash: 'SHA-256' }, false, ['sign']));
    return ok(new TenantTokenMinter(options, signingKey));
  }

  async mint(tenantId: string, options?: MintTenantTokenOptions): Promise<SdkResult<string>> {
    const scopes = [...new Set(options?.scopes ?? this.#defaultScopes)];
    if (!/^[0-9a-f]{32}$/.test(tenantId)) {
      return fail(createSdkError('invalid', 'invalid_request', 'tenantId must be a 32-character tenant id.'));
    }
    if (scopes.length === 0 || scopes.some((scope) => !ALLOWED.has(scope))) {
      return fail(createSdkError('invalid', 'invalid_request', 'Tenant tokens carry only db:read, db:write, db:admin and live:subscribe.'));
    }
    const lifetime = Math.ceil(options?.lifetimeSeconds ?? TENANT_TOKEN_DEFAULT_SECONDS);
    if (!Number.isFinite(lifetime) || lifetime < 1 || lifetime > TENANT_TOKEN_MAX_SECONDS) {
      return fail(createSdkError('invalid', 'invalid_request', `lifetimeSeconds must be between 1 and ${TENANT_TOKEN_MAX_SECONDS}.`));
    }
    const iat = Math.floor(this.#now() / 1000);
    const payload = JSON.stringify({ v: 1, k: this.keyId, p: this.projectId, t: tenantId, s: scopes.join(','), iat, exp: iat + lifetime });
    const encoder = new TextEncoder();
    const signed = TENANT_TOKEN_PREFIX + base64Url(encoder.encode(payload));
    try {
      const signature = await globalThis.crypto.subtle.sign('HMAC', await this.#signingKey, encoder.encode(signed));
      return ok(`${signed}.${base64Url(new Uint8Array(signature))}`);
    } catch (cause) {
      return fail(createSdkError('invalid', 'crypto_unavailable', 'Failed to sign the tenant token.', null, cause));
    }
  }
}

function base64Url(bytes: Uint8Array): string {
  let binary = '';
  for (const byte of bytes) {
    binary += String.fromCharCode(byte);
  }
  return btoa(binary).replaceAll('+', '-').replaceAll('/', '_').replace(/=+$/, '');
}
