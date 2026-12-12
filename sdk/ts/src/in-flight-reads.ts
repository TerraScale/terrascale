import type { SdkResult } from './result.js';

export class InFlightReads {
  readonly #pending = new Map<string, Promise<SdkResult<unknown>>>();

  clear(): void {
    this.#pending.clear();
  }

  async join<T>(
    revision: number,
    url: string,
    send: () => Promise<SdkResult<T>>,
    onCoalesced?: () => void,
  ): Promise<SdkResult<T>> {
    const key = `${revision}:${url}`;
    const current = this.#pending.get(key);
    if (current) {
      onCoalesced?.();
      const result = await current;
      return result.ok ? { ok: true, data: structuredClone(result.data) as T } : result;
    }
    const request = send();
    this.#pending.set(key, request);
    try {
      return await request;
    } finally {
      if (this.#pending.get(key) === request) {
        this.#pending.delete(key);
      }
    }
  }
}
