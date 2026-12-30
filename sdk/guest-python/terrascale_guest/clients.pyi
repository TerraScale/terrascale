from typing import Any, Literal, NotRequired, TypedDict


class DbClient:
    def insert(self, *, database: str | None = ..., collection: str, id: str | None = ..., data: dict[str, Any]) -> DbInsertResult: ...
    def get(self, *, database: str | None = ..., collection: str, id: str, select: list[str] | None = ..., include: list[str | DbGetIncludeItem1] | None = ...) -> DbGetResult0 | None: ...
    def get_many(self, *, database: str | None = ..., collection: str, ids: list[str], select: list[str] | None = ..., include: list[str | DbGetManyIncludeItem1] | None = ...) -> list[DbGetManyResultItem0 | None]: ...
    def query(self, *, database: str | None = ..., collection: str, select: list[str] | None = ..., include: list[str | DbQueryIncludeItem1] | None = ..., where: dict[str, Any] | None = ..., sort: list[DbQuerySortItem] | None = ..., limit: int | None = ..., offset: int | None = ..., cursor: str | None = ..., total: bool | None = ..., include_total: bool | None = ...) -> DbQueryResult: ...
    def search(self, *, database: str | None = ..., collection: str, query: str, select: list[str] | None = ..., include: list[str | DbSearchIncludeItem1] | None = ..., where: dict[str, Any] | None = ..., limit: int | None = ..., offset: int | None = ..., include_total: bool | None = ...) -> DbSearchResult: ...
    def aggregate(self, *, database: str | None = ..., collection: str, where: dict[str, Any] | None = ..., group_by: list[Any] | None = ..., metrics: list[DbAggregateMetricsItem] | None = ..., explain: bool | None = ..., numbers: str | None = ..., having: dict[str, Any] | None = ..., sort: list[DbAggregateSortItem] | None = ..., limit: int | None = ..., cursor: str | None = ...) -> DbAggregateResult: ...
    def vector_search(self, *, database: str | None = ..., collection: str, field: str, vector: list[float], where: dict[str, Any] | None = ..., limit: int | None = ...) -> DbVectorSearchResult: ...
    def update(self, *, database: str | None = ..., collection: str, id: str, data: dict[str, Any], replace: bool | None = ..., expected_updated_at: str | None = ...) -> DbUpdateResult: ...
    def upsert(self, *, database: str | None = ..., collection: str, id: str, data: dict[str, Any], expected_updated_at: str | None = ...) -> DbUpsertResult: ...
    def delete(self, *, database: str | None = ..., collection: str, id: str, expected_updated_at: str | None = ...) -> DbDeleteResult: ...
    def bulk_insert(self, *, database: str | None = ..., collection: str, items: list[dict[str, Any]]) -> DbBulkInsertResult: ...
    def bulk_update(self, *, database: str | None = ..., collection: str, where: dict[str, Any], data: dict[str, Any]) -> DbBulkUpdateResult: ...
    def bulk_delete(self, *, database: str | None = ..., collection: str, where: dict[str, Any]) -> DbBulkDeleteResult: ...
    def transaction(self, *, database: str | None = ..., operations: list[DbTransactionOperationsItem], return_documents: bool | None = ...) -> DbTransactionResult: ...
    def tenant(self, *, database: str | None = ..., external_id: str | None = ...) -> DbTenantResult: ...

db: DbClient


class FilesClient:
    def put(self, *, bucket: str, key: str, content_type: str | None = ..., if_none_match: bool | str | None = ..., body: bytes = ...) -> FilesPutResult: ...
    def get(self, *, bucket: str, key: str, offset: int | None = ..., length: int | None = ...) -> tuple[FilesGetResult, bytes]: ...
    def head(self, *, bucket: str, key: str) -> FilesHeadResult0 | None: ...
    def list(self, *, bucket: str, prefix: str | None = ..., limit: int | None = ..., cursor: str | None = ...) -> FilesListResult: ...
    def delete(self, *, bucket: str, key: str) -> FilesDeleteResult: ...

files: FilesClient


class QueuesClient:
    def send(self, *, database: str | None = ..., queue: str, payload: Any | None = ..., delay_seconds: float | None = ..., dedupe_key: str | None = ...) -> QueuesSendResult: ...
    def receive(self, *, database: str | None = ..., queue: str, max: int | None = ..., lease_seconds: float | None = ...) -> QueuesReceiveResult: ...
    def ack(self, *, database: str | None = ..., queue: str, id: str, lease: str) -> QueuesAckResult: ...
    def retry(self, *, database: str | None = ..., queue: str, id: str, lease: str, delay_seconds: float | None = ..., error: str | None = ...) -> QueuesRetryResult: ...
    def dead_letter(self, *, database: str | None = ..., queue: str, id: str, lease: str, reason: str | None = ...) -> QueuesDeadLetterResult: ...
    def extend(self, *, database: str | None = ..., queue: str, id: str, lease: str, lease_seconds: float) -> QueuesExtendResult: ...

queues: QueuesClient


class JobsClient:
    def schedule(self, *, export: str, payload: Any | None = ..., run_at: str | int | None = ..., delay_seconds: float | None = ..., max_attempts: int | None = ..., dedupe_key: str | None = ...) -> JobsScheduleResult: ...
    def cancel(self, *, id: str) -> JobsCancelResult: ...
    def get(self, *, id: str) -> JobsGetResult: ...

jobs: JobsClient


class AuthClient:
    def session(self) -> AuthSessionResult: ...
    def feature(self, *, key: str) -> AuthFeatureResult: ...

auth: AuthClient


class SecretsClient:
    def get(self, *, name: str) -> SecretsGetResult: ...

secrets: SecretsClient


class HttpFetchClient:
    def fetch(self, *, url: str, method: str | None = ..., headers: list[list[str]] | None = ..., timeout_ms: int | None = ..., client_certificate: str | None = ..., secret_headers: list[list[str]] | None = ..., body: bytes = ...) -> tuple[HttpFetchFetchResult, bytes]: ...

http_fetch: HttpFetchClient


class CryptoClient:
    def sign_xml(self, *, certificate: str, reference_id: str, algorithm: Literal["rsa-sha1", "rsa-sha256"], body: bytes = ...) -> tuple[CryptoSignXmlResult, bytes]: ...
    def sign(self, *, key: str, algorithm: Literal["rsa-pkcs1-sha256", "rsa-pss-sha256", "ecdsa-p256-sha256", "ed25519"], body: bytes = ...) -> tuple[dict[str, Any], bytes]: ...
    def verify(self, *, key: str, algorithm: Literal["rsa-pkcs1-sha256", "rsa-pss-sha256", "ecdsa-p256-sha256", "ed25519"], signature: str, body: bytes = ...) -> CryptoVerifyResult: ...
    def certificate(self, *, certificate: str) -> CryptoCertificateResult: ...
    def hash(self, *, algorithm: Literal["sha256", "sha384", "sha512", "sha1", "md5"], body: bytes = ...) -> tuple[dict[str, Any], bytes]: ...
    def hmac(self, *, secret: str, algorithm: Literal["sha1", "sha256", "sha512"], body: bytes = ...) -> tuple[dict[str, Any], bytes]: ...
    def random(self, *, bytes: int) -> tuple[dict[str, Any], bytes]: ...

crypto: CryptoClient


class RealtimeClient:
    def publish(self, *, room: str, event: str, data: Any | None = ..., body: bytes = ...) -> RealtimePublishResult: ...
    def purge_cache(self, *, tags: list[str] | None = ..., paths: list[str] | None = ...) -> RealtimePurgeCacheResult: ...

realtime: RealtimeClient


class LogClient:
    def write(self, *, level: Literal["debug", "info", "warn", "error"], message: str, fields: dict[str, Any] | None = ...) -> LogWriteResult: ...

log: LogClient


class AppCallClient:
    def call(self, *, app: str, export: str, payload: Any | None = ..., body: bytes = ...) -> tuple[AppCallCallResult, bytes]: ...
    def registry(self) -> AppCallRegistryResult: ...

app_call: AppCallClient


class TelemetryClient:
    def capture_error(self, *, message: str, type: str, level: str | None = ..., stack: str | None = ..., fingerprint: list[str] | None = ..., tags: dict[str, Any] | None = ..., extra: dict[str, Any] | None = ...) -> TelemetryCaptureErrorResult: ...
    def event(self, *, name: str, properties: dict[str, Any] | None = ...) -> dict[str, Any]: ...
    def metric(self, *, name: str, kind: Literal["count", "gauge", "distribution"], value: float, tags: dict[str, Any] | None = ...) -> dict[str, Any]: ...
    def span(self, *, name: str, start_ago_us: int, duration_us: int, parent: str | None = ..., attributes: dict[str, Any] | None = ...) -> TelemetrySpanResult: ...

telemetry: TelemetryClient

DbInsertResult = TypedDict("DbInsertResult", {"id": str, "createdAt": str, "updatedAt": str, "data": dict[str, Any]})
DbGetIncludeItem1 = TypedDict("DbGetIncludeItem1", {"relation": str, "where": NotRequired[dict[str, Any]], "sort": NotRequired[list[dict[str, Any]]], "limit": NotRequired[int], "include": NotRequired[list[str | dict[str, Any]]], "as": NotRequired[str]})
DbGetResult0 = TypedDict("DbGetResult0", {"id": str, "createdAt": str, "updatedAt": str, "data": dict[str, Any]})
DbGetManyIncludeItem1 = TypedDict("DbGetManyIncludeItem1", {"relation": str, "where": NotRequired[dict[str, Any]], "sort": NotRequired[list[dict[str, Any]]], "limit": NotRequired[int], "include": NotRequired[list[str | dict[str, Any]]], "as": NotRequired[str]})
DbGetManyResultItem0 = TypedDict("DbGetManyResultItem0", {"id": str, "createdAt": str, "updatedAt": str, "data": dict[str, Any]})
DbQueryIncludeItem1 = TypedDict("DbQueryIncludeItem1", {"relation": str, "where": NotRequired[dict[str, Any]], "sort": NotRequired[list[dict[str, Any]]], "limit": NotRequired[int], "include": NotRequired[list[str | dict[str, Any]]], "as": NotRequired[str]})
DbQuerySortItem = TypedDict("DbQuerySortItem", {"field": str, "direction": NotRequired[str]})
DbQueryResultItemsItem = TypedDict("DbQueryResultItemsItem", {"id": str, "createdAt": str, "updatedAt": str, "data": dict[str, Any]})
DbQueryResult = TypedDict("DbQueryResult", {"items": list[DbQueryResultItemsItem], "total": NotRequired[int], "limit": int, "offset": int, "nextCursor": NotRequired[str | None]})
DbSearchIncludeItem1 = TypedDict("DbSearchIncludeItem1", {"relation": str, "where": NotRequired[dict[str, Any]], "sort": NotRequired[list[dict[str, Any]]], "limit": NotRequired[int], "include": NotRequired[list[str | dict[str, Any]]], "as": NotRequired[str]})
DbSearchResultItemsItem = TypedDict("DbSearchResultItemsItem", {"id": str, "createdAt": str, "updatedAt": str, "data": dict[str, Any]})
DbSearchResult = TypedDict("DbSearchResult", {"items": list[DbSearchResultItemsItem], "total": NotRequired[int], "limit": int, "offset": int, "nextCursor": NotRequired[str | None]})
DbAggregateMetricsItem = TypedDict("DbAggregateMetricsItem", {"function": str, "field": NotRequired[str], "expr": NotRequired[dict[str, Any]], "as": str})
DbAggregateSortItem = TypedDict("DbAggregateSortItem", {"field": str, "direction": NotRequired[str]})
DbAggregateResult = TypedDict("DbAggregateResult", {"rows": list[dict[str, Any]], "plan": NotRequired[dict[str, Any]], "nextCursor": NotRequired[str | None]})
DbVectorSearchResultItemsItem = TypedDict("DbVectorSearchResultItemsItem", {"id": str, "score": float})
DbVectorSearchResult = TypedDict("DbVectorSearchResult", {"items": list[DbVectorSearchResultItemsItem]})
DbUpdateResult = TypedDict("DbUpdateResult", {"id": str, "createdAt": str, "updatedAt": str, "data": dict[str, Any]})
DbUpsertResult = TypedDict("DbUpsertResult", {"id": str, "createdAt": str, "updatedAt": str, "data": dict[str, Any]})
DbDeleteResult = TypedDict("DbDeleteResult", {"deleted": bool})
DbBulkInsertResult = TypedDict("DbBulkInsertResult", {"count": int, "ids": list[str]})
DbBulkUpdateResult = TypedDict("DbBulkUpdateResult", {"count": int})
DbBulkDeleteResult = TypedDict("DbBulkDeleteResult", {"count": int})
DbTransactionOperationsItem = TypedDict("DbTransactionOperationsItem", {"op": str, "collection": str, "id": NotRequired[str], "data": NotRequired[dict[str, Any]], "expectedUpdatedAt": NotRequired[str], "ifUpdatedAt": NotRequired[str], "ifExists": NotRequired[bool]})
DbTransactionResultResultsItemDocument0 = TypedDict("DbTransactionResultResultsItemDocument0", {"id": str, "createdAt": str, "updatedAt": str, "data": dict[str, Any]})
DbTransactionResultResultsItem = TypedDict("DbTransactionResultResultsItem", {"op": str, "collection": str, "id": str, "missing": NotRequired[bool], "updatedAt": NotRequired[str], "document": NotRequired[DbTransactionResultResultsItemDocument0 | None]})
DbTransactionResult = TypedDict("DbTransactionResult", {"results": list[DbTransactionResultResultsItem]})
DbTenantResult = TypedDict("DbTenantResult", {"tenantId": str, "externalId": str, "database": str})
FilesPutResult = TypedDict("FilesPutResult", {"key": str, "sizeBytes": int, "sha256": str, "contentType": str, "etag": str, "updatedAt": str})
FilesGetResult = TypedDict("FilesGetResult", {"key": str, "sizeBytes": int, "sha256": str, "contentType": str, "etag": str, "updatedAt": str})
FilesHeadResult0 = TypedDict("FilesHeadResult0", {"key": str, "sizeBytes": int, "sha256": str, "contentType": str, "etag": str, "updatedAt": str})
FilesListResultItemsItem = TypedDict("FilesListResultItemsItem", {"key": str, "sizeBytes": int, "sha256": str, "contentType": str, "etag": str, "updatedAt": str})
FilesListResult = TypedDict("FilesListResult", {"items": list[FilesListResultItemsItem], "nextCursor": NotRequired[str | None]})
FilesDeleteResult = TypedDict("FilesDeleteResult", {"deleted": bool})
QueuesSendResult = TypedDict("QueuesSendResult", {"id": str, "visibleAt": NotRequired[str], "deduplicated": bool, "state": NotRequired[str]})
QueuesReceiveResultMessagesItem = TypedDict("QueuesReceiveResultMessagesItem", {"id": str, "queue": str, "payload": Any, "attempt": int, "maxAttempts": int, "enqueuedAt": str, "expiresAt": str, "lease": str, "key": NotRequired[str], "lastError": NotRequired[str]})
QueuesReceiveResult = TypedDict("QueuesReceiveResult", {"messages": list[QueuesReceiveResultMessagesItem]})
QueuesAckResult = TypedDict("QueuesAckResult", {"id": str, "acked": bool})
QueuesRetryResult = TypedDict("QueuesRetryResult", {"id": str, "retried": bool, "attempt": NotRequired[int], "visibleAt": NotRequired[str], "deadLettered": NotRequired[bool], "reason": NotRequired[str], "attempts": NotRequired[int]})
QueuesDeadLetterResult = TypedDict("QueuesDeadLetterResult", {"id": str, "deadLettered": bool, "reason": str, "attempts": int})
QueuesExtendResult = TypedDict("QueuesExtendResult", {"id": str, "lease": str, "expiresAt": str})
JobsScheduleResult = TypedDict("JobsScheduleResult", {"id": str, "dueAt": str, "deduplicated": bool})
JobsCancelResult = TypedDict("JobsCancelResult", {"id": str, "cancelled": bool, "alreadyCancelled": bool})
JobsGetResult = TypedDict("JobsGetResult", {"id": str, "export": str, "payload": Any, "dueAt": str, "state": str, "attempts": int, "maxAttempts": int, "createdAt": str, "updatedAt": str, "dedupeKey": NotRequired[str], "lastError": NotRequired[str], "finishedAt": NotRequired[str]})
AuthSessionResultUser0 = TypedDict("AuthSessionResultUser0", {"id": str, "email": NotRequired[str]})
AuthSessionResultTenant0 = TypedDict("AuthSessionResultTenant0", {"id": str, "externalId": str, "slug": NotRequired[str | None]})
AuthSessionResult = TypedDict("AuthSessionResult", {"user": NotRequired[AuthSessionResultUser0 | None], "tenant": NotRequired[AuthSessionResultTenant0 | None]})
AuthFeatureResult = TypedDict("AuthFeatureResult", {"enabled": bool})
SecretsGetResult = TypedDict("SecretsGetResult", {"value": str})
HttpFetchFetchResult = TypedDict("HttpFetchFetchResult", {"status": int, "headers": list[list[str]]})
CryptoSignXmlResult = TypedDict("CryptoSignXmlResult", {"certificateNotAfter": str})
CryptoVerifyResult = TypedDict("CryptoVerifyResult", {"valid": bool})
CryptoCertificateResult = TypedDict("CryptoCertificateResult", {"subject": str, "issuer": str, "serialNumber": str, "notBefore": str, "notAfter": str})
RealtimePublishResult = TypedDict("RealtimePublishResult", {"delivered": str})
RealtimePurgeCacheResult = TypedDict("RealtimePurgeCacheResult", {"delivered": str, "purged": int})
LogWriteResult = TypedDict("LogWriteResult", {"accepted": bool, "truncated": bool})
AppCallCallResult = TypedDict("AppCallCallResult", {"result": Any})
AppCallRegistryResultAppsItem = TypedDict("AppCallRegistryResultAppsItem", {"app": str, "mount": str, "version": str, "menu": list[dict[str, Any]], "permissions": list[dict[str, Any]], "tools": list[dict[str, Any]], "untrusted": bool})
AppCallRegistryResult = TypedDict("AppCallRegistryResult", {"apps": list[AppCallRegistryResultAppsItem], "untrusted": bool, "permissionsNote": str, "trustNote": str})
TelemetryCaptureErrorResult = TypedDict("TelemetryCaptureErrorResult", {"id": str})
TelemetrySpanResult = TypedDict("TelemetrySpanResult", {"accepted": bool})
HandleInputUploadsItem = TypedDict("HandleInputUploadsItem", {"field": str, "fileName": str, "key": str, "bucket": str, "sizeBytes": int, "sha256": str, "contentType": str})
HandleInputUser0 = TypedDict("HandleInputUser0", {"id": str, "email": NotRequired[str]})
HandleInputTenant0 = TypedDict("HandleInputTenant0", {"id": str, "externalId": str, "slug": NotRequired[str | None]})
HandleInputInstance = TypedDict("HandleInputInstance", {"id": str, "calls": NotRequired[int], "startedAt": NotRequired[str], "key": NotRequired[str]})
HandleInput = TypedDict("HandleInput", {"id": str, "method": str, "path": str, "query": str, "headers": list[list[str]], "cookies": dict[str, Any], "host": str, "scheme": str, "mount": str, "ip": str, "app": str, "version": str, "uploads": list[HandleInputUploadsItem], "fields": dict[str, Any], "time": str, "sharedAssets": dict[str, Any], "user": NotRequired[HandleInputUser0 | None], "tenant": NotRequired[HandleInputTenant0 | None], "instance": NotRequired[HandleInputInstance]})
HandleOutputCookiesItem = TypedDict("HandleOutputCookiesItem", {"name": str, "value": str, "path": NotRequired[str], "domain": NotRequired[str], "maxAge": NotRequired[int], "httpOnly": NotRequired[bool], "secure": NotRequired[bool], "sameSite": NotRequired[str]})
HandleOutput = TypedDict("HandleOutput", {"status": int, "headers": NotRequired[list[list[str]]], "cookies": NotRequired[list[HandleOutputCookiesItem]], "directive": NotRequired[dict[str, Any]]})
BeforeUploadInputUploadsItem = TypedDict("BeforeUploadInputUploadsItem", {"field": str, "fileName": str, "key": str, "bucket": str, "sizeBytes": int, "sha256": str, "contentType": str})
BeforeUploadInputUser0 = TypedDict("BeforeUploadInputUser0", {"id": str, "email": NotRequired[str]})
BeforeUploadInputTenant0 = TypedDict("BeforeUploadInputTenant0", {"id": str, "externalId": str, "slug": NotRequired[str | None]})
BeforeUploadInputInstance = TypedDict("BeforeUploadInputInstance", {"id": str, "calls": NotRequired[int], "startedAt": NotRequired[str], "key": NotRequired[str]})
BeforeUploadInput = TypedDict("BeforeUploadInput", {"id": str, "method": str, "path": str, "query": str, "headers": list[list[str]], "cookies": dict[str, Any], "host": str, "scheme": str, "mount": str, "ip": str, "app": str, "version": str, "uploads": list[BeforeUploadInputUploadsItem], "fields": dict[str, Any], "time": str, "sharedAssets": dict[str, Any], "user": NotRequired[BeforeUploadInputUser0 | None], "tenant": NotRequired[BeforeUploadInputTenant0 | None], "instance": NotRequired[BeforeUploadInputInstance]})
BeforeUploadOutputCookiesItem = TypedDict("BeforeUploadOutputCookiesItem", {"name": str, "value": str, "path": NotRequired[str], "domain": NotRequired[str], "maxAge": NotRequired[int], "httpOnly": NotRequired[bool], "secure": NotRequired[bool], "sameSite": NotRequired[str]})
BeforeUploadOutput = TypedDict("BeforeUploadOutput", {"status": int, "headers": NotRequired[list[list[str]]], "cookies": NotRequired[list[BeforeUploadOutputCookiesItem]], "directive": NotRequired[dict[str, Any]]})
OnWsConnectInputUploadsItem = TypedDict("OnWsConnectInputUploadsItem", {"field": str, "fileName": str, "key": str, "bucket": str, "sizeBytes": int, "sha256": str, "contentType": str})
OnWsConnectInputUser0 = TypedDict("OnWsConnectInputUser0", {"id": str, "email": NotRequired[str]})
OnWsConnectInputTenant0 = TypedDict("OnWsConnectInputTenant0", {"id": str, "externalId": str, "slug": NotRequired[str | None]})
OnWsConnectInputInstance = TypedDict("OnWsConnectInputInstance", {"id": str, "calls": NotRequired[int], "startedAt": NotRequired[str], "key": NotRequired[str]})
OnWsConnectInput = TypedDict("OnWsConnectInput", {"id": str, "method": str, "path": str, "query": str, "headers": list[list[str]], "cookies": dict[str, Any], "host": str, "scheme": str, "mount": str, "ip": str, "app": str, "version": str, "uploads": list[OnWsConnectInputUploadsItem], "fields": dict[str, Any], "time": str, "sharedAssets": dict[str, Any], "user": NotRequired[OnWsConnectInputUser0 | None], "tenant": NotRequired[OnWsConnectInputTenant0 | None], "instance": NotRequired[OnWsConnectInputInstance]})
OnWsConnectOutputCookiesItem = TypedDict("OnWsConnectOutputCookiesItem", {"name": str, "value": str, "path": NotRequired[str], "domain": NotRequired[str], "maxAge": NotRequired[int], "httpOnly": NotRequired[bool], "secure": NotRequired[bool], "sameSite": NotRequired[str]})
OnWsConnectOutput = TypedDict("OnWsConnectOutput", {"status": int, "headers": NotRequired[list[list[str]]], "cookies": NotRequired[list[OnWsConnectOutputCookiesItem]], "directive": NotRequired[dict[str, Any]]})
OnWsMessageInputUser0 = TypedDict("OnWsMessageInputUser0", {"id": str, "email": NotRequired[str]})
OnWsMessageInputTenant0 = TypedDict("OnWsMessageInputTenant0", {"id": str, "externalId": str, "slug": NotRequired[str | None]})
OnWsMessageInputInstance = TypedDict("OnWsMessageInputInstance", {"id": str, "calls": NotRequired[int], "startedAt": NotRequired[str], "key": NotRequired[str]})
OnWsMessageInput = TypedDict("OnWsMessageInput", {"connection": str, "rooms": list[str], "state": NotRequired[Any], "binary": bool, "user": NotRequired[OnWsMessageInputUser0 | None], "tenant": NotRequired[OnWsMessageInputTenant0 | None], "instance": NotRequired[OnWsMessageInputInstance]})
OnWsMessageOutput = TypedDict("OnWsMessageOutput", {"actions": list[dict[str, Any]], "state": NotRequired[Any], "parts": NotRequired[list[int]]})
OnWsCloseInputInstance = TypedDict("OnWsCloseInputInstance", {"id": str, "calls": NotRequired[int], "startedAt": NotRequired[str], "key": NotRequired[str]})
OnWsCloseInput = TypedDict("OnWsCloseInput", {"connection": str, "rooms": list[str], "state": NotRequired[Any], "code": int, "instance": NotRequired[OnWsCloseInputInstance]})
OnWsCloseOutput = TypedDict("OnWsCloseOutput", {"actions": NotRequired[list[dict[str, Any]]], "state": NotRequired[Any], "parts": NotRequired[list[int]]})
RenderInputChangesItem = TypedDict("RenderInputChangesItem", {"database": str, "collection": str, "id": str, "op": str})
RenderInputMessage = TypedDict("RenderInputMessage", {"event": str, "data": NotRequired[Any]})
RenderInputUser0 = TypedDict("RenderInputUser0", {"id": str, "email": NotRequired[str]})
RenderInputTenant0 = TypedDict("RenderInputTenant0", {"id": str, "externalId": str, "slug": NotRequired[str | None]})
RenderInputInstance = TypedDict("RenderInputInstance", {"id": str, "calls": NotRequired[int], "startedAt": NotRequired[str], "key": NotRequired[str]})
RenderInput = TypedDict("RenderInput", {"event": str, "changes": NotRequired[list[RenderInputChangesItem]], "message": NotRequired[RenderInputMessage], "state": NotRequired[Any], "path": str, "query": str, "version": str, "user": NotRequired[RenderInputUser0 | None], "tenant": NotRequired[RenderInputTenant0 | None], "instance": NotRequired[RenderInputInstance], "room": NotRequired[str]})
RenderOutput = TypedDict("RenderOutput", {"events": list[dict[str, Any]], "state": NotRequired[Any]})
TransformInputInstance = TypedDict("TransformInputInstance", {"id": str, "calls": NotRequired[int], "startedAt": NotRequired[str], "key": NotRequired[str]})
TransformInput = TypedDict("TransformInput", {"event": str, "data": str, "index": int, "state": NotRequired[Any], "instance": NotRequired[TransformInputInstance]})
TransformOutput = TypedDict("TransformOutput", {"events": list[dict[str, Any]], "state": NotRequired[Any], "done": NotRequired[bool]})
OnQueueMessageInputInstance = TypedDict("OnQueueMessageInputInstance", {"id": str, "calls": NotRequired[int], "startedAt": NotRequired[str], "key": NotRequired[str]})
OnQueueMessageInputTenant0 = TypedDict("OnQueueMessageInputTenant0", {"id": str, "externalId": str, "slug": NotRequired[str | None]})
OnQueueMessageInput = TypedDict("OnQueueMessageInput", {"queue": str, "id": str, "attempt": int, "payload": Any, "instance": NotRequired[OnQueueMessageInputInstance], "tenant": NotRequired[OnQueueMessageInputTenant0 | None]})
OnQueueMessageOutput = TypedDict("OnQueueMessageOutput", {"ok": NotRequired[bool]})
OnJobInputInstance = TypedDict("OnJobInputInstance", {"id": str, "calls": NotRequired[int], "startedAt": NotRequired[str], "key": NotRequired[str]})
OnJobInputTenant0 = TypedDict("OnJobInputTenant0", {"id": str, "externalId": str, "slug": NotRequired[str | None]})
OnJobInput = TypedDict("OnJobInput", {"id": str, "export": str, "attempt": int, "payload": Any, "dueAt": str, "instance": NotRequired[OnJobInputInstance], "tenant": NotRequired[OnJobInputTenant0 | None]})
OnJobOutput = TypedDict("OnJobOutput", {"ok": NotRequired[bool]})
OnCronInputTenant0 = TypedDict("OnCronInputTenant0", {"id": str, "externalId": str, "slug": NotRequired[str | None]})
OnCronInputInstance = TypedDict("OnCronInputInstance", {"id": str, "calls": NotRequired[int], "startedAt": NotRequired[str], "key": NotRequired[str]})
OnCronInput = TypedDict("OnCronInput", {"name": str, "scheduledAt": str, "attempt": int, "tenant": NotRequired[OnCronInputTenant0 | None], "instance": NotRequired[OnCronInputInstance]})
OnCronOutput = TypedDict("OnCronOutput", {"ok": NotRequired[bool]})
OnStartInputTenant0 = TypedDict("OnStartInputTenant0", {"id": str, "externalId": str, "slug": NotRequired[str | None]})
OnStartInputInstance = TypedDict("OnStartInputInstance", {"id": str, "calls": NotRequired[int], "startedAt": NotRequired[str], "key": NotRequired[str]})
OnStartInput = TypedDict("OnStartInput", {"tenant": NotRequired[OnStartInputTenant0 | None], "version": str, "instance": OnStartInputInstance})
OnStartOutput = TypedDict("OnStartOutput", {"ok": NotRequired[bool]})
OnStopInput = TypedDict("OnStopInput", {"reason": str})
OnStopOutput = TypedDict("OnStopOutput", {"ok": NotRequired[bool]})
PaymentQuoteInputUser0 = TypedDict("PaymentQuoteInputUser0", {"id": str, "email": NotRequired[str]})
PaymentQuoteInputTenant0 = TypedDict("PaymentQuoteInputTenant0", {"id": str, "externalId": str, "slug": NotRequired[str | None]})
PaymentQuoteInputInstance = TypedDict("PaymentQuoteInputInstance", {"id": str, "calls": NotRequired[int], "startedAt": NotRequired[str], "key": NotRequired[str]})
PaymentQuoteInput = TypedDict("PaymentQuoteInput", {"reference": str, "page": str, "user": NotRequired[PaymentQuoteInputUser0 | None], "tenant": NotRequired[PaymentQuoteInputTenant0 | None], "instance": NotRequired[PaymentQuoteInputInstance]})
PaymentQuoteOutput = TypedDict("PaymentQuoteOutput", {"reference": str, "amount": int, "currency": str, "title": str, "language": NotRequired[str], "status": NotRequired[int]})
PaymentConfirmInputInstance = TypedDict("PaymentConfirmInputInstance", {"id": str, "calls": NotRequired[int], "startedAt": NotRequired[str], "key": NotRequired[str]})
PaymentConfirmInputTenant0 = TypedDict("PaymentConfirmInputTenant0", {"id": str, "externalId": str, "slug": NotRequired[str | None]})
PaymentConfirmInput = TypedDict("PaymentConfirmInput", {"reference": str, "receipt": str, "amount": int, "currency": str, "mode": str, "userId": str, "page": str, "invocationId": str, "instance": NotRequired[PaymentConfirmInputInstance], "tenant": NotRequired[PaymentConfirmInputTenant0 | None]})
PaymentConfirmOutput = TypedDict("PaymentConfirmOutput", {"status": int, "reference": NotRequired[str], "receipt": NotRequired[str], "amount": NotRequired[int], "currency": NotRequired[str]})
DescribeManifestInputInstance = TypedDict("DescribeManifestInputInstance", {"id": str, "calls": NotRequired[int], "startedAt": NotRequired[str], "key": NotRequired[str]})
DescribeManifestInput = TypedDict("DescribeManifestInput", {"instance": NotRequired[DescribeManifestInputInstance]})
DescribeManifestOutput = TypedDict("DescribeManifestOutput", {"menu": NotRequired[list[dict[str, Any]]], "permissions": NotRequired[list[dict[str, Any]]], "tools": NotRequired[list[dict[str, Any]]]})
HandleToolInputCaller = TypedDict("HandleToolInputCaller", {"app": str})
HandleToolInputUser0 = TypedDict("HandleToolInputUser0", {"id": str, "email": NotRequired[str]})
HandleToolInputTenant0 = TypedDict("HandleToolInputTenant0", {"id": str, "externalId": str, "slug": NotRequired[str | None]})
HandleToolInputInstance = TypedDict("HandleToolInputInstance", {"id": str, "calls": NotRequired[int], "startedAt": NotRequired[str], "key": NotRequired[str]})
HandleToolInput = TypedDict("HandleToolInput", {"payload": Any, "caller": HandleToolInputCaller, "user": NotRequired[HandleToolInputUser0 | None], "tenant": NotRequired[HandleToolInputTenant0 | None], "instance": NotRequired[HandleToolInputInstance]})
HandleToolOutput = TypedDict("HandleToolOutput", {"result": Any})
