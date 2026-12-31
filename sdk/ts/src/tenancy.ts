import { DatabaseClient } from './database.js';
import { pathOf, type RequestOptions, type RequestPath, type Transport } from './http.js';
import { pageQuery, type PageOptions } from './pagination.js';
import { createSdkError, fail, ok, type SdkResult } from './result.js';
import type { DatabaseInfo } from './types.js';
import type {
  DatabaseDirectoryPage,
  EnsureTenantRequest,
  ProvisionedTenantDatabase,
  ProvisioningIssue,
  ProvisioningIssuePage,
  SchemaRolloutJob,
  SchemaRolloutJobAction,
  SchemaRolloutJobPage,
  SchemaRolloutJobRequest,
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
  readonly acrossTenants?: boolean;
  readonly template?: string | null;
  readonly version?: number | null;
  readonly state?: string | null;
  readonly onlyRevisions?: boolean;
}

export interface PersonalDatabaseOptions extends RequestOptions {
  readonly name?: string | null;
  readonly environment?: string | null;
  readonly service?: string | null;
}

export const MAX_RESOLVE_DATABASES = 32;

const ROLLOUT_JOB_ACTIONS: ReadonlySet<string> = new Set<SchemaRolloutJobAction>(['pause', 'resume', 'retry']);

function invalid<T>(message: string): Promise<SdkResult<T>> {
  return Promise.resolve(fail(createSdkError('invalid', 'validation_error', message)));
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
      idempotent: true,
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

  getPersonalDatabase(app: string, userId: string, options?: PersonalDatabaseOptions): Promise<SdkResult<DatabaseInfo>> {
    return this.#transport.json<DatabaseInfo>({
      method: 'GET',
      path: this.#path('apps', app, 'users', userId, 'database'),
      query: {
        name: text(options?.name) ?? 'main',
        environment: text(options?.environment) ?? 'production',
        service: text(options?.service) ?? 'app',
      },
      options,
    });
  }

  async personalDb(app: string, userId: string, options?: PersonalDatabaseOptions): Promise<SdkResult<DatabaseClient>> {
    const database = await this.getPersonalDatabase(app, userId, options);
    return database.ok ? ok(this.db(database.data)) : database;
  }

  listProvisioningIssues(options?: PageOptions): Promise<SdkResult<ProvisioningIssuePage>> {
    return this.#transport.json<ProvisioningIssuePage>({
      method: 'GET',
      path: this.#path('tenancy', 'issues'),
      query: pageQuery(options),
      options,
    });
  }

  retryProvisioning(issueId: string, options?: RequestOptions): Promise<SdkResult<ProvisioningIssue>> {
    return this.#transport.json<ProvisioningIssue>({
      method: 'POST',
      path: this.#path('tenancy', 'issues', issueId, 'retry'),
      json: {},
      options,
    });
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
    if (options?.acrossTenants === true && text(options.tenantId) !== undefined) {
      return invalid('acrossTenants cannot be combined with tenantId.');
    }
    return this.#transport.json<DatabaseDirectoryPage>({
      method: 'GET',
      path: this.#path('database-directory'),
      query: {
        ...pageQuery(options),
        search: text(options?.search),
        tenantId: text(options?.tenantId),
        environment: text(options?.environment),
        service: text(options?.service),
        acrossTenants: options?.acrossTenants === true ? 'true' : undefined,
        template: text(options?.template),
        version: options?.version === undefined || options.version === null ? undefined : String(options.version),
        state: text(options?.state),
        onlyRevisions: options?.onlyRevisions === true ? 'true' : undefined,
      },
      options,
    });
  }

  resolveDatabases(names: readonly string[], options?: RequestOptions): Promise<SdkResult<DatabaseDirectoryPage>> {
    if (names.length > MAX_RESOLVE_DATABASES) {
      return invalid(`resolveDatabases accepts at most ${MAX_RESOLVE_DATABASES} names; got ${names.length}.`);
    }
    return this.#transport.json<DatabaseDirectoryPage>({
      method: 'POST',
      idempotent: true,
      path: this.#path('database-directory', 'resolve'),
      json: { names: [...names] },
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

  createSchemaRolloutJob(input: SchemaRolloutJobRequest, options?: RequestOptions): Promise<SdkResult<SchemaRolloutJob>> {
    if (input.template === '') {
      return invalid('template is required.');
    }
    if (!Number.isInteger(input.version) || input.version < 1) {
      return invalid('version must be a positive integer.');
    }
    if (input.fromVersion !== undefined && input.fromVersion !== null && input.fromVersion > input.version) {
      return invalid(`fromVersion must not exceed version ${input.version}; downgrades are not supported.`);
    }
    return this.#transport.json<SchemaRolloutJob>({
      method: 'POST',
      path: this.#path('schema-rollout-jobs'),
      json: {
        template: input.template,
        version: input.version,
        ...(text(input.environment) === undefined ? {} : { environment: input.environment }),
        ...(text(input.service) === undefined ? {} : { service: input.service }),
        ...(text(input.name) === undefined ? {} : { name: input.name }),
        ...(input.fromVersion === undefined || input.fromVersion === null ? {} : { fromVersion: input.fromVersion }),
        preview: input.preview ?? true,
      },
      options,
    });
  }

  listSchemaRolloutJobs(options?: PageOptions): Promise<SdkResult<SchemaRolloutJobPage>> {
    return this.#transport.json<SchemaRolloutJobPage>({
      method: 'GET',
      path: this.#path('schema-rollout-jobs'),
      query: pageQuery(options),
      options,
    });
  }

  controlSchemaRolloutJob(jobId: string, action: SchemaRolloutJobAction, options?: RequestOptions): Promise<SdkResult<SchemaRolloutJob>> {
    if (!ROLLOUT_JOB_ACTIONS.has(action)) {
      return invalid('action must be pause, resume or retry.');
    }
    return this.#transport.json<SchemaRolloutJob>({
      method: 'POST',
      path: this.#path('schema-rollout-jobs', jobId, action),
      json: {},
      options,
    });
  }

  pauseSchemaRolloutJob(jobId: string, options?: RequestOptions): Promise<SdkResult<SchemaRolloutJob>> {
    return this.controlSchemaRolloutJob(jobId, 'pause', options);
  }

  resumeSchemaRolloutJob(jobId: string, options?: RequestOptions): Promise<SdkResult<SchemaRolloutJob>> {
    return this.controlSchemaRolloutJob(jobId, 'resume', options);
  }

  retrySchemaRolloutJob(jobId: string, options?: RequestOptions): Promise<SdkResult<SchemaRolloutJob>> {
    return this.controlSchemaRolloutJob(jobId, 'retry', options);
  }

  db(database: DatabaseInfo): DatabaseClient {
    return new DatabaseClient(this.#transport, database.projectId === '' ? this.projectId : database.projectId, database.name);
  }

  #path(...rest: readonly string[]): RequestPath {
    return pathOf('projects', this.projectId, ...rest);
  }
}
