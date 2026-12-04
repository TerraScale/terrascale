import { AuthClient } from './auth.js';
import { BillingClient } from './billing.js';
import { DatabaseClient } from './database.js';
import { DiscoveryClient } from './discovery.js';
import { FilesClient } from './files.js';
import { Transport, type FetchLike, type TransportConfig } from './http.js';
import { ProjectsClient } from './projects.js';

export interface ClientOptions {
  readonly url: string;
  readonly token?: string | null;
  readonly apiKey?: string | null;
  readonly fetch?: FetchLike;
  readonly headers?: HeadersInit;
  readonly credentials?: RequestCredentials;
  readonly timeoutMs?: number;
}

export class TerraScaleClient {
  readonly auth: AuthClient;
  readonly projects: ProjectsClient;
  readonly billing: BillingClient;
  readonly discovery: DiscoveryClient;
  readonly #transport: Transport;

  constructor(transport: Transport) {
    this.#transport = transport;
    this.auth = new AuthClient(transport);
    this.projects = new ProjectsClient(transport);
    this.billing = new BillingClient(transport);
    this.discovery = new DiscoveryClient(transport);
  }

  get url(): string {
    return this.#transport.baseUrl;
  }

  get token(): string | null {
    return this.#transport.token;
  }

  db(projectId: string, database: string): DatabaseClient {
    return new DatabaseClient(this.#transport, projectId, database);
  }

  files(projectId: string): FilesClient {
    return new FilesClient(this.#transport, projectId);
  }

  setToken(token: string | null): this {
    this.#transport.setToken(token);
    return this;
  }

  withToken(token: string | null): TerraScaleClient {
    return new TerraScaleClient(this.#transport.withToken(token));
  }
}

export function createClient(options: ClientOptions): TerraScaleClient {
  const config: TransportConfig = {
    baseUrl: options.url,
    fetch: options.fetch,
    headers: options.headers,
    credentials: options.credentials,
    timeoutMs: options.timeoutMs,
  };
  return new TerraScaleClient(
    new Transport(config, { token: options.token ?? null, apiKey: options.apiKey ?? null }),
  );
}
