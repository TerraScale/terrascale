import type {} from "./runtime.d.ts";
export { onStart, onStop, type StartInput, type StopInput } from "./lifecycle.ts";
export type { InstanceMeta } from "./types.ts";
export {
  App,
  Context,
  createApp,
  requireUser,
  createEnv,
  payment_confirm,
  payment_quote,
  runResult,
  validatePaymentQuote,
  type ContextResponse,
  type CronHandler,
  type GuestEnv,
  type Handler,
  type JobHandler,
  type LiveRenderHandler,
  type Middleware,
  type Next,
  type PaymentConfirmHandler,
  type PaymentHandlers,
  type PaymentQuoteHandler,
  type ProxyTransformHandler,
  type QueueHandler,
  type SocketHandlers,
  type ToolHandler,
  type ToolOutput,
} from "./app.ts";

export {
  createAppsClient,
  type AppCallCaller,
  type AppCallInput,
  type AppCallResponse,
  type AppRegistryResponse,
  type AppsClient,
  type RegistryAppEntry,
  type RegistryMenuEntry,
  type RegistryPermissionEntry,
  type RegistryToolEntry,
} from "./clients/apps.ts";

export {
  DescribeBuilder,
  describeBuilder,
  isExposableExport,
  MAX_DESCRIBE_MANIFEST_BYTES,
  sharedAsset,
  validateManifestDescription,
  type LocalizedText,
  type ManifestDescription,
  type ManifestMenuItem,
  type ManifestPermission,
  type ManifestTool,
} from "./describe.ts";

export {
  createAuthClient,
  type AuthClient,
  type FeatureFlagResult,
  type SessionInfo,
} from "./clients/auth.ts";

export {
  createCryptoClient,
  type CertificateInfo,
  type CryptoClient,
  type HashAlgorithm,
  type HmacAlgorithm,
  type SignAlgorithm,
  type XmlSignAlgorithm,
  type XmlSignResult,
} from "./clients/crypto.ts";

export {
  createDbClient,
  type AggregateRequest,
  type BulkCountResult,
  type BulkInsertResult,
  type CollectionClient,
  type DbClient,
  type DeletedResult,
  type DeleteOptions,
  type IncludeSpec,
  type InsertOptions,
  type QueryOptions,
  type QueryPage,
  type ReadOptions,
  type SearchRequest,
  type SortSpec,
  type TenantResolution,
  type TransactionOperation,
  type TransactionResponse,
  type TransactionResultItem,
  type UpdateOptions,
  type UpsertOptions,
  type VectorSearchHit,
  type VectorSearchRequest,
  type VectorSearchResponse,
} from "./clients/db.ts";

export {
  createHttpFetchClient,
  type HttpFetchClient,
  type HttpFetchOptions,
  type HttpFetchResponse,
} from "./clients/fetch.ts";

export {
  createFilesClient,
  type BucketClient,
  type FileGetOptions,
  type FileGetResult,
  type FileListOptions,
  type FileListResult,
  type FileObject,
  type FilePutOptions,
  type FilesClient,
} from "./clients/files.ts";

export {
  createJobsClient,
  type JobCancelResult,
  type JobRecord,
  type JobsClient,
  type JobScheduleOptions,
  type JobScheduleResult,
} from "./clients/jobs.ts";

export {
  createLogClient,
  type LogClient,
  type LogLevel,
  type LogWriteResult,
} from "./clients/log.ts";

export {
  createQueuesClient,
  type QueueAckResult,
  type QueueClient,
  type QueueDeadLetterResult,
  type QueueExtendResult,
  type QueueMessage,
  type QueueReceiveOptions,
  type QueueReceiveResult,
  type QueuesClient,
  type QueueSendOptions,
  type QueueSendResult,
  type QueueRetryResult,
} from "./clients/queues.ts";

export {
  createRealtimeClient,
  type RealtimeClient,
  type RealtimePublishResult,
} from "./clients/realtime.ts";

export {
  createSecretsClient,
  type SecretsClient,
} from "./clients/secrets.ts";

export {
  captureError,
  createTelemetryClient,
  recordMetric,
  setTelemetryTags,
  autoUpdateScript,
  type AutoUpdateOptions,
  telemetryScript,
  trackEvent,
  type CaptureErrorOptions,
  type MetricKind,
  type TelemetryClient,
  type TelemetryLevel,
  type TelemetryScriptOptions,
  type TelemetryTags,
  type TelemetryTagValue,
} from "./telemetry.ts";

export {
  closeEvent,
  customEvent,
  ds,
  elementsEvent,
  escapeJsonForAttr,
  redirectEvent,
  signalsEvent,
  type DatastarActionOptions,
  type ElementsEventOptions,
} from "./datastar.ts";

export {
  buildLiveDirective,
  buildProxyDirective,
  buildSocketDirective,
  packSocketParts,
  socketActions,
  type LiveOptions,
  type ProxyOptions,
  type SocketOptions,
} from "./directives.ts";

export { readFrame, writeFrame, type DecodedFrame } from "./frame.ts";

export {
  callHost,
  callHostRaw,
  getWireFormat,
  readInputFrame,
  setWireFormat,
  writeOutputFrame,
  type HostResponse,
} from "./host.ts";

export { escapeHtml, html, isSafeHtml, joinHtml, raw, type HtmlValue, type SafeHtml } from "./html.ts";

export { GuestRequest, GuestResponse, normalizeResponse, type GuestResponseInit } from "./http.ts";

export {
  decodeMessagePack,
  decodeMessagePackObject,
  encodeMessagePack,
} from "./msgpack.ts";

export {
  GuestAbortController,
  GuestAbortSignal,
  GuestHeaders,
  installPolyfills,
  MISSING_QUICKJS_APIS,
  PolyfillRequest,
  type PolyfillRequestInit,
} from "./polyfills.ts";

export {
  err,
  hostError,
  isErr,
  isOk,
  mapResult,
  matchResult,
  ok,
  unwrapOr,
  type HostError,
  type HostErrorCode,
  type Result,
} from "./result.ts";

export {
  FRAME_HEADER_SIZE,
  MAX_META_BYTES,
  MAX_META_DEPTH,
  WIRE_JSON,
  WIRE_MSGPACK,
  type CallerMeta,
  type CookieSpec,
  type CronInput,
  type Doc,
  type HeaderPair,
  type HostFunctionName,
  type JobInput,
  type JsonObject,
  type JsonPrimitive,
  type JsonValue,
  type LiveChange,
  type LiveDirective,
  type LiveMessage,
  type LiveRenderEvent,
  type LiveRenderInput,
  type LiveRenderOutput,
  type LiveWatchSpec,
  type PaymentConfirmInput,
  type PaymentConfirmOutcome,
  type PaymentQuote,
  type PaymentQuoteInput,
  type ProxyDirective,
  type ProxyTransformEvent,
  type ProxyTransformInput,
  type ProxyTransformOutput,
  type QueueMessageInput,
  type RequestMeta,
  type ResponseDirective,
  type ResponseMeta,
  type SocketAction,
  type SocketCloseInput,
  type SocketDirective,
  type SocketMessageInput,
  type SocketOutput,
  type TenantMeta,
  type UploadMeta,
  type WireFormat,
} from "./types.ts";
export { QueryBuilder, type Comparison } from "./query.ts";
export { signInUrl, signOutUrl } from "./clients/auth.ts";
export { startSpan } from "./telemetry.ts";
