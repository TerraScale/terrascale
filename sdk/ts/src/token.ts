import { describe } from './http-errors.js';
import { createSdkError, fail, ok, type SdkResult } from './result.js';

export interface TokenRequest {
  readonly refresh: boolean;
}

export type TokenProvider = (request: TokenRequest) => string | null | undefined | Promise<string | null | undefined>;

export class TokenSource {
  readonly #provider: TokenProvider;
  #current: Promise<SdkResult<string | null>> | null = null;
  #refreshing: Promise<SdkResult<string | null>> | null = null;
  #last: string | null = null;

  constructor(provider: TokenProvider) {
    this.#provider = provider;
  }

  get last(): string | null {
    return this.#last;
  }

  get(): Promise<SdkResult<string | null>> {
    if (this.#refreshing !== null) {
      return this.#refreshing;
    }
    if (this.#current === null) {
      const pending = this.#call(false);
      this.#current = pending;
      void pending.then(() => {
        if (this.#current === pending) {
          this.#current = null;
        }
      });
    }
    return this.#current;
  }

  refresh(): Promise<SdkResult<string | null>> {
    if (this.#refreshing === null) {
      const pending = this.#call(true);
      this.#refreshing = pending;
      void pending.then(() => {
        if (this.#refreshing === pending) {
          this.#refreshing = null;
        }
      });
    }
    return this.#refreshing;
  }

  async #call(refresh: boolean): Promise<SdkResult<string | null>> {
    try {
      const token = await this.#provider({ refresh });
      const value = token === undefined || token === null || token === '' ? null : token;
      this.#last = value;
      return ok(value);
    } catch (cause) {
      return fail(createSdkError('network', 'token_unavailable', `The token provider failed: ${describe(cause)}`, null, cause));
    }
  }
}
