import { DatabaseClient } from './database.js';
import { pathOf, type RequestOptions, type RequestPath, type Transport } from './http.js';
import { pageQuery, type PageOptions } from './pagination.js';
import { ok, type SdkResult } from './result.js';
import type { DatabaseInfo } from './types.js';
import type {
  DatabaseDirectoryPage,
  EnsureTenantRequest,
  ProvisionedTenantDatabase,
  SchemaRolloutRequest,
  SchemaRolloutResult,
  SchemaTemplateInfo,
  SchemaTemplateList,
  SchemaTemplateRequest,
  TenancySettings,
  TenantDatabaseSpec,
  TenantInfo,
  TenantListResponse,
} from './types-tenancy.js';

export interface ListTenantsOptions extends RequestOptions {
  readonly search?: string | null;
  readonly type?: string | null;
  readonly limit?: number;
  readonly cursor?: string | null;
}

export interface DatabaseDirectoryOptions extends RequestOptions {
  readonly search?: string | null;
  readonly tenantId?: string | null;
  readonly environment?: string | null;
  readonly service?: string | null;
  readonly limit?: number;
  readonly cursor?: string | null;
}

function text(value: string | null | undefined): string | undefined {
  return value === undefined || value === null || value === '' ? undefined : value;
}

function tenantBody(input: EnsureTenantRequest): Record<string, unknown> {
  return {
    type: input.type,
    externalId: input.externalId,
    displayName: input.displayName,
    ...(input.attributes === undefined || input.attributes === null ? {} : { attributes: { ...input.attributes } }),
  };
}

function databaseBody(spec: TenantDatabaseSpec): Record<string, unknown> {
  return {
    name: spec.name,
    ...(spec.environment === undefined ? {} : { environment: spec.environment }),
    ...(spec.service === undefined ? {} : { service: spec.service }),
    ...(spec.template === undefined || spec.template === null ? {} : { template: spec.template }),
    ...(spec.version === undefined || spec.version === null ? {} : { version: spec.version }),
    ...(spec.regions === undefined || spec.regions === null ? {} : { regions: [...spec.regions] }),
  };
}

export class TenancyClient {
  readonly projectId: string;
  readonly #transport: Transport;

  constructor(transport: Transport, projectId: string) {
    this.#transport = transport;
    this.projectId = projectId;
  }

  settings(options?: RequestOptions): Promise<SdkResult<TenancySettings>> {
    return this.#transport.json<TenancySettings>({ method: 'GET', path: this.#path('tenancy'), options });
  }

  updateSettings(settings: TenancySettings, options?: RequestOptions): Promise<SdkResult<TenancySettings>> {
    return this.#transport.json<TenancySettings>({
      method: 'PUT',
      path: this.#path('tenancy'),
      json: { personalDatabases: settings.personalDatabases, types: [...settings.types] },
      options,
    });
  }

  listTenants(options?: ListTenantsOptions): Promise<SdkResult<TenantListResponse>> {
    return this.#transport.json<TenantListResponse>({
      method: 'GET',
      path: this.#path('tenants'),
      query: { ...pageQuery(options), search: text(options?.search), type: text(options?.type) },
      options,
    });
  }

  ensureTenant(input: EnsureTenantRequest, options?: RequestOptions): Promise<SdkResult<TenantInfo>> {
    return this.#transport.json<TenantInfo>({
      method: 'POST',
      idempotent: true,
      path: this.#path('tenants'),
      json: tenantBody(input),
      options,
    });
  }

  getPersonalTenant(app: string, userId: string, options?: RequestOptions): Promise<SdkResult<TenantInfo>> {
    return this.#transport.json<TenantInfo>({ method: 'GET', path: this.#path('apps', app, 'users', userId, 'tenant'), options });
  }

  getTenant(tenantId: string, options?: RequestOptions): Promise<SdkResult<TenantInfo>> {
    return this.#transport.json<TenantInfo>({ method: 'GET', path: this.#path('tenants', tenantId), options });
  }

  ensureTenantDatabase(tenantId: string, spec: TenantDatabaseSpec, options?: RequestOptions): Promise<SdkResult<DatabaseInfo>> {
    return this.#transport.json<DatabaseInfo>({
      method: 'POST',
      idempotent: true,
      path: this.#path('tenants', tenantId, 'databases'),
      json: databaseBody(spec),
      options,
    });
  }

  async provisionTenantDatabase(
    tenant: EnsureTenantRequest,
    spec: TenantDatabaseSpec,
    options?: RequestOptions,
  ): Promise<SdkResult<ProvisionedTenantDatabase>> {
    const ensured = await this.ensureTenant(tenant, options);
    if (!ensured.ok) {
      return ensured;
    }
    const database = await this.ensureTenantDatabase(ensured.data.id, spec, options);
    return database.ok ? ok({ tenant: ensured.data, database: database.data }) : database;
  }

  databaseDirectory(options?: DatabaseDirectoryOptions): Promise<SdkResult<DatabaseDirectoryPage>> {
    return this.#transport.json<DatabaseDirectoryPage>({
      method: 'GET',
      path: this.#path('database-directory'),
      query: {
        ...pageQuery(options),
        search: text(options?.search),
        tenantId: text(options?.tenantId),
        environment: text(options?.environment),
        service: text(options?.service),
      },
      options,
    });
  }

  listSchemaTemplates(options?: PageOptions): Promise<SdkResult<SchemaTemplateList>> {
    return this.#transport.json<SchemaTemplateList>({
      method: 'GET',
      path: this.#path('schema-templates'),
      query: pageQuery(options),
      options,
    });
  }

  getSchemaTemplate(template: string, version: number, options?: RequestOptions): Promise<SdkResult<SchemaTemplateInfo>> {
    return this.#transport.json<SchemaTemplateInfo>({ method: 'GET', path: this.#path('schema-templates', template, String(version)), options });
  }

  createSchemaTemplate(input: SchemaTemplateRequest, options?: RequestOptions): Promise<SdkResult<SchemaTemplateInfo>> {
    return this.#transport.json<SchemaTemplateInfo>({
      method: 'POST',
      path: this.#path('schema-templates'),
      json: { name: input.name, version: input.version, collections: [...input.collections] },
      options,
    });
  }

  rolloutSchema(input: SchemaRolloutRequest, options?: RequestOptions): Promise<SdkResult<SchemaRolloutResult>> {
    return this.#transport.json<SchemaRolloutResult>({
      method: 'POST',
      path: this.#path('schema-rollouts'),
      json: {
        template: input.template,
        version: input.version,
        databases: [...input.databases],
        ...(input.preview === undefined ? {} : { preview: input.preview }),
      },
      options,
    });
  }

  previewSchemaRollout(template: string, version: number, databases: readonly string[], options?: RequestOptions): Promise<SdkResult<SchemaRolloutResult>> {
    return this.rolloutSchema({ template, version, databases, preview: true }, options);
  }

  applySchemaRollout(template: string, version: number, databases: readonly string[], options?: RequestOptions): Promise<SdkResult<SchemaRolloutResult>> {
    return this.rolloutSchema({ template, version, databases, preview: false }, options);
  }

  db(database: DatabaseInfo): DatabaseClient {
    return new DatabaseClient(this.#transport, database.projectId === '' ? this.projectId : database.projectId, database.name);
  }

  #path(...rest: readonly string[]): RequestPath {
    return pathOf('projects', this.projectId, ...rest);
  }
}
