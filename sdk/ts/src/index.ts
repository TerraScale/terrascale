export { createClient, TerraScaleClient, type ClientOptions } from './client.js';
export { AuthClient, type SessionOptions } from './auth.js';
export {
  isMfaChallenge,
  type AccountExport,
  type AccountExportApiKey,
  type AccountExportNamedResource,
  type AccountExportOAuthClient,
  type AccountExportProfile,
  type AccountExportProject,
  type AccountExportSession,
  type AccountExportSubscription,
  type AccountExportWebhook,
  type LoginResponse,
  type MfaChallengeInput,
  type MfaChallengeResponse,
  type MfaConfirmation,
  type MfaDisabled,
  type MfaDisableInput,
  type MfaSetup,
  type MfaStatus,
} from './auth-mfa.js';
export { ProjectsClient, type CreateApiKeyOptions, type ProjectSubscribeOptions } from './projects.js';
export type { PageOptions } from './pagination.js';
export { BillingClient } from './billing.js';
export { DiscoveryClient } from './discovery.js';
export { DatabaseClient, type CreateBackupOptions, type DownloadedBackup } from './database.js';
export { DatabasesClient } from './databases.js';
export { OAuthClientsClient } from './oauth.js';
export { AnalyticsClient, type AnalyticsOptions, type MetricsSummaryOptions } from './analytics.js';
export { WebhooksClient, type ListDeliveriesOptions } from './webhooks.js';
export {
  CollectionSubscription,
  DEFAULT_IDLE_TIMEOUT_MS,
  SseParser,
  parseEventId,
  toChangeEvent,
  type ParsedEventId,
  type ServerSentEvent,
  type SubscribeOptions,
  type SubscriptionOpener,
} from './realtime.js';
export {
  CollectionHandle,
  type AggregateInput,
  type AggregateMetricInput,
  type CollectionContext,
  type CreateIndexOptions,
  type GetDocumentOptions,
  type ListDocumentsOptions,
  type SearchOptions,
  type UpdateDocumentOptions,
  type WriteConditionOptions,
} from './collection.js';
export {
  QueryBuilder,
  toAggregateRequest,
  toIncludeSpec,
  toSortShorthand,
  toSortSpec,
  toSortSpecs,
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
  type ByteRange,
  type DownloadedObject,
  type GetObjectOptions,
  type HeadObjectOptions,
  type ListObjectsOptions,
  type PutObjectOptions,
} from './files.js';
export {
  DEFAULT_WEBHOOK_TOLERANCE_SECONDS,
  WEBHOOK_DELIVERY_HEADER,
  WEBHOOK_EVENT_HEADER,
  WEBHOOK_SIGNATURE_HEADER,
  parseWebhookSignature,
  verifyWebhookSignature,
  type ParsedWebhookSignature,
  type VerifiedWebhookSignature,
  type VerifyWebhookOptions,
  type WebhookPayload,
} from './webhook-signature.js';
export {
  combine,
  compileShorthand,
  comparison,
  createFilterHelpers,
  filter,
  isCanonicalFilter,
  resolveFilter,
  toFilterValue,
  type FilterHelpers,
  type FilterInput,
  type FilterValue,
  type LooseShorthandFilter,
  type ShorthandFilter,
  type ShorthandLogical,
  type ShorthandOperators,
  type ShorthandRelationClause,
  type ShorthandValue,
} from './filter.js';
export * from './live/index.js';
export {
  defineCollection,
  field,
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
  categorize,
  categorizeStatus,
  createSdkError,
  fail,
  isRetryable,
  flatMapResult,
  isSdkError,
  mapResult,
  ok,
  type KnownErrorCode,
  type SdkError,
  type SdkErrorCategory,
  type SdkErrorCode,
  type SdkErrorDetails,
  type SdkErrorKind,
  type SdkFailure,
  type SdkResult,
  type SdkSuccess,
} from './result.js';
export {
  BOOKMARK_HEADER,
  BOOKMARK_STATUS_HEADER,
  DEFAULT_TIMEOUT_MS,
  REQUEST_ID_HEADER,
  isNewerBookmark,
  parseBookmark,
  scopedPath,
  type FetchLike,
  type ParsedBookmark,
  type RequestOptions,
  type UploadBody,
} from './http.js';
export type * from './types.js';
export type * from './types-account.js';
export type * from './projects-team.js';
export type * from './types-data.js';
