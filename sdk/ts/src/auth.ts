import type { RequestOptions, Transport } from './http.js';
import type { SdkResult } from './result.js';
import type { AuthResponse, LoginRequest, LogoutResponse, RegisterRequest, UserInfo } from './types.js';

export interface SessionOptions extends RequestOptions {
  readonly persistToken?: boolean;
}

export class AuthClient {
  readonly #transport: Transport;

  constructor(transport: Transport) {
    this.#transport = transport;
  }

  async register(input: RegisterRequest, options?: SessionOptions): Promise<SdkResult<AuthResponse>> {
    const result = await this.#transport.json<AuthResponse>({
      method: 'POST',
      path: '/auth/register',
      json: { email: input.email, password: input.password, name: input.name },
      options,
    });
    if (result.ok && options?.persistToken !== false) {
      this.#transport.setToken(result.data.token);
    }
    return result;
  }

  async login(input: LoginRequest, options?: SessionOptions): Promise<SdkResult<AuthResponse>> {
    const result = await this.#transport.json<AuthResponse>({
      method: 'POST',
      path: '/auth/login',
      json: { email: input.email, password: input.password },
      options,
    });
    if (result.ok && options?.persistToken !== false) {
      this.#transport.setToken(result.data.token);
    }
    return result;
  }

  async logout(options?: SessionOptions): Promise<SdkResult<LogoutResponse>> {
    const result = await this.#transport.json<LogoutResponse>({ method: 'POST', path: '/auth/logout', options });
    if (result.ok && options?.persistToken !== false) {
      this.#transport.setToken(null);
    }
    return result;
  }

  me(options?: RequestOptions): Promise<SdkResult<UserInfo>> {
    return this.#transport.json<UserInfo>({ method: 'GET', path: '/auth/me', options });
  }
}
