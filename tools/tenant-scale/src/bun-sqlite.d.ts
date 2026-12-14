declare module "bun:sqlite" {
  export interface Statement {
    run(...params: ReadonlyArray<string | number | bigint | Uint8Array | null>): { changes: number; lastInsertRowid: number | bigint };
    all(...params: ReadonlyArray<string | number | bigint | Uint8Array | null>): Array<Record<string, unknown>>;
    get(...params: ReadonlyArray<string | number | bigint | Uint8Array | null>): Record<string, unknown> | null;
    finalize(): void;
  }

  export class Database {
    constructor(filename?: string, options?: { readonly?: boolean; create?: boolean; readwrite?: boolean });
    exec(sql: string): void;
    run(sql: string, ...params: ReadonlyArray<string | number | bigint | Uint8Array | null>): { changes: number; lastInsertRowid: number | bigint };
    query(sql: string): Statement;
    prepare(sql: string): Statement;
    transaction<TArgs extends unknown[], TResult>(fn: (...args: TArgs) => TResult): (...args: TArgs) => TResult;
    close(throwOnError?: boolean): void;
  }
}
