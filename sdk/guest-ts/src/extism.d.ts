interface ExtismMemoryObject {
  readonly offset: number;
  readonly length: number;
  readBytes(): ArrayBuffer;
  readString(): string;
  free(): void;
}

interface ExtismHost {
  inputBytes(): ArrayBuffer;
  inputString(): string;
  outputBytes(data: ArrayBuffer): void;
  outputString(data: string): void;
  getFunctions(): Record<string, ((offset: number) => number) | undefined>;
}

interface ExtismMemory {
  fromBuffer(data: ArrayBuffer): ExtismMemoryObject;
  fromString(data: string): ExtismMemoryObject;
  find(offset: number): ExtismMemoryObject | null;
}

declare global {
  const Host: ExtismHost;
  const Memory: ExtismMemory;

  class TextEncoder {
    encode(input?: string): Uint8Array;
  }

  class TextDecoder {
    constructor(label?: string, options?: { fatal?: boolean; ignoreBOM?: boolean });
    decode(input?: Uint8Array | ArrayBuffer): string;
  }

  class URL {
    constructor(url: string, base?: string | URL);
    href: string;
    protocol: string;
    host: string;
    hostname: string;
    port: string;
    pathname: string;
    search: string;
    hash: string;
    readonly searchParams: URLSearchParams;
    toString(): string;
  }

  class URLSearchParams {
    constructor(init?: string | readonly (readonly [string, string])[] | Record<string, string>);
    get(name: string): string | null;
    getAll(name: string): string[];
    has(name: string): boolean;
    set(name: string, value: string): void;
    append(name: string, value: string): void;
    delete(name: string): void;
    entries(): IterableIterator<[string, string]>;
    toString(): string;
  }

  interface CryptoGlobal {
    randomUUID(): string;
    getRandomValues<T extends Uint8Array>(array: T): T;
    readonly subtle: {
      digest(algorithm: string, data: Uint8Array | ArrayBuffer | string): Promise<ArrayBuffer>;
    };
  }

  const crypto: CryptoGlobal;

  function atob(data: string): string;
  function btoa(data: string): string;
  function queueMicrotask(callback: () => void): void;
  function structuredClone<T>(value: T): T;

  interface ConsoleGlobal {
    debug(...args: unknown[]): void;
    log(...args: unknown[]): void;
    info(...args: unknown[]): void;
    warn(...args: unknown[]): void;
    error(...args: unknown[]): void;
  }

  const console: ConsoleGlobal;

  interface HeadersLike {
    get(name: string): string | null;
    entries(): IterableIterator<[string, string]>;
  }

  interface RequestInitLike {
    readonly method?: string;
    readonly headers?: HeadersLike | readonly (readonly [string, string])[] | Readonly<Record<string, string>>;
    readonly body?: Uint8Array | ArrayBuffer | string | null | undefined;
  }

  class Request {
    constructor(input: string, init?: RequestInitLike);
    readonly url: string;
    readonly method: string;
    readonly headers: HeadersLike;
  }

  interface Response {
    readonly status: number;
    readonly ok: boolean;
    readonly headers: HeadersLike;
  }

  type Headers = HeadersLike;
}

export {};
