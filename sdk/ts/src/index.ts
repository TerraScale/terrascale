export { createClient, TerraScaleClient, type ClientOptions } from './client.js';
export { FunctionsClient, type CallFunctionOptions } from './functions.js';
export { AuthClient, type SessionOptions } from './auth.js';
export { FeatureGatesClient, type FeatureGate, type FeatureOverride, type FeatureEvaluation, type FeatureSource } from './auth-features.js';
export {
  isMfaChallenge,
  type AccountExport,
  type AccountExportApiKey,
  type AccountExportMembership,
  type AccountExportNamedResource,
  type AccountExportOAuthClient,
  type AccountExportProfile,
  type AccountExportProject,
  type AccountExportSession,
  type AccountExportSubscription,
  type AccountExportWebhook,
  type AccountStepUp,
  type AccountStepUpRequirements,
  type AccountSummary,
  type LoginResponse,
  type MfaChallengeInput,
  type MfaChallengeResponse,
  type MfaConfirmation,
  type MfaDisabled,
  type MfaDisableInput,
  type MfaSetup,
  type MfaStatus,
  type SocialIdentity,
  type SocialIdentityList,
  type SocialIdentityUnlinked,
} from './auth-mfa.js';
export {
  TENANT_TOKEN_DEFAULT_SECONDS,
  TENANT_TOKEN_MAX_SECONDS,
  TENANT_TOKEN_PREFIX,
  TenantTokenMinter,
  type MintTenantTokenOptions,
  type TenantTokenMinterOptions,
  type TenantTokenScope,
} from './tenant-tokens.js';
export {
  ProjectsClient,
  type CreateApiKeyOptions,
  type CreateDatabaseOptions,
  type ProjectQueueMetricsOptions,
  type ProjectQueuesOptions,
  type ProjectSubscribeOptions,
} from './projects.js';
export { streamCursorPages, type CursorPage, type PageOptions } from './pagination.js';
export { BillingClient } from './billing.js';
export { DiscoveryClient } from './discovery.js';
export type { DatabaseExportOptions, ExportedDocument } from './database-export.js';
export {
  DatabaseClient,
  MAX_BULK_COLLECTIONS,
  type CreateBackupOptions,
  type CreateCollectionsOptions,
  type DownloadedBackup,
} from './database.js';
export { DatabasesClient } from './databases.js';
export { UserPoolClient, UserPoolsClient } from './user-pools.js';
export type * from './types-user-pools.js';
export { OAuthClientsClient } from './oauth.js';
export { AnalyticsClient, type AnalyticsOptions, type MetricsSummaryOptions } from './analytics.js';
export { WebhooksClient, type ListDeliveriesOptions } from './webhooks.js';
export {
  MAX_RESOLVE_DATABASES,
  TenancyClient,
  type DatabaseDirectoryOptions,
  type ListTenantsOptions,
  type PersonalDatabaseOptions,
} from './tenancy.js';
export {
  CollectionSubscription,
  DEFAULT_IDLE_TIMEOUT_MS,
  DEFAULT_MAX_EVENT_BYTES,
  MIN_EVENT_BYTES,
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
  MAX_BULK_DOCUMENTS,
  type AggregateInput,
  type AggregateMetricInput,
  type AggregateSortInput,
  type CollectionContext,
  type CreateIndexOptions,
  type ExportFormat,
  type ExportOptions,
  type GetDocumentOptions,
  type ListDocumentsOptions,
  type UpdateDocumentOptions,
  type WriteConditionOptions,
} from './collection.js';
export type { SearchIdsOptions, SearchOptions } from './search.js';
export {
  type VectorSearchHit,
  type VectorSearchOptions,
  type VectorSearchResponse,
} from './vector-search.js';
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
  type QuerySnapshotListener,
  type QueryState,
  type QuerySubscribeOptions,
  type SortInput,
  type WhereValueArgs,
} from './query.js';
export {
  TransactionBuilder,
  type CollectionTarget,
  type TransactionCreateOptions,
  type TransactionDeleteOptions,
  type TransactionExecutor,
  type TransactionOptions,
  type TransactionUpdateOptions,
  type TransactionUpsertOptions,
} from './transaction.js';
export {
  BucketHandle,
  FilesClient,
  type ByteRange,
  type CopyObjectOptions,
  type DownloadedObject,
  type DownloadLinkOptions,
  type FileLink,
  type GetObjectOptions,
  type HeadObjectOptions,
  type ListObjectsOptions,
  type PutObjectOptions,
  type UploadLinkOptions,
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
  type ExpressionComparisonOperator,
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
  isErr,
  isOk,
  isRetryable,
  flatMapResult,
  isSdkError,
  mapResult,
  matchResult,
  ok,
  unwrapOr,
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
export { AFFINITY_HEADER, FAILOVER_HEADER, LIVE_STREAM_HEADER, REGION_HEADER } from './affinity.js';
export { REGIONS_HEADER } from './region-hint.js';
export {
  BOOKMARK_HEADER,
  BOOKMARK_STATUS_HEADER,
  DEFAULT_MAX_ATTEMPTS,
  DEFAULT_PROGRESS_TIMEOUT_MS,
  DEFAULT_TIMEOUT_MS,
  READ_TOKEN_HEADER,
  REQUEST_ID_HEADER,
  isNewerBookmark,
  parseBookmark,
  scopedPath,
  type FetchLike,
  type JsonWithHeaders,
  type ParsedBookmark,
  type RequestOptions,
  type TokenProvider,
  type TokenRequest,
  type UploadBody,
  type BookmarkStatus,
} from './http.js';
export {
  CF_CACHE_STATUS_HEADER,
  DEFAULT_ESTIMATED_COST_PER_MILLION_REQUESTS_CENTS,
  parseCfCacheStatus,
  type CfCacheStatus,
  type ReadDiagnosticEvent,
  type ReadDiagnosticsCounts,
  type ReadDiagnosticsEstimatedSavings,
  type ReadDiagnosticsOptions,
  type ReadDiagnosticsSnapshot,
  type ReadSavingsBreakdown,
} from './diagnostics.js';
export {
  DEFAULT_READ_BATCH_MAX_SIZE,
  DEFAULT_READ_BATCH_WINDOW_MS,
  MAX_READ_BATCH_SIZE,
  type ReadBatchingOptions,
} from './read-batch.js';
export {
  createMemoryReadCacheStorage,
  createWebReadCacheStorage,
  DEFAULT_READ_CACHE_MAX_ENTRIES,
  DEFAULT_READ_CACHE_MAX_ENTRY_BYTES,
  DEFAULT_READ_CACHE_NAMESPACE,
  DEFAULT_READ_CACHE_TTL_MS,
  type ReadCacheMode,
  type ReadCacheOptions,
  type ReadCacheStorage,
  type ReadCacheStorageKind,
} from './read-cache.js';
export type * from './types.js';
export type * from './types-keys.js';
export type * from './types-expression.js';
export {
  hasQueryExpressions,
  toAggregateBody,
  toQueryBody,
  type AggregateBody,
  type ExpressionSortEntry,
  type QueryBody,
  type WireSortEntry,
} from './query-body.js';
export {
  createExpressionBuilder,
  expr,
  expressionValueTypeToWire,
  type DateStepUnit,
  type DateTruncUnit,
  type ExpressionBuilder,
  type ExpressionValueType,
  type JsonTypeName,
} from './expression.js';
export type * from './types-account.js';
export type * from './types-analytics.js';
export type * from './projects-team.js';
export { ProjectTransfersClient } from './project-transfers.js';
export type * from './project-transfers.js';
export type * from './types-data.js';
export type * from './types-tenancy.js';
export {
  NativeQueueHandle,
  type NativeQueueOptions,
  type QueueBrowseOptions,
  type QueueDeleteOptions,
  type QueueExtendOptions,
  type QueueListOptions,
  type QueueMessage,
  type QueueMetricsOptions,
  type QueueReceiveOptions,
  type QueueRetryOptions,
  type QueueSendRequestOptions,
} from './queue.js';
export {
  QUEUE_AUTO_BATCH_MAX_BYTES,
  QUEUE_AUTO_BATCH_MAX_IN_FLIGHT,
} from './queue-batcher.js';
export { type QueueConsumeOptions, type QueueConsumeSummary, type QueueDecision, type QueueHandler } from './queue-consume.js';
export {
  MAX_QUEUE_BATCH,
  MAX_QUEUE_BODY_BYTES,
  MAX_QUEUE_DELAY_MS,
  MAX_QUEUE_ERROR_LENGTH,
  MAX_QUEUE_RECEIVE,
  MAX_QUEUE_REPLAY_IDS,
  MAX_QUEUE_WAIT_MS,
} from './queue-payload.js';
export { ChannelHandle } from './channel.js';
export {
  ChannelSubscription,
  defaultWebSocketFactory,
  MAX_CHANNEL_FRAME_BYTES,
  RealtimeChannels,
  type ChannelErrorListener,
  type ChannelEventListener,
  type ChannelListeners,
  type ChannelStatus,
  type PresenceListener,
  type RealtimeOptions,
  type RealtimeStatus,
  type WebSocketEventLike,
  type WebSocketFactory,
  type WebSocketInitLike,
  type WebSocketLike,
} from './channel-socket.js';
export type {
  ChannelBroadcast,
  ChannelClientFrame,
  ChannelClientOp,
  ChannelList,
  ChannelPublished,
  ChannelServerFrame,
  ChannelServerOp,
  ChannelStats,
  PresenceMember,
  ProjectQueueEntry,
  ProjectQueueMetricsResponse,
  ProjectQueueOther,
  ProjectQueueSort,
  ProjectQueuesResponse,
  QueueAckBatchResponse,
  QueueBatchMessage,
  QueueBatchSent,
  QueueConfiguration,
  QueueDeletedResponse,
  QueueDelivery,
  QueueErrorGroup,
  QueueErrorsResponse,
  QueueLeaseRef,
  QueueList,
  QueueMessageInfo,
  QueueMessagesResponse,
  QueueMessageState,
  QueueMetricsCoverage,
  QueueMetricsRange,
  QueueMetricsResponse,
  QueueMetricsSeriesPoint,
  QueueMetricTotals,
  QueueMutation,
  QueuePercentiles,
  QueuePurgeResponse,
  QueuePurgeState,
  QueueRankingItem,
  QueueReceiveResponse,
  QueueReplayRequest,
  QueueReplayResponse,
  QueueSendOptions,
  QueueSendPayload,
  QueueSent,
  QueueStats,
} from './types-queues.js';
