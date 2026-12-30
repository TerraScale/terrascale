import { DatabaseClient } from './database.js';
import { FilesClient } from './files.js';
import { pathOf, unwrapItems, type RequestOptions, type Transport } from './http.js';
import { pageQuery, unwrapPage, type PageOptions } from './pagination.js';
import {
  acceptInvite,
  inviteMember,
  listAuditLogs,
  listMembers,
  previewInvite,
  previewRemoveMember,
  removeMember,
  revokeInvite,
  updateMemberRole,
  type AcceptedProjectInviteResponse,
  type AssignableProjectRole,
  type AuditLogEntry,
  type CreatedProjectInviteResponse,
  type ListAuditLogsOptions,
  type ProjectInvitePreview,
  type ProjectMemberRoleResponse,
  type ProjectMembersResponse,
  type RemovedMemberResponse,
  type RemoveMemberOptions,
} from './projects-team.js';
import { ProjectTransfersClient } from './project-transfers.js';
import { intInRange, invalid } from './queue-payload.js';
import { subscribeTo, type CollectionSubscription, type SubscribeOptions } from './realtime.js';
import { TenancyClient } from './tenancy.js';
import { WebhooksClient } from './webhooks.js';
import { fail, type SdkResult } from './result.js';
import type { ApiKeyInfo, CreatedApiKeyResponse, DatabaseConsistency, DatabaseInfo, DeletedResponse, ProjectInfo } from './types.js';
import type { ProjectQueueMetricsResponse, ProjectQueueSort, ProjectQueuesResponse, QueueMetricsRange } from './types-queues.js';
import type {
  ApiKeyTenants,
  CurrentKeyInfo,
  IssueTenantTokenRequest,
  KeyTenantReachResponse,
  TenantTokenResponse,
  UpdateApiKeyRequest,
} from './types-keys.js';
import type { ApiKeyScope, Page, UpdateProjectRequest } from './types-account.js';
import type { DatabaseDetails } from './types-data.js';

export interface CreateApiKeyOptions extends RequestOptions {
  readonly scopes?: readonly ApiKeyScope[];
  readonly expiresAt?: string | Date;
  readonly tenants?: ApiKeyTenants;
  readonly projectDatabases?: boolean;
}

export interface CreateDatabaseOptions extends RequestOptions {
  readonly regions?: readonly string[];
  readonly consistency?: DatabaseConsistency;
}

export function createDatabaseBody(name: string, options?: CreateDatabaseOptions): Record<string, unknown> {
  return {
    name,
    ...(options?.regions === undefined ? {} : { regions: [...options.regions] }),
    ...(options?.consistency === undefined ? {} : { consistency: options.consistency }),
  };
}

export type ProjectSubscribeOptions = Omit<SubscribeOptions, 'afterSeq' | 'lastEventId'>;

export interface ProjectQueuesOptions extends RequestOptions {
  readonly limit?: number;
  readonly cursor?: string;
  readonly database?: string;
  readonly search?: string;
  readonly sort?: ProjectQueueSort;
}

export interface ProjectQueueMetricsOptions extends RequestOptions {
  readonly range?: QueueMetricsRange;
  readonly database?: string;
}

const PROJECT_QUEUE_SORTS = new Set<string>(['problems', 'depth', 'throughput', 'failures', 'name']);
const QUEUE_METRIC_RANGES = new Set<string>(['1h', '24h', '7d', '30d']);

export class ProjectsClient {
  readonly #transport: Transport;
  readonly transfers: ProjectTransfersClient;

  constructor(transport: Transport) {
    this.#transport = transport;
    this.transfers = new ProjectTransfersClient(transport);
  }

  list(options?: PageOptions): Promise<SdkResult<ProjectInfo[]>> {
    return this.#transport
      .json<unknown>({ method: 'GET', path: '/projects', query: pageQuery(options), options })
      .then((result) => unwrapItems<ProjectInfo>(result));
  }

  listPage(options?: PageOptions): Promise<SdkResult<Page<ProjectInfo>>> {
    return this.#transport
      .json<unknown>({ method: 'GET', path: '/projects', query: pageQuery(options), options })
      .then((result) => unwrapPage<ProjectInfo>(result));
  }

  get(projectId: string, options?: RequestOptions): Promise<SdkResult<ProjectInfo>> {
    return this.#transport.json<ProjectInfo>({ method: 'GET', path: pathOf('projects', projectId), options });
  }

  create(name: string, options?: RequestOptions): Promise<SdkResult<ProjectInfo>> {
    return this.#transport.json<ProjectInfo>({ method: 'POST', path: '/projects', json: { name }, options });
  }

  update(projectId: string, input: UpdateProjectRequest, options?: RequestOptions): Promise<SdkResult<ProjectInfo>> {
    return this.#transport.json<ProjectInfo>({
      method: 'PATCH',
      path: pathOf('projects', projectId),
      json: { name: input.name },
      options,
    });
  }

  delete(projectId: string, options?: RequestOptions): Promise<SdkResult<DeletedResponse>> {
    return this.#transport.json<DeletedResponse>({ method: 'DELETE', idempotent: true, path: pathOf('projects', projectId), options });
  }

  subscribe<T = Record<string, unknown>>(projectId: string, options: ProjectSubscribeOptions = {}): CollectionSubscription<T> {
    return subscribeTo<T>(this.#transport, pathOf('projects', projectId, 'events'), options, false);
  }

  listKeys(projectId: string, options?: PageOptions): Promise<SdkResult<ApiKeyInfo[]>> {
    return this.#transport
      .json<unknown>({ method: 'GET', path: pathOf('projects', projectId, 'keys'), query: pageQuery(options), options })
      .then((result) => unwrapItems<ApiKeyInfo>(result));
  }

  listKeysPage(projectId: string, options?: PageOptions): Promise<SdkResult<Page<ApiKeyInfo>>> {
    return this.#transport
      .json<unknown>({ method: 'GET', path: pathOf('projects', projectId, 'keys'), query: pageQuery(options), options })
      .then((result) => unwrapPage<ApiKeyInfo>(result));
  }

  createKey(projectId: string, name: string, options?: CreateApiKeyOptions): Promise<SdkResult<CreatedApiKeyResponse>> {
    const expiresAt = options?.expiresAt;
    return this.#transport.json<CreatedApiKeyResponse>({
      method: 'POST',
      path: pathOf('projects', projectId, 'keys'),
      json: {
        name,
        ...(options?.scopes === undefined ? {} : { scopes: [...options.scopes] }),
        ...(expiresAt === undefined ? {} : { expiresAt: expiresAt instanceof Date ? expiresAt.toISOString() : expiresAt }),
        ...(options?.tenants === undefined ? {} : { tenants: options.tenants }),
        ...(options?.projectDatabases === undefined ? {} : { projectDatabases: options.projectDatabases }),
      },
      options,
    });
  }

  updateKey(projectId: string, keyId: string, input: UpdateApiKeyRequest, options?: RequestOptions): Promise<SdkResult<ApiKeyInfo>> {
    return this.#transport.json<ApiKeyInfo>({
      method: 'PATCH',
      path: pathOf('projects', projectId, 'keys', keyId),
      json: input,
      options,
    });
  }

  listKeyTenants(projectId: string, keyId: string, options?: RequestOptions): Promise<SdkResult<KeyTenantReachResponse>> {
    return this.#transport.json<KeyTenantReachResponse>({
      method: 'GET',
      path: pathOf('projects', projectId, 'keys', keyId, 'tenants'),
      options,
    });
  }

  issueTenantToken(projectId: string, input: IssueTenantTokenRequest, options?: RequestOptions): Promise<SdkResult<TenantTokenResponse>> {
    return this.#transport.json<TenantTokenResponse>({
      method: 'POST',
      path: pathOf('projects', projectId, 'tenant-tokens'),
      json: input,
      options,
    });
  }

  currentKey(options?: RequestOptions): Promise<SdkResult<CurrentKeyInfo>> {
    return this.#transport.json<CurrentKeyInfo>({ method: 'GET', path: '/auth/key', options });
  }

  rotateKey(projectId: string, keyId: string, options?: RequestOptions): Promise<SdkResult<CreatedApiKeyResponse>> {
    return this.#transport.json<CreatedApiKeyResponse>({
      method: 'POST',
      path: pathOf('projects', projectId, 'keys', keyId, 'rotate'),
      options,
    });
  }

  deleteKey(projectId: string, keyId: string, options?: RequestOptions): Promise<SdkResult<DeletedResponse>> {
    return this.#transport.json<DeletedResponse>({
      method: 'DELETE', idempotent: true,
      path: pathOf('projects', projectId, 'keys', keyId),
      options,
    });
  }

  revokeKey(projectId: string, keyId: string, options?: RequestOptions): Promise<SdkResult<DeletedResponse>> {
    return this.deleteKey(projectId, keyId, options);
  }

  listDatabases(projectId: string, options?: PageOptions): Promise<SdkResult<DatabaseInfo[]>> {
    return this.#transport
      .json<unknown>({ method: 'GET', path: pathOf('projects', projectId, 'databases'), query: pageQuery(options), options })
      .then((result) => unwrapItems<DatabaseInfo>(result));
  }

  listDatabasesPage(projectId: string, options?: PageOptions): Promise<SdkResult<Page<DatabaseInfo>>> {
    return this.#transport
      .json<unknown>({ method: 'GET', path: pathOf('projects', projectId, 'databases'), query: pageQuery(options), options })
      .then((result) => unwrapPage<DatabaseInfo>(result));
  }

  getDatabase(projectId: string, database: string, options?: RequestOptions): Promise<SdkResult<DatabaseDetails>> {
    return this.#transport.json<DatabaseDetails>({
      method: 'GET',
      path: pathOf('projects', projectId, 'databases', database),
      options,
    });
  }

  createDatabase(projectId: string, name: string, options?: CreateDatabaseOptions): Promise<SdkResult<DatabaseInfo>> {
    return this.#transport.json<DatabaseInfo>({
      method: 'POST',
      path: pathOf('projects', projectId, 'databases'),
      json: createDatabaseBody(name, options),
      options,
    });
  }

  setDatabaseConsistency(projectId: string, database: string, consistency: DatabaseConsistency, options?: RequestOptions): Promise<SdkResult<DatabaseInfo>> {
    return this.#transport.json<DatabaseInfo>({
      method: 'PATCH', idempotent: true,
      path: pathOf('projects', projectId, 'databases', database),
      json: { consistency },
      options,
    });
  }

  deleteDatabase(projectId: string, database: string, options?: RequestOptions): Promise<SdkResult<DeletedResponse>> {
    return this.#transport.json<DeletedResponse>({
      method: 'DELETE', idempotent: true,
      path: pathOf('projects', projectId, 'databases', database),
      options,
    });
  }

  listMembers(projectId: string, options?: RequestOptions): Promise<SdkResult<ProjectMembersResponse>> {
    return listMembers(this.#transport, projectId, options);
  }

  inviteMember(projectId: string, email: string, role: AssignableProjectRole, options?: RequestOptions): Promise<SdkResult<CreatedProjectInviteResponse>> {
    return inviteMember(this.#transport, projectId, email, role, options);
  }

  acceptInvite(token: string, options?: RequestOptions): Promise<SdkResult<AcceptedProjectInviteResponse>> {
    return acceptInvite(this.#transport, token, options);
  }

  previewInvite(token: string, options?: RequestOptions): Promise<SdkResult<ProjectInvitePreview>> {
    return previewInvite(this.#transport, token, options);
  }

  previewRemoveMember(projectId: string, userId: string, options?: RequestOptions): Promise<SdkResult<RemovedMemberResponse>> {
    return previewRemoveMember(this.#transport, projectId, userId, options);
  }

  updateMemberRole(projectId: string, userId: string, role: AssignableProjectRole, options?: RequestOptions): Promise<SdkResult<ProjectMemberRoleResponse>> {
    return updateMemberRole(this.#transport, projectId, userId, role, options);
  }

  removeMember(projectId: string, userId: string, options?: RemoveMemberOptions): Promise<SdkResult<RemovedMemberResponse>> {
    return removeMember(this.#transport, projectId, userId, options);
  }

  revokeInvite(projectId: string, inviteId: string, options?: RequestOptions): Promise<SdkResult<DeletedResponse>> {
    return revokeInvite(this.#transport, projectId, inviteId, options);
  }

  listAuditLogs(projectId: string, options?: ListAuditLogsOptions): Promise<SdkResult<Page<AuditLogEntry>>> {
    return listAuditLogs(this.#transport, projectId, options);
  }

  listQueues(projectId: string, options?: ProjectQueuesOptions): Promise<SdkResult<ProjectQueuesResponse>> {
    const problem = intInRange('limit', options?.limit, 1, 100);
    if (problem !== null) {
      return Promise.resolve(fail(problem));
    }
    if (options?.sort !== undefined && !PROJECT_QUEUE_SORTS.has(options.sort)) {
      return Promise.resolve(fail(invalid('sort must be one of problems, depth, throughput, failures or name.')));
    }
    return this.#transport.json<ProjectQueuesResponse>({
      method: 'GET',
      path: pathOf('projects', projectId, 'queues'),
      query: {
        ...(options?.limit === undefined ? {} : { limit: String(options.limit) }),
        ...(options?.cursor === undefined || options.cursor === '' ? {} : { cursor: options.cursor }),
        ...(options?.database === undefined || options.database === '' ? {} : { database: options.database }),
        ...(options?.search === undefined || options.search === '' ? {} : { search: options.search }),
        ...(options?.sort === undefined ? {} : { sort: options.sort }),
      },
      options,
    });
  }

  queueMetrics(projectId: string, options?: ProjectQueueMetricsOptions): Promise<SdkResult<ProjectQueueMetricsResponse>> {
    if (options?.range !== undefined && !QUEUE_METRIC_RANGES.has(options.range)) {
      return Promise.resolve(fail(invalid('range must be one of 1h, 24h, 7d or 30d.')));
    }
    return this.#transport.json<ProjectQueueMetricsResponse>({
      method: 'GET',
      path: pathOf('projects', projectId, 'queue-metrics'),
      query: {
        ...(options?.range === undefined ? {} : { range: options.range }),
        ...(options?.database === undefined || options.database === '' ? {} : { database: options.database }),
      },
      options,
    });
  }

  db(projectId: string, database: string): DatabaseClient {
    return new DatabaseClient(this.#transport, projectId, database);
  }

  tenancy(projectId: string): TenancyClient {
    return new TenancyClient(this.#transport, projectId);
  }

  files(projectId: string): FilesClient {
    return new FilesClient(this.#transport, projectId);
  }

  webhooks(projectId: string): WebhooksClient {
    return new WebhooksClient(this.#transport, projectId);
  }
}
