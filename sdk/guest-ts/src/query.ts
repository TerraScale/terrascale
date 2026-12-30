import type { CollectionClient, QueryOptions, QueryPage } from "./clients/db.ts";
import type { Result } from "./result.ts";
import type { JsonObject } from "./types.ts";

export type Comparison = "Eq" | "Neq" | "Gt" | "Gte" | "Lt" | "Lte";

export class QueryBuilder<T extends JsonObject> {
  constructor(private readonly collection: CollectionClient<T>, private readonly options: QueryOptions = {}) {}

  where<K extends keyof T & string>(field: K, op: Comparison, value: T[K]): QueryBuilder<T> {
    const condition = { field, op, value };
    const where = this.options.where
      ? { op: "And", children: [this.options.where, condition] }
      : condition;
    return new QueryBuilder(this.collection, { ...this.options, where });
  }

  whereEq<K extends keyof T & string>(field: K, value: T[K]): QueryBuilder<T> {
    return this.where(field, "Eq", value);
  }

  sort(field: keyof T & string, direction: "asc" | "desc" = "asc"): QueryBuilder<T> {
    return new QueryBuilder(this.collection, {
      ...this.options, sort: [...(this.options.sort ?? []), { field, direction }],
    });
  }

  limit(limit: number): QueryBuilder<T> {
    return new QueryBuilder(this.collection, { ...this.options, limit });
  }

  run(): Result<QueryPage<T>> {
    return this.collection.query(this.options);
  }

  *pages(): Generator<Result<QueryPage<T>>> {
    let options = this.options;
    for (;;) {
      const page = this.collection.query(options);
      yield page;
      if (!page.ok || !page.data.nextCursor) return;
      options = { ...options, cursor: page.data.nextCursor };
    }
  }
}
