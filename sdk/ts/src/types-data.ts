import type { DatabaseConsistency, FilterNode, JsonObject, StorageTier } from './types.js';
import type { TenantDatabaseBinding } from './types-tenancy.js';

export interface DatabaseDetails {
  readonly tenant?: TenantDatabaseBinding | null;
  readonly id: string;
  readonly projectId: string;
  readonly name: string;
  readonly createdAt: string;
  readonly collectionCount: number;
  readonly tier: StorageTier | (string & {});
  readonly hot: boolean;
  readonly localBytes: number;
  readonly lastSeq: number;
  readonly maxHlc: number;
  readonly restoreEpoch: number;
  readonly regions?: readonly string[];
  readonly consistency?: DatabaseConsistency;
}

export interface HydrateDatabaseResponse {
  readonly databaseKey: string;
  readonly databaseName: string;
  readonly tier: StorageTier | (string & {});
  readonly hydrated: boolean;
  readonly rawBytes: number;
}

export interface IndexInfo {
  readonly name: string;
  readonly fields: readonly string[];
  readonly unique: boolean;
  readonly implicit: boolean;
}

export interface BulkUpdateRequest {
  readonly where: FilterNode;
  readonly set: JsonObject;
}

export interface BulkDeleteRequest {
  readonly where: FilterNode;
}

export interface BulkWriteResponse {
  readonly matched: number;
  readonly affected: number;
  readonly ids: readonly string[];
}

export interface RotatedWebhookSecretResponse {
  readonly id: string;
  readonly secret: string;
  readonly secretPrefix: string;
  readonly previousSecretExpiresAt: string;
}

export interface ObjectMetadata {
  readonly key: string;
  readonly status: number;
  readonly notModified: boolean;
  readonly contentType: string | null;
  readonly contentLength: number | null;
  readonly etag: string | null;
  readonly lastModified: string | null;
  readonly sha256: string | null;
  readonly headers: Headers;
}

export type RealtimeDocumentEvent = 'insert' | 'update' | 'delete';
