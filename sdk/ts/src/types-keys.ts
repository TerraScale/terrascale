export interface ApiKeyTenants {
  readonly mode: 'none' | 'all' | 'selected';
  readonly ids?: readonly string[];
  readonly types?: readonly string[];
  readonly externalIdPrefixes?: readonly string[];
  readonly derived?: boolean;
}

export interface UpdateApiKeyRequest {
  readonly scopes?: readonly string[];
  readonly tenants?: ApiKeyTenants;
  readonly projectDatabases?: boolean;
}

export interface KeyTenantReach {
  readonly tenantId: string;
  readonly tenantType: string;
  readonly via: 'key' | 'token';
  readonly firstAt: string;
  readonly lastAt: string;
}

export interface KeyTenantReachResponse {
  readonly keyId: string;
  readonly items: readonly KeyTenantReach[];
  readonly retentionDays: number;
}

export interface IssueTenantTokenRequest {
  readonly tenantId: string;
  readonly scopes?: readonly string[];
  readonly ttlSeconds?: number;
}

export interface TenantTokenResponse {
  readonly token: string;
  readonly tenantId: string;
  readonly scopes: readonly string[];
  readonly expiresAt: string;
}

export interface CurrentKeyInfo {
  readonly keyId: string;
  readonly projectId: string;
  readonly scopes: readonly string[];
  readonly tenantTokens: boolean;
}
