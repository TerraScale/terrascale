package tech.terrascale.sdk

import kotlinx.serialization.Serializable
import java.time.Instant

const val QUEUE_CODE_LEASE_LOST: String = "lease_lost"
const val MAX_QUEUE_BODY_BYTES: Int = 256 * 1024
const val MAX_QUEUE_BATCH: Int = 250
const val MAX_QUEUE_RECEIVE: Int = 100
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
)

data class QueueSendOptions(
    val delayMs: Long? = null,
    val deliverAt: String? = null,
    val deduplicationId: String? = null,
    val group: String? = null,
    val request: RequestOptions? = null,
) {
    constructor(
        delayMs: Long? = null,
        deliverAt: Instant,
        deduplicationId: String? = null,
        group: String? = null,
        request: RequestOptions? = null,
    ) : this(
        delayMs = delayMs,
        deliverAt = deliverAt.toString(),
        deduplicationId = deduplicationId,
        group = group,
        request = request,
    )
}

data class QueueBatchMessage<T>(
    val body: T,
    val delayMs: Long? = null,
    val deliverAt: String? = null,
    val deduplicationId: String? = null,
    val group: String? = null,
)

@Serializable
data class QueueSent(
    val id: String,
    val duplicate: Boolean,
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
)
