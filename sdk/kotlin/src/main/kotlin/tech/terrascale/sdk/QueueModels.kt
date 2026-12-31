package tech.terrascale.sdk

import kotlinx.serialization.Serializable
import kotlinx.serialization.json.JsonObject
import java.time.Instant

const val QUEUE_CODE_LEASE_LOST: String = "lease_lost"
const val MAX_QUEUE_BODY_BYTES: Int = 256 * 1024
const val MAX_QUEUE_BATCH: Int = 250
const val MAX_QUEUE_RECEIVE: Int = 250
const val MAX_QUEUE_PAGE: Int = 100
const val MAX_TOPIC_BATCH: Int = 100
const val MAX_QUEUE_PRIORITY: Int = 9
const val MAX_QUEUE_EXPIRY_MS: Long = 14L * 86_400_000L
const val MAX_QUEUE_WAIT_MS: Long = 30_000L
const val MAX_QUEUE_VISIBILITY_SECONDS: Int = 3_600
const val MAX_QUEUE_ATTEMPTS: Int = 100
const val MAX_QUEUE_DELAY_MS: Long = 7L * 86_400_000L
const val MAX_QUEUE_ERROR_LENGTH: Int = 2_000
const val MAX_QUEUE_REPLAY_IDS: Int = 100
const val MAX_QUEUE_RESOURCE_NAME_LENGTH: Int = 96
const val DEFAULT_QUEUE_WAIT_MS: Long = 20_000L
const val DEFAULT_QUEUE_VISIBILITY_SECONDS: Int = 30

enum class QueueMessageState(val wireValue: String) {
    READY("ready"),
    DELAYED("delayed"),
    IN_FLIGHT("in_flight"),
    DEAD("dead"),
}

enum class QueuePurgeState(val wireValue: String) {
    READY("ready"),
    DELAYED("delayed"),
    DEAD("dead"),
}

@Serializable
data class QueueStats(
    val name: String,
    val ready: Long,
    val delayed: Long,
    val inFlight: Long,
    val dead: Long,
    val expiredLeases: Long,
    val oldestReadyAt: String? = null,
    val oldestExpiredLeaseAt: String? = null,
    val lastReceivedAt: String? = null,
    val maxAttempts: Int,
    val visibilitySeconds: Int,
    val enqueued: Long,
    val acknowledged: Long,
    val paused: Boolean = false,
    val deduplicationSeconds: Int = 86_400,
    val contentDeduplication: Boolean = false,
    val dropExpired: Boolean = false,
    val maxInFlight: Int? = null,
    val rateLimit: QueueRateLimit? = null,
    val topics: List<QueueSubscription>? = null,
    val deadReasons: Map<String, Long>? = null,
)

@Serializable
data class QueueRateLimit(
    val messages: Int,
    val seconds: Int = 1,
)

@Serializable
data class QueueSubscription(
    val topic: String,
    val filter: JsonObject? = null,
)

@Serializable
data class QueueListResponse(
    val queues: List<QueueStats>,
    val nextCursor: String? = null,
)

data class QueueListOptions(
    val limit: Int? = null,
    val cursor: String? = null,
    val request: RequestOptions? = null,
)

data class QueueConfiguration(
    val maxAttempts: Int? = null,
    val visibilitySeconds: Int? = null,
    val paused: Boolean? = null,
    val deduplicationSeconds: Int? = null,
    val contentDeduplication: Boolean? = null,
    val maxInFlight: Int? = null,
    val rateLimit: QueueRateLimit? = null,
    val dropExpired: Boolean? = null,
)

data class QueueSendOptions(
    val delayMs: Long? = null,
    val deliverAt: String? = null,
    val deduplicationId: String? = null,
    val group: String? = null,
    val request: RequestOptions? = null,
    val replaceDuplicate: Boolean = false,
    val priority: Int? = null,
    val expiresInMs: Long? = null,
    val tenant: String? = null,
) {
    constructor(
        delayMs: Long? = null,
        deliverAt: Instant,
        deduplicationId: String? = null,
        group: String? = null,
        request: RequestOptions? = null,
        tenant: String? = null,
        replaceDuplicate: Boolean = false,
        priority: Int? = null,
        expiresInMs: Long? = null,
    ) : this(
        delayMs = delayMs,
        deliverAt = deliverAt.toString(),
        deduplicationId = deduplicationId,
        group = group,
        tenant = tenant,
        replaceDuplicate = replaceDuplicate,
        priority = priority,
        expiresInMs = expiresInMs,
        request = request,
    )
}

data class QueueBatchMessage<T>(
    val body: T,
    val delayMs: Long? = null,
    val deliverAt: String? = null,
    val deduplicationId: String? = null,
    val group: String? = null,
    val replaceDuplicate: Boolean = false,
    val priority: Int? = null,
    val expiresInMs: Long? = null,
    val tenant: String? = null,
)

@Serializable
data class QueueSent(
    val id: String,
    val duplicate: Boolean,
    val replaced: String? = null,
)

@Serializable
data class QueueBatchSent(
    val messages: List<QueueSent>,
)

data class QueueReceiveOptions(
    val limit: Int? = null,
    val waitMs: Long? = null,
    val visibilitySeconds: Int? = null,
    val request: RequestOptions? = null,
)

data class QueueLeaseRef(
    val id: String,
    val lease: String,
)

@Serializable
data class QueueReleaseResponse(
    val released: Int,
    val lost: List<String> = emptyList(),
)

@Serializable
data class QueueAckBatchResponse(
    val acknowledged: Int,
    val lost: List<String> = emptyList(),
)

@Serializable
data class QueueMutation(
    val id: String,
    val expiresAt: String? = null,
)

data class QueueRetryOptions(
    val delayMs: Long? = null,
    val error: String? = null,
    val request: RequestOptions? = null,
)

data class QueueExtendOptions(
    val visibilitySeconds: Int? = null,
    val request: RequestOptions? = null,
)

data class QueueDeleteOptions(
    val force: Boolean = false,
    val request: RequestOptions? = null,
)

@Serializable
data class QueueDeletedResponse(
    val name: String,
    val deleted: Boolean,
    val deletedMessages: Long,
)

data class QueueBrowseOptions(
    val state: QueueMessageState = QueueMessageState.READY,
    val limit: Int? = null,
    val cursor: String? = null,
    val request: RequestOptions? = null,
)

data class QueueMessageInfo<T>(
    val id: String,
    val body: T,
    val state: QueueMessageState,
    val group: String? = null,
    val attempt: Int,
    val enqueuedAt: String,
    val dueAt: String? = null,
    val expiresAt: String? = null,
    val lastError: String? = null,
    val deadReason: String? = null,
    val tenant: String? = null,
)

data class QueueMessagesResponse<T>(
    val messages: List<QueueMessageInfo<T>>,
    val nextCursor: String? = null,
)

sealed interface QueueReplayRequest {
    data class Single(val id: String) : QueueReplayRequest
    data class Batch(val ids: List<String>) : QueueReplayRequest
    data object All : QueueReplayRequest
}

@Serializable
data class QueueReplayResponse(
    val replayed: Long,
    val notFound: List<String> = emptyList(),
)

@Serializable
data class QueuePurgeResponse(
    val purged: Long,
    val more: Boolean = false,
)

@Serializable
data class QueuePercentiles(
    val p50Ms: Double? = null,
    val p95Ms: Double? = null,
    val p99Ms: Double? = null,
    val samples: Long = 0L,
)

@Serializable
data class QueueMetricTotals(
    val sent: Long = 0L,
    val received: Long = 0L,
    val acknowledged: Long = 0L,
    val retried: Long = 0L,
    val leasesExpired: Long = 0L,
    val deadLettered: Long = 0L,
    val replayed: Long = 0L,
    val purged: Long = 0L,
    val bytesSent: Long = 0L,
    val waitMs: QueuePercentiles = QueuePercentiles(),
    val processMs: QueuePercentiles = QueuePercentiles(),
)

@Serializable
data class QueueMetricsSeriesPoint(
    val bucketStart: String,
    val sent: Long = 0L,
    val received: Long = 0L,
    val acknowledged: Long = 0L,
    val retried: Long = 0L,
    val leasesExpired: Long = 0L,
    val deadLettered: Long = 0L,
    val replayed: Long = 0L,
    val purged: Long = 0L,
    val bytesSent: Long = 0L,
    val ready: Long = 0L,
    val delayed: Long = 0L,
    val inFlight: Long = 0L,
    val dead: Long = 0L,
    val oldestReadyAgeMs: Long? = null,
    val lastReceivedAt: String? = null,
    val waitMs: QueuePercentiles = QueuePercentiles(),
    val processMs: QueuePercentiles = QueuePercentiles(),
)

@Serializable
data class AnalyticsNodeCoverage(
    val node: String,
    val region: String,
)

@Serializable
data class AnalyticsMissingNode(
    val node: String,
    val region: String,
    val since: String,
    val reason: String,
)

@Serializable
data class AnalyticsCoverage(
    val complete: Boolean,
    val nodes: List<AnalyticsNodeCoverage> = emptyList(),
    val missing: List<AnalyticsMissingNode> = emptyList(),
)

@Serializable
data class QueueMetricsResponse(
    val projectId: String,
    val database: String,
    val queue: String,
    val range: String,
    val observedAt: String? = null,
    val totals: QueueMetricTotals,
    val previousTotals: QueueMetricTotals,
    val series: List<QueueMetricsSeriesPoint> = emptyList(),
    val coverage: AnalyticsCoverage? = null,
)

@Serializable
data class QueueErrorGroup(
    val signature: String,
    val count: Int,
    val firstSeenAt: String,
    val lastSeenAt: String,
    val exampleMessageId: String,
    val exampleError: String? = null,
)

@Serializable
data class QueueErrorsResponse(
    val projectId: String,
    val database: String,
    val queue: String,
    val scanned: Int,
    val truncated: Boolean,
    val groups: List<QueueErrorGroup> = emptyList(),
)

enum class ProjectQueueSort(val wireValue: String) {
    PROBLEMS("problems"),
    DEPTH("depth"),
    THROUGHPUT("throughput"),
    FAILURES("failures"),
    NAME("name"),
}

data class ProjectQueueListOptions(
    val limit: Int? = null,
    val cursor: String? = null,
    val database: String? = null,
    val search: String? = null,
    val sort: ProjectQueueSort? = null,
    val request: RequestOptions? = null,
)

@Serializable
data class ProjectQueueEntry(
    val database: String,
    val name: String,
    val ready: Long = 0L,
    val delayed: Long = 0L,
    val inFlight: Long = 0L,
    val dead: Long = 0L,
    val oldestReadyAgeMs: Long? = null,
    val lastReceivedAt: String? = null,
    val sent24h: Long = 0L,
    val received24h: Long = 0L,
    val acknowledged24h: Long = 0L,
    val retried24h: Long = 0L,
    val leasesExpired24h: Long = 0L,
    val deadLettered24h: Long = 0L,
    val replayed24h: Long = 0L,
    val purged24h: Long = 0L,
    val bytesSent24h: Long = 0L,
    val waitP95Ms: Double? = null,
    val processP95Ms: Double? = null,
    val observedAt: String,
    val sentHourly24h: List<Long>? = null,
)

@Serializable
data class ProjectQueueOther(
    val sent24h: Long = 0L,
    val acknowledged24h: Long = 0L,
    val deadLettered24h: Long = 0L,
    val ready: Long = 0L,
    val delayed: Long = 0L,
    val inFlight: Long = 0L,
    val dead: Long = 0L,
)

@Serializable
data class ProjectQueuesResponse(
    val projectId: String,
    val queues: List<ProjectQueueEntry> = emptyList(),
    val nextCursor: String? = null,
    val observedAt: String? = null,
    val coverage: AnalyticsCoverage? = null,
    val other: ProjectQueueOther? = null,
)

@Serializable
data class QueueRankingItem(
    val database: String,
    val name: String,
    val sent: Long = 0L,
    val acknowledged: Long = 0L,
    val retried: Long = 0L,
    val leasesExpired: Long = 0L,
    val deadLettered: Long = 0L,
    val bytesSent: Long = 0L,
    val waitP95Ms: Double? = null,
    val processP95Ms: Double? = null,
    val ready: Long = 0L,
    val dead: Long = 0L,
)

@Serializable
data class ProjectQueueMetricsResponse(
    val projectId: String,
    val range: String,
    val database: String? = null,
    val observedAt: String? = null,
    val totals: QueueMetricTotals,
    val previousTotals: QueueMetricTotals,
    val series: List<QueueMetricsSeriesPoint> = emptyList(),
    val topByVolume: List<QueueRankingItem> = emptyList(),
    val topByFailures: List<QueueRankingItem> = emptyList(),
    val topByWaitingTime: List<QueueRankingItem> = emptyList(),
    val coverage: AnalyticsCoverage? = null,
)

enum class TransactionOpKind(val wireValue: String) {
    CREATE("Create"),
    UPDATE("Update"),
    UPSERT("Upsert"),
    DELETE("Delete"),
    ENQUEUE("Enqueue"),
    ACK("Ack"),
    CHECK("Check"),
    PUBLISH("Publish"),
}

data class TransactionOperation(
    val op: TransactionOpKind,
    val collection: String,
    val id: String? = null,
    val data: kotlinx.serialization.json.JsonElement? = null,
    val ifExists: Boolean = false,
    val ifUpdatedAt: String? = null,
) {
    init {
        if (op == TransactionOpKind.CHECK && (id.isNullOrEmpty() || ifUpdatedAt.isNullOrEmpty())) {
            throw queueInvalid("A check requires a document id and the updatedAt text of the document you read.")
        }
    }

    companion object {
        fun enqueue(
            queue: String,
            body: kotlinx.serialization.json.JsonElement,
            delayMs: Long? = null,
            deliverAt: String? = null,
            deduplicationId: String? = null,
            group: String? = null,
            replaceDuplicate: Boolean = false,
            priority: Int? = null,
            expiresInMs: Long? = null,
            tenant: String? = null,
        ): TransactionOperation = message(
            TransactionOpKind.ENQUEUE, queue, body, delayMs, deliverAt, deduplicationId, group, tenant, replaceDuplicate, priority, expiresInMs,
        )

        fun publish(
            topic: String,
            body: kotlinx.serialization.json.JsonElement,
            delayMs: Long? = null,
            deliverAt: String? = null,
            deduplicationId: String? = null,
            group: String? = null,
            replaceDuplicate: Boolean = false,
            priority: Int? = null,
            expiresInMs: Long? = null,
            tenant: String? = null,
        ): TransactionOperation = message(
            TransactionOpKind.PUBLISH, topic, body, delayMs, deliverAt, deduplicationId, group, tenant, replaceDuplicate, priority, expiresInMs,
        )

        private fun message(
            op: TransactionOpKind,
            name: String,
            body: kotlinx.serialization.json.JsonElement,
            delayMs: Long?,
            deliverAt: String?,
            deduplicationId: String?,
            group: String?,
            tenant: String?,
            replaceDuplicate: Boolean,
            priority: Int?,
            expiresInMs: Long?,
        ): TransactionOperation {
            val payload = kotlinx.serialization.json.buildJsonObject {
                put("body", body)
                if (delayMs != null) put("delayMs", kotlinx.serialization.json.JsonPrimitive(delayMs))
                if (deliverAt != null) put("deliverAt", kotlinx.serialization.json.JsonPrimitive(deliverAt))
                if (deduplicationId != null) put("deduplicationId", kotlinx.serialization.json.JsonPrimitive(deduplicationId))
                if (group != null) put("group", kotlinx.serialization.json.JsonPrimitive(group))
                if (tenant != null) put("tenant", kotlinx.serialization.json.JsonPrimitive(tenant))
                if (replaceDuplicate) put("onDuplicate", kotlinx.serialization.json.JsonPrimitive("replace"))
                if (priority != null) put("priority", kotlinx.serialization.json.JsonPrimitive(priority))
                if (expiresInMs != null) put("expiresInMs", kotlinx.serialization.json.JsonPrimitive(expiresInMs))
            }
            return TransactionOperation(op = op, collection = name, data = payload)
        }

        fun ack(
            queue: String,
            id: String,
            lease: String,
        ): TransactionOperation {
            val payload = kotlinx.serialization.json.buildJsonObject {
                put("lease", kotlinx.serialization.json.JsonPrimitive(lease))
            }
            return TransactionOperation(op = TransactionOpKind.ACK, collection = queue, id = id, data = payload)
        }

        fun check(
            collection: String,
            id: String,
            ifUpdatedAt: String,
        ): TransactionOperation = TransactionOperation(
            op = TransactionOpKind.CHECK,
            collection = collection,
            id = id,
            ifUpdatedAt = ifUpdatedAt,
        )
    }
}

@Serializable
data class TransactionResultItem(
    val op: String,
    val collection: String,
    val id: String,
    val document: StoredDocument<kotlinx.serialization.json.JsonObject>? = null,
    val missing: Boolean = false,
    val updatedAt: String? = null,
)

@Serializable
data class TransactionResponse(
    val results: List<TransactionResultItem> = emptyList(),
)

@Serializable
data class QueueImportResult(
    val queues: Long,
    val messagesImported: Long,
    val messagesSkipped: Long,
    val dedupKeysImported: Long,
    val dedupKeysSkipped: Long,
)
