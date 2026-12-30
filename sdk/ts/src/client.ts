import { AnalyticsClient } from './analytics.js';
import { AuthClient } from './auth.js';
import { BillingClient } from './billing.js';
import { DatabaseClient } from './database.js';
import { DatabasesClient } from './databases.js';
import type { ReadDiagnosticsOptions, ReadDiagnosticsSnapshot } from './diagnostics.js';
import { DiscoveryClient } from './discovery.js';
import { FilesClient } from './files.js';
import { FunctionsClient } from './functions.js';
import { tokenSource, Transport, type BookmarkStatus, type FetchLike, type TokenProvider, type TransportConfig } from './http.js';
import { UserPoolsClient } from './user-pools.js';
import { OAuthClientsClient } from './oauth.js';
import { ProjectsClient } from './projects.js';
import { closeQueueBatchers, setDefaultQueueAutoBatch } from './queue-batcher.js';
import { TenancyClient } from './tenancy.js';
import type { DatabaseInfo } from './types.js';
import type { ReadBatchingOptions } from './read-batch.js';
import type { ReadCacheOptions } from './read-cache.js';
import { WebhooksClient } from './webhooks.js';

export interface ClientOptions {
  readonly url: string;
  readonly filesUrl?: string | null | undefined;
  readonly regionUrls?: Readonly<Record<string, string>> | undefined;
  readonly token?: string | null | undefined;
  readonly apiKey?: string | null | undefined;
  readonly getToken?: TokenProvider | undefined;
  readonly fetch?: FetchLike;
  readonly headers?: HeadersInit;
  readonly credentials?: RequestCredentials;
  readonly timeoutMs?: number | null;
  readonly progressTimeoutMs?: number | null;
  readonly recoverTransactions?: boolean;
  readonly maxAttempts?: number;
  readonly bookmark?: string | null;
  readonly forwardBookmarks?: boolean;
  readonly bookmarkTtlMs?: number;
  readonly readBatching?: boolean | ReadBatchingOptions | undefined;
  readonly readCache?: boolean | ReadCacheOptions | undefined;
  readonly diagnostics?: ReadDiagnosticsOptions | undefined;
  readonly queueAutoBatch?: boolean | undefined;
}

export class TerraScaleClient {
  readonly auth: AuthClient;
  readonly projects: ProjectsClient;
  readonly oauthClients: OAuthClientsClient;
  readonly billing: BillingClient;
  readonly discovery: DiscoveryClient;
  readonly analytics: AnalyticsClient;
  readonly databases: DatabasesClient;
  readonly #transport: Transport;

  constructor(transport: Transport) {
    this.#transport = transport;
    this.auth = new AuthClient(transport);
    this.projects = new ProjectsClient(transport);
    this.oauthClients = new OAuthClientsClient(transport);
    this.billing = new BillingClient(transport);
    this.discovery = new DiscoveryClient(transport);
    this.analytics = new AnalyticsClient(transport);
    this.databases = new DatabasesClient(transport);
  }

  userPools(projectId: string): UserPoolsClient {
    return new UserPoolsClient(this.#transport, projectId);
  }

  get url(): string {
    return this.#transport.baseUrl;
  }

  get filesUrl(): string {
    return this.#transport.filesBaseUrl;
  }

  get token(): string | null {
    return this.#transport.token;
  }

  get bookmark(): string | null {
    return this.#transport.bookmark;
  }

  get lastBookmarkStatus(): BookmarkStatus | null {
    return this.#transport.bookmarkStatus;
  }

  getBookmark(): string | null {
    return this.#transport.bookmark;
  }

  setBookmark(bookmark: string | null): this {
    this.#transport.setBookmark(bookmark);
    return this;
  }

  db(database: string): DatabaseClient;
  db(projectId: string, database: string): DatabaseClient;
  db(projectOrDatabase: string, database?: string): DatabaseClient {
    return database === undefined
      ? new DatabaseClient(this.#transport, undefined, projectOrDatabase)
      : new DatabaseClient(this.#transport, projectOrDatabase, database);
  }

  dbFor(database: DatabaseInfo): DatabaseClient {
    return new DatabaseClient(this.#transport, database.projectId === '' ? undefined : database.projectId, database.name);
  }

  tenancy(projectId: string): TenancyClient {
    return new TenancyClient(this.#transport, projectId);
  }

  files(projectId?: string): FilesClient {
    return new FilesClient(this.#transport, projectId);
  }

  functions(projectId?: string): FunctionsClient {
    return new FunctionsClient(this.#transport, projectId);
  }

  webhooks(projectId?: string): WebhooksClient {
    return new WebhooksClient(this.#transport, projectId);
  }

  setToken(token: string | null): this {
    this.#transport.setToken(token);
    return this;
  }

  withToken(token: string | null): TerraScaleClient {
    return new TerraScaleClient(this.#transport.withToken(token));
  }

  withHeaders(headers: HeadersInit): TerraScaleClient {
    return new TerraScaleClient(this.#transport.withHeaders(headers));
  }

  getReadDiagnostics(): ReadDiagnosticsSnapshot {
    return this.#transport.getReadDiagnostics();
  }

  resetReadDiagnostics(): void {
    this.#transport.resetReadDiagnostics();
  }

  flushReadBatches(): void {
    this.#transport.flushReadBatches();
  }

  clearReadCache(): Promise<void> {
    return this.#transport.clearReadCache();
  }

  close(): Promise<void> {
    return closeQueueBatchers(this.#transport);
  }
}

export function createClient(options: ClientOptions): TerraScaleClient {
  const config: TransportConfig = {
    baseUrl: options.url,
    filesBaseUrl: options.filesUrl,
    regionUrls: options.regionUrls,
    fetch: options.fetch,
    headers: options.headers,
    credentials: options.credentials,
    timeoutMs: options.timeoutMs,
    progressTimeoutMs: options.progressTimeoutMs,
    recoverTransactions: options.recoverTransactions,
    maxAttempts: options.maxAttempts,
    forwardBookmarks: options.forwardBookmarks,
    bookmarkTtlMs: options.bookmarkTtlMs,
    readBatching: options.readBatching,
    readCache: options.readCache,
    diagnostics: options.diagnostics,
  };
  const source = tokenSource(options.getToken);
  const transport = new Transport(config, {
    token: options.token ?? null,
    apiKey: options.apiKey ?? null,
    bookmark: options.bookmark ?? null,
    ...(source === undefined ? {} : { source }),
  });
  if (options.queueAutoBatch === false) {
    setDefaultQueueAutoBatch(transport, false);
  }
  return new TerraScaleClient(transport);
}
