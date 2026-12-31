import type { CreateCollectionRequest, DatabaseConsistency, DatabaseInfo } from './types.js';

export interface TenantFieldDefinition {
  readonly name: string;
  readonly type: string;
  readonly required?: boolean;
}

export interface TenantDatabaseSpec {
  readonly name: string;
  readonly environment?: string;
  readonly service?: string;
  readonly template?: string | null;
  readonly version?: number | null;
  readonly regions?: readonly string[] | null;
  readonly consistency?: Exclude<DatabaseConsistency, 'strong'> | null;
}

export interface TenantTypeDefinition {
  readonly key: string;
  readonly label: string;
  readonly fields?: readonly TenantFieldDefinition[] | null;
  readonly databases?: readonly TenantDatabaseSpec[] | null;
}

export interface TenancySettings {
  readonly personalDatabases: boolean;
  readonly types: readonly TenantTypeDefinition[];
}

export interface EnsureTenantRequest {
  readonly type: string;
  readonly externalId: string;
  readonly displayName: string;
  readonly attributes?: Readonly<Record<string, string>> | null;
}

export interface TenantInfo {
  readonly id: string;
  readonly projectId: string;
  readonly type: string;
  readonly externalId: string;
  readonly displayName: string;
  readonly attributes: Readonly<Record<string, string>>;
  readonly createdAt: string;
  readonly databaseCount?: number | null;
}

export interface TenantListResponse {
  readonly items: readonly TenantInfo[];
  readonly nextCursor?: string | null;
}

export interface TenantDatabaseBinding {
  readonly tenantId: string;
  readonly name: string;
  readonly environment: string;
  readonly service: string;
  readonly template?: string | null;
  readonly version?: number | null;
  readonly state: string;
}

export type DatabaseStorageState = 'measured' | 'remote' | 'unavailable' | 'empty';

export interface DatabaseDirectoryEntry {
  readonly database: DatabaseInfo;
  readonly requests?: number | null;
  readonly errors?: number | null;
  readonly storageBytes?: number | null;
  readonly tier?: string | null;
  readonly tenantDisplayName?: string | null;
  readonly tenantType?: string | null;
  readonly storageState?: DatabaseStorageState | null;
  readonly serverErrors?: number | null;
  readonly revision?: string | null;
}

export interface DatabaseDirectoryPage {
  readonly items: readonly DatabaseDirectoryEntry[];
  readonly nextCursor?: string | null;
  readonly total?: number | null;
}

export interface SchemaTemplateRequest {
  readonly name: string;
  readonly version: number;
  readonly collections: readonly CreateCollectionRequest[];
}

export interface SchemaTemplateInfo {
  readonly name: string;
  readonly version: number;
  readonly collections: readonly CreateCollectionRequest[];
  readonly createdAt: string;
}

export interface SchemaTemplateList {
  readonly items: readonly SchemaTemplateInfo[];
  readonly nextCursor?: string | null;
}

export interface SchemaRolloutRequest {
  readonly template: string;
  readonly version: number;
  readonly databases: readonly string[];
  readonly preview?: boolean;
}

export interface SchemaRolloutItem {
  readonly database: string;
  readonly state: string;
  readonly changes: readonly string[];
  readonly error?: string | null;
}

export interface SchemaRolloutResult {
  readonly items: readonly SchemaRolloutItem[];
}

export interface ProvisionedTenantDatabase {
  readonly tenant: TenantInfo;
  readonly database: DatabaseInfo;
}

export interface ProvisioningIssue {
  readonly id: string;
  readonly tenantId: string;
  readonly displayName: string;
  readonly state: string;
  readonly reason: string;
  readonly attempts: number;
  readonly nextAttemptAt: string;
}

export interface ProvisioningIssuePage {
  readonly items: readonly ProvisioningIssue[];
  readonly nextCursor?: string | null;
}

export interface SchemaRolloutJobRequest {
  readonly template: string;
  readonly version: number;
  readonly environment?: string | null;
  readonly service?: string | null;
  readonly name?: string | null;
  readonly fromVersion?: number | null;
  readonly preview?: boolean;
}

export type SchemaRolloutJobState = 'queued' | 'running' | 'paused' | 'completed' | 'failed';

export type SchemaRolloutJobAction = 'pause' | 'resume' | 'retry';

export interface SchemaRolloutJob {
  readonly id: string;
  readonly selector: SchemaRolloutJobRequest;
  readonly state: SchemaRolloutJobState;
  readonly processed: number;
  readonly applied: number;
  readonly pending: number;
  readonly blocked: number;
  readonly failed: number;
  readonly createdAt: string;
  readonly message?: string | null;
}

export interface SchemaRolloutJobPage {
  readonly items: readonly SchemaRolloutJob[];
  readonly nextCursor?: string | null;
}
