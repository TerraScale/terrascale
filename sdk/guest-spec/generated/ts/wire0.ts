export interface DbInsertInput {
  readonly op: "insert";
  readonly database?: string;
  readonly collection: string;
  readonly id?: string;
  readonly data: unknown;
}

export interface DbInsertOutput {
  readonly id: string;
  readonly createdAt: string;
  readonly updatedAt: string;
  readonly data: unknown;
}

export interface DbGetInputIncludeItem1 {
  readonly relation: string;
  readonly where?: unknown;
  readonly sort?: ReadonlyArray<unknown>;
  readonly limit?: number;
  readonly include?: ReadonlyArray<string | unknown>;
  readonly as?: string;
}

export interface DbGetInput {
  readonly op: "get";
  readonly database?: string;
  readonly collection: string;
  readonly id: string;
  readonly select?: ReadonlyArray<string>;
  readonly include?: ReadonlyArray<string | DbGetInputIncludeItem1>;
}

export interface DbGetOutputValue {
  readonly id: string;
  readonly createdAt: string;
  readonly updatedAt: string;
  readonly data: unknown;
}

export type DbGetOutput = DbGetOutputValue | null;

export interface DbGetManyInputIncludeItem1 {
  readonly relation: string;
  readonly where?: unknown;
  readonly sort?: ReadonlyArray<unknown>;
  readonly limit?: number;
  readonly include?: ReadonlyArray<string | unknown>;
  readonly as?: string;
}

export interface DbGetManyInput {
  readonly op: "getMany";
  readonly database?: string;
  readonly collection: string;
  readonly ids: ReadonlyArray<string>;
  readonly select?: ReadonlyArray<string>;
  readonly include?: ReadonlyArray<string | DbGetManyInputIncludeItem1>;
}

export interface DbGetManyOutputItemValue {
  readonly id: string;
  readonly createdAt: string;
  readonly updatedAt: string;
  readonly data: unknown;
}

export type DbGetManyOutput = ReadonlyArray<DbGetManyOutputItemValue | null>;

export interface DbQueryInputIncludeItem1 {
  readonly relation: string;
  readonly where?: unknown;
  readonly sort?: ReadonlyArray<unknown>;
  readonly limit?: number;
  readonly include?: ReadonlyArray<string | unknown>;
  readonly as?: string;
}

export interface DbQueryInputSortItem {
  readonly field: string;
  readonly direction?: string;
}

export interface DbQueryInput {
  readonly op: "query";
  readonly database?: string;
  readonly collection: string;
  readonly select?: ReadonlyArray<string>;
  readonly include?: ReadonlyArray<string | DbQueryInputIncludeItem1>;
  readonly where?: unknown;
  readonly sort?: ReadonlyArray<DbQueryInputSortItem>;
  readonly limit?: number;
  readonly offset?: number;
  readonly cursor?: string;
  readonly total?: boolean;
  readonly includeTotal?: boolean;
}

export interface DbQueryOutputItemsItem {
  readonly id: string;
  readonly createdAt: string;
  readonly updatedAt: string;
  readonly data: unknown;
}

export interface DbQueryOutput {
  readonly items: ReadonlyArray<DbQueryOutputItemsItem>;
  readonly total?: number;
  readonly limit: number;
  readonly offset: number;
  readonly nextCursor?: string | null;
}

export interface DbSearchInputIncludeItem1 {
  readonly relation: string;
  readonly where?: unknown;
  readonly sort?: ReadonlyArray<unknown>;
  readonly limit?: number;
  readonly include?: ReadonlyArray<string | unknown>;
  readonly as?: string;
}

export interface DbSearchInput {
  readonly op: "search";
  readonly database?: string;
  readonly collection: string;
  readonly query: string;
  readonly select?: ReadonlyArray<string>;
  readonly include?: ReadonlyArray<string | DbSearchInputIncludeItem1>;
  readonly where?: unknown;
  readonly limit?: number;
  readonly offset?: number;
  readonly includeTotal?: boolean;
}

export interface DbSearchOutputItemsItem {
  readonly id: string;
  readonly createdAt: string;
  readonly updatedAt: string;
  readonly data: unknown;
}

export interface DbSearchOutput {
  readonly items: ReadonlyArray<DbSearchOutputItemsItem>;
  readonly total?: number;
  readonly limit: number;
  readonly offset: number;
  readonly nextCursor?: string | null;
}

export interface DbAggregateInputMetricsItem {
  readonly function: string;
  readonly field?: string;
  readonly expr?: unknown;
  readonly as: string;
}

export interface DbAggregateInputSortItem {
  readonly field: string;
  readonly direction?: string;
}

export interface DbAggregateInput {
  readonly op: "aggregate";
  readonly database?: string;
  readonly collection: string;
  readonly where?: unknown;
  readonly groupBy?: ReadonlyArray<unknown>;
  readonly metrics?: ReadonlyArray<DbAggregateInputMetricsItem>;
  readonly explain?: boolean;
  readonly numbers?: string;
  readonly having?: unknown;
  readonly sort?: ReadonlyArray<DbAggregateInputSortItem>;
  readonly limit?: number;
  readonly cursor?: string;
}

export interface DbAggregateOutput {
  readonly rows: ReadonlyArray<unknown>;
  readonly plan?: unknown;
  readonly nextCursor?: string | null;
}

export interface DbVectorSearchInput {
  readonly op: "vectorSearch";
  readonly database?: string;
  readonly collection: string;
  readonly field: string;
  readonly vector: ReadonlyArray<number>;
  readonly where?: unknown;
  readonly limit?: number;
}

export interface DbVectorSearchOutputItemsItem {
  readonly id: string;
  readonly score: number;
}

export interface DbVectorSearchOutput {
  readonly items: ReadonlyArray<DbVectorSearchOutputItemsItem>;
}

export interface DbUpdateInput {
  readonly op: "update";
  readonly database?: string;
  readonly collection: string;
  readonly id: string;
  readonly data: unknown;
  readonly replace?: boolean;
  readonly expectedUpdatedAt?: string;
}

export interface DbUpdateOutput {
  readonly id: string;
  readonly createdAt: string;
  readonly updatedAt: string;
  readonly data: unknown;
}

export interface DbUpsertInput {
  readonly op: "upsert";
  readonly database?: string;
  readonly collection: string;
  readonly id: string;
  readonly data: unknown;
  readonly expectedUpdatedAt?: string;
}

export interface DbUpsertOutput {
  readonly id: string;
  readonly createdAt: string;
  readonly updatedAt: string;
  readonly data: unknown;
}

export interface DbDeleteInput {
  readonly op: "delete";
  readonly database?: string;
  readonly collection: string;
  readonly id: string;
  readonly expectedUpdatedAt?: string;
}

export interface DbDeleteOutput {
  readonly deleted: boolean;
}

export interface DbBulkInsertInput {
  readonly op: "bulkInsert";
  readonly database?: string;
  readonly collection: string;
  readonly items: ReadonlyArray<unknown>;
}

export interface DbBulkInsertOutput {
  readonly count: number;
  readonly ids: ReadonlyArray<string>;
}

export interface DbBulkUpdateInput {
  readonly op: "bulkUpdate";
  readonly database?: string;
  readonly collection: string;
  readonly where: unknown;
  readonly data: unknown;
}

export interface DbBulkUpdateOutput {
  readonly count: number;
}

export interface DbBulkDeleteInput {
  readonly op: "bulkDelete";
  readonly database?: string;
  readonly collection: string;
  readonly where: unknown;
}

export interface DbBulkDeleteOutput {
  readonly count: number;
}

export interface DbTransactionInputOperationsItem {
  readonly op: string;
  readonly collection: string;
  readonly id?: string;
  readonly data?: unknown;
  readonly expectedUpdatedAt?: string;
  readonly ifUpdatedAt?: string;
  readonly ifExists?: boolean;
}

export interface DbTransactionInput {
  readonly op: "transaction";
  readonly database?: string;
  readonly operations: ReadonlyArray<DbTransactionInputOperationsItem>;
  readonly returnDocuments?: boolean;
}

export interface DbTransactionOutputResultsItemDocumentValue {
  readonly id: string;
  readonly createdAt: string;
  readonly updatedAt: string;
  readonly data: unknown;
}

export interface DbTransactionOutputResultsItem {
  readonly op: string;
  readonly collection: string;
  readonly id: string;
  readonly missing?: boolean;
  readonly updatedAt?: string;
  readonly document?: DbTransactionOutputResultsItemDocumentValue | null;
}

export interface DbTransactionOutput {
  readonly results: ReadonlyArray<DbTransactionOutputResultsItem>;
}

export interface DbTenantInput {
  readonly op: "tenant";
  readonly database?: string;
  readonly externalId?: string;
}

export interface DbTenantOutput {
  readonly tenantId: string;
  readonly externalId: string;
  readonly database: string;
}

export interface FilesPutInput {
  readonly op: "put";
  readonly bucket: string;
  readonly key: string;
  readonly contentType?: string;
  readonly ifNoneMatch?: boolean | string;
}

export interface FilesPutOutput {
  readonly key: string;
  readonly sizeBytes: number;
  readonly sha256: string;
  readonly contentType: string;
  readonly etag: string;
  readonly updatedAt: string;
}
