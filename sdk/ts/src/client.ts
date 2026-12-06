import { AnalyticsClient } from './analytics.js';
import { AuthClient } from './auth.js';
import { BillingClient } from './billing.js';
import { DatabaseClient } from './database.js';
import { DatabasesClient } from './databases.js';
import { DiscoveryClient } from './discovery.js';
import { FilesClient } from './files.js';
import { Transport, type FetchLike, type TransportConfig } from './http.js';
import { OAuthClientsClient } from './oauth.js';
import { ProjectsClient } from './projects.js';
import { WebhooksClient } from './webhooks.js';

export interface ClientOptions {
  readonly url: string;
  readonly token?: string | null | undefined;
  readonly apiKey?: string | null | undefined;
  readonly fetch?: FetchLike;
  readonly headers?: HeadersInit;
  readonly credentials?: RequestCredentials;
  readonly timeoutMs?: number | null;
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
    fetch: options.fetch,
    headers: options.headers,
    credentials: options.credentials,
    timeoutMs: options.timeoutMs,
    forwardBookmarks: options.forwardBookmarks,
  };
  return new TerraScaleClient(
    new Transport(config, { token: options.token ?? null, apiKey: options.apiKey ?? null, bookmark: options.bookmark ?? null }),
  );
}
