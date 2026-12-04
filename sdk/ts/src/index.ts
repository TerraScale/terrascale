export { createClient, TerraScaleClient, type ClientOptions } from './client.js';
export { AuthClient, type SessionOptions } from './auth.js';
export { ProjectsClient } from './projects.js';
export { BillingClient } from './billing.js';
export { DiscoveryClient } from './discovery.js';
export { DatabaseClient } from './database.js';
export {
  CollectionHandle,
  type AggregateInput,
  type AggregateMetricInput,
  type CollectionContext,
  type CreateIndexOptions,
  type GetDocumentOptions,
  type SearchOptions,
} from './collection.js';
export {
  QueryBuilder,
  toIncludeSpec,
  toSortSpec,
  type FilterValueFor,
  type IncludedRelation,
  type IncludeInput,
  type IncludeOptions,
  type QueryExecutor,
  type QueryState,
  type SortInput,
  type WhereValueArgs,
} from './query.js';
export {
  TransactionBuilder,
  type CollectionTarget,
  type TransactionCreateOptions,
  type TransactionExecutor,
} from './transaction.js';
export {
  BucketHandle,
  FilesClient,
  type DownloadedObject,
  type ListObjectsOptions,
  type PutObjectOptions,
} from './files.js';
export {
  combine,
  comparison,
  createFilterHelpers,
  filter,
  resolveFilter,
  toFilterValue,
  type FilterHelpers,
  type FilterInput,
  type FilterValue,
} from './filter.js';
export {
  defineCollection,
  isCollectionDef,
  toCreateRequest,
  toFieldDefinition,
  toIndexDefinition,
  toRelationDefinition,
  type AnyCollectionDef,
  type CollectionDef,
  type CollectionFieldKey,
  type CollectionRelationKey,
  type CollectionShape,
  type DefineCollectionInput,
  type FieldSpec,
  type FieldsSpec,
  type FieldValue,
  type IndexSpec,
  type InferCollectionData,
  type InferFieldsData,
  type InferFieldsUpdate,
  type InferInsertInput,
  type InferStoredDocument,
  type InferUpdateInput,
  type RelationSpec,
  type RelationsSpec,
  type ShapeOf,
  type SystemFieldKey,
  type UntypedShape,
} from './schema.js';
export {
  aggregateFunctionToWire,
  collectionModeToWire,
  fieldTypeToWire,
  filterOperatorToWire,
  onDeleteToWire,
  sortDirectionToWire,
  transactionOpToWire,
  type AggregateFunction,
  type CollectionMode,
  type ComparisonOperator,
  type FieldType,
  type FilterOperator,
  type OnDeleteAction,
  type SortDirection,
  type TransactionOpKind,
} from './enums.js';
export {
  createSdkError,
  fail,
  flatMapResult,
  isSdkError,
  mapResult,
  ok,
  type KnownErrorCode,
  type SdkError,
  type SdkErrorCode,
  type SdkErrorKind,
  type SdkFailure,
  type SdkResult,
  type SdkSuccess,
} from './result.js';
export type { FetchLike, RequestOptions, UploadBody } from './http.js';
export type * from './types.js';
