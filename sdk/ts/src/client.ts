import { AnalyticsClient } from './analytics.js';
import { AuthClient } from './auth.js';
import { BillingClient } from './billing.js';
import type { AppsClient, StacksClient } from './compute.js';
import { DatabaseClient } from './database.js';
import { DatabasesClient } from './databases.js';
import { DiscoveryClient } from './discovery.js';
import { FilesClient } from './files.js';
import { tokenSource, Transport, type FetchLike, type TokenProvider, type TransportConfig } from './http.js';
import { OAuthClientsClient } from './oauth.js';
import { ProjectsClient } from './projects.js';
import type { ProjectEmailClient, QueueClient } from './queues.js';
import type { JsonValue } from './types.js';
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
  readonly maxAttempts?: number;
  readonly bookmark?: string | null;
  readonly forwardBookmarks?: boolean;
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

  apps(projectId: string): AppsClient {
    return this.projects.apps(projectId);
  }

  stacks(projectId: string): StacksClient {
    return this.projects.stacks(projectId);
  }

  queue<T = JsonValue>(projectId: string, name: string): QueueClient<T> {
    return this.projects.queue<T>(projectId, name);
  }

  email(projectId: string): ProjectEmailClient {
    return this.projects.email(projectId);
  }

  files(projectId?: string): FilesClient {
    return new FilesClient(this.#transport, projectId);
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
    maxAttempts: options.maxAttempts,
    forwardBookmarks: options.forwardBookmarks,
  };
  const source = tokenSource(options.getToken);
  return new TerraScaleClient(
    new Transport(config, {
      token: options.token ?? null,
      apiKey: options.apiKey ?? null,
      bookmark: options.bookmark ?? null,
      ...(source === undefined ? {} : { source }),
    }),
  );
}
