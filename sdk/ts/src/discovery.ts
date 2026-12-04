import type { RequestOptions, Transport } from './http.js';
import type { SdkResult } from './result.js';
import type { DiscoveryResponse, HealthResponse, JsonWebKeySet, OpenIdConfiguration, RegionPeer } from './types.js';

export class DiscoveryClient {
  readonly #transport: Transport;

  constructor(transport: Transport) {
    this.#transport = transport;
  }

  health(options?: RequestOptions): Promise<SdkResult<HealthResponse>> {
    return this.#transport.json<HealthResponse>({ method: 'GET', path: '/health', options });
  }

  ready(options?: RequestOptions): Promise<SdkResult<HealthResponse>> {
    return this.#transport.json<HealthResponse>({ method: 'GET', path: '/ready', options });
  }

  discovery(options?: RequestOptions): Promise<SdkResult<DiscoveryResponse>> {
    return this.#transport.json<DiscoveryResponse>({ method: 'GET', path: '/discovery', options });
  }

  regions(options?: RequestOptions): Promise<SdkResult<RegionPeer[]>> {
    return this.#transport.json<RegionPeer[]>({ method: 'GET', path: '/regions', options });
  }

  openIdConfiguration(options?: RequestOptions): Promise<SdkResult<OpenIdConfiguration>> {
    return this.#transport.json<OpenIdConfiguration>({ method: 'GET', path: '/.well-known/openid-configuration', options });
  }

  jwks(options?: RequestOptions): Promise<SdkResult<JsonWebKeySet>> {
    return this.#transport.json<JsonWebKeySet>({ method: 'GET', path: '/.well-known/jwks.json', options });
  }
}
