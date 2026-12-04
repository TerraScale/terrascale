export type JsonPrimitive = string | number | boolean | null;

export type JsonValue = JsonPrimitive | JsonValue[] | { [key: string]: JsonValue };

export type JsonObject = { [key: string]: JsonValue };

export type WireCollectionMode = 'Schemaless' | 'Schema' | 'Hybrid';

export type WireFieldType = 'Text' | 'Whole' | 'Real' | 'Bool' | 'DateTime' | 'Json' | 'Ref';

export type WireOnDeleteAction = 'Restrict' | 'Cascade' | 'SetNull';

export type WireFilterOperator =
  | 'Eq'
  | 'Neq'
  | 'Gt'
  | 'Gte'
  | 'Lt'
  | 'Lte'
  | 'In'
  | 'Contains'
  | 'StartsWith'
  | 'EndsWith'
  | 'IsNull'
  | 'And'
  | 'Or'
  | 'Not'
  | 'Relation';

export type WireSortDirection = 'Asc' | 'Desc';

export type WireAggregateFunction = 'Count' | 'Sum' | 'Avg' | 'Min' | 'Max';

export type WireTransactionOpKind = 'Create' | 'Update' | 'Upsert' | 'Delete';

export interface ApiError {
  readonly code: string;
  readonly message: string;
}

export interface HealthResponse {
  readonly status: string;
  readonly region: string;
  readonly node: string;
}

export interface RegionPeer {
  readonly region: string;
  readonly name: string;
  readonly url: string;
  readonly status: string;
}

export interface DiscoveryEndpoints {
  readonly auth: string;
  readonly projects: string;
  readonly discovery: string;
  readonly docs: string;
  readonly dashboard: string;
}

export interface DiscoveryResponse {
  readonly service: string;
  readonly region: string;
  readonly node: string;
  readonly publicUrl: string;
  readonly regions: readonly RegionPeer[];
  readonly endpoints: DiscoveryEndpoints;
}

export interface RegisterRequest {
  readonly email: string;
  readonly password: string;
  readonly name: string;
}

export interface LoginRequest {
  readonly email: string;
  readonly password: string;
}

export interface UserInfo {
  readonly id: string;
  readonly email: string;
  readonly name: string;
  readonly createdAt: string;
}

export interface AuthResponse {
  readonly token: string;
  readonly user: UserInfo;
}

export interface LogoutResponse {
  readonly signedOut: boolean;
}

export interface ProjectInfo {
  readonly id: string;
  readonly name: string;
  readonly ownerId: string;
  readonly createdAt: string;
}

export interface ApiKeyInfo {
  readonly id: string;
  readonly projectId: string;
  readonly name: string;
  readonly prefix: string;
  readonly createdAt: string;
}

export interface CreatedApiKeyResponse {
  readonly key: ApiKeyInfo;
  readonly secret: string;
}

export interface DatabaseInfo {
  readonly id: string;
  readonly projectId: string;
  readonly name: string;
  readonly createdAt: string;
}

export interface BucketInfo {
  readonly id: string;
  readonly projectId: string;
  readonly name: string;
  readonly createdAt: string;
}

export interface ObjectInfo {
  readonly id: string;
  readonly bucketId: string;
  readonly key: string;
  readonly contentType: string;
  readonly sizeBytes: number;
  readonly sha256: string;
  readonly updatedAt: string;
}

export interface DeletedResponse {
  readonly id: string;
  readonly deleted: boolean;
}

export interface ListResponse<T> {
  readonly items: readonly T[];
}

export interface FieldDefinition {
  readonly name: string;
  readonly type: WireFieldType;
  readonly required?: boolean;
  readonly unique?: boolean;
  readonly refCollection?: string;
  readonly onDelete?: WireOnDeleteAction;
  readonly defaultValue?: string;
  readonly searchable?: boolean;
}

export interface RelationDefinition {
  readonly name: string;
  readonly targetCollection: string;
  readonly localField: string;
  readonly targetField?: string;
  readonly many?: boolean;
}

export interface IndexDefinition {
  readonly name: string;
  readonly fields: readonly string[];
  readonly unique?: boolean;
}

export interface CollectionDefinition {
  readonly name: string;
  readonly mode: WireCollectionMode;
  readonly fields: readonly FieldDefinition[];
  readonly indexes: readonly IndexDefinition[];
  readonly relations: readonly RelationDefinition[];
}

export interface CreateCollectionRequest {
  readonly name: string;
  readonly mode?: WireCollectionMode;
  readonly fields?: readonly FieldDefinition[];
  readonly indexes?: readonly IndexDefinition[];
  readonly relations?: readonly RelationDefinition[];
}

export interface AddFieldRequest {
  readonly field: FieldDefinition;
}

export interface CreateIndexRequest {
  readonly name: string;
  readonly fields: readonly string[];
  readonly unique?: boolean;
}

export interface FilterNode {
  readonly op: WireFilterOperator;
  readonly field?: string;
  readonly value?: JsonValue;
  readonly children?: readonly FilterNode[];
  readonly relationName?: string;
  readonly relationFilter?: FilterNode;
}

export interface SortSpec {
  readonly field: string;
  readonly direction?: WireSortDirection;
}

export interface IncludeSpec {
  readonly relation: string;
  readonly as?: string;
  readonly where?: FilterNode;
  readonly sort?: readonly SortSpec[];
  readonly limit?: number;
  readonly include?: readonly IncludeSpec[];
}

export interface QueryRequest {
  readonly where?: FilterNode;
  readonly sort?: readonly SortSpec[];
  readonly include?: readonly IncludeSpec[];
  readonly select?: readonly string[];
  readonly limit?: number;
  readonly offset?: number;
}

export interface AggregateMetric {
  readonly as: string;
  readonly function: WireAggregateFunction;
  readonly field?: string;
}

export interface AggregateRequest {
  readonly where?: FilterNode;
  readonly groupBy?: readonly string[];
  readonly metrics?: readonly AggregateMetric[];
}

export interface SearchRequest {
  readonly query: string;
  readonly limit?: number;
  readonly offset?: number;
}

export interface TransactionOperation {
  readonly op: WireTransactionOpKind;
  readonly collection: string;
  readonly id?: string;
  readonly data?: unknown;
}

export interface TransactionRequest {
  readonly operations: readonly TransactionOperation[];
}

export interface StoredDocument<T = Record<string, unknown>> {
  readonly id: string;
  readonly createdAt: string;
  readonly updatedAt: string;
  readonly data: T;
}

export interface QueryResponse<T = Record<string, unknown>> {
  readonly items: readonly StoredDocument<T>[];
  readonly total: number;
  readonly limit: number;
  readonly offset: number;
}

export type AggregateRow<K extends string = string> = string extends K
  ? Readonly<Record<string, JsonValue>>
  : { readonly [P in K]: JsonValue };

export interface AggregateResponse<K extends string = string> {
  readonly rows: readonly AggregateRow<K>[];
}

export interface TransactionResultItem {
  readonly op: WireTransactionOpKind;
  readonly collection: string;
  readonly id: string;
  readonly document?: StoredDocument;
}

export interface TransactionResponse {
  readonly results: readonly TransactionResultItem[];
}

export interface BillingPlan {
  readonly id: string;
  readonly name: string;
  readonly priceCents?: number;
  readonly currency?: string;
  readonly interval?: string;
  readonly features?: readonly string[];
  readonly [key: string]: unknown;
}

export interface BillingSubscription {
  readonly status: string;
  readonly planId?: string | null;
  readonly currentPeriodEnd?: string | null;
  readonly cancelAtPeriodEnd?: boolean;
  readonly [key: string]: unknown;
}

export interface CheckoutRequest {
  readonly planId?: string;
  readonly projectId?: string;
  readonly successUrl?: string;
  readonly cancelUrl?: string;
}

export interface CheckoutSession {
  readonly url: string;
  readonly id?: string;
  readonly [key: string]: unknown;
}

export interface BillingPortalRequest {
  readonly returnUrl?: string;
}

export interface BillingPortalSession {
  readonly url: string;
  readonly [key: string]: unknown;
}

export interface ProjectUsage {
  readonly projectId: string;
  readonly [key: string]: unknown;
}
