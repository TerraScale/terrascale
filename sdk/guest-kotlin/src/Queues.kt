package terrascale

import kotlinx.serialization.*
import kotlinx.serialization.json.*

@Serializable
data class QueuesSendResult(
    val id: String,
    val visibleAt: String? = null,
    val deduplicated: Boolean,
    val state: String? = null
)

fun queuesSend(database: String? = null, queue: String, payload: JsonElement? = null, delaySeconds: Double? = null, dedupeKey: String? = null): QueuesSendResult {
    val reply = call("ts_queues", "send", buildJsonObject {
        database?.let { put("database", wire.encodeToJsonElement(it)) }
        put("queue", wire.encodeToJsonElement(queue))
        payload?.let { put("payload", wire.encodeToJsonElement(it)) }
        delaySeconds?.let { put("delaySeconds", wire.encodeToJsonElement(it)) }
        dedupeKey?.let { put("dedupeKey", wire.encodeToJsonElement(it)) }
    })
    return wire.decodeFromJsonElement(reply.meta)
}

@Serializable
data class QueuesReceiveResultMessagesItem(
    val id: String,
    val queue: String,
    val payload: JsonElement,
    val attempt: Int,
    val maxAttempts: Int,
    val enqueuedAt: String,
    val expiresAt: String,
    val lease: String,
    val key: String? = null,
    val lastError: String? = null
)

@Serializable
data class QueuesReceiveResult(
    val messages: List<QueuesReceiveResultMessagesItem>
)

fun queuesReceive(database: String? = null, queue: String, max: Int? = null, leaseSeconds: Double? = null): QueuesReceiveResult {
    val reply = call("ts_queues", "receive", buildJsonObject {
        database?.let { put("database", wire.encodeToJsonElement(it)) }
        put("queue", wire.encodeToJsonElement(queue))
        max?.let { put("max", wire.encodeToJsonElement(it)) }
        leaseSeconds?.let { put("leaseSeconds", wire.encodeToJsonElement(it)) }
    })
    return wire.decodeFromJsonElement(reply.meta)
}

@Serializable
data class QueuesAckResult(
    val id: String,
    val acked: Boolean
)

fun queuesAck(database: String? = null, queue: String, id: String, lease: String): QueuesAckResult {
    val reply = call("ts_queues", "ack", buildJsonObject {
        database?.let { put("database", wire.encodeToJsonElement(it)) }
        put("queue", wire.encodeToJsonElement(queue))
        put("id", wire.encodeToJsonElement(id))
        put("lease", wire.encodeToJsonElement(lease))
    })
    return wire.decodeFromJsonElement(reply.meta)
}

@Serializable
data class QueuesRetryResult(
    val id: String,
    val retried: Boolean,
    val attempt: Int? = null,
    val visibleAt: String? = null,
    val deadLettered: Boolean? = null,
    val reason: String? = null,
    val attempts: Int? = null
)

fun queuesRetry(database: String? = null, queue: String, id: String, lease: String, delaySeconds: Double? = null, error: String? = null): QueuesRetryResult {
    val reply = call("ts_queues", "retry", buildJsonObject {
        database?.let { put("database", wire.encodeToJsonElement(it)) }
        put("queue", wire.encodeToJsonElement(queue))
        put("id", wire.encodeToJsonElement(id))
        put("lease", wire.encodeToJsonElement(lease))
        delaySeconds?.let { put("delaySeconds", wire.encodeToJsonElement(it)) }
        error?.let { put("error", wire.encodeToJsonElement(it)) }
    })
    return wire.decodeFromJsonElement(reply.meta)
}

@Serializable
data class QueuesDeadLetterResult(
    val id: String,
    val deadLettered: Boolean,
    val reason: String,
    val attempts: Int
)

fun queuesDeadLetter(database: String? = null, queue: String, id: String, lease: String, reason: String? = null): QueuesDeadLetterResult {
    val reply = call("ts_queues", "deadLetter", buildJsonObject {
        database?.let { put("database", wire.encodeToJsonElement(it)) }
        put("queue", wire.encodeToJsonElement(queue))
        put("id", wire.encodeToJsonElement(id))
        put("lease", wire.encodeToJsonElement(lease))
        reason?.let { put("reason", wire.encodeToJsonElement(it)) }
    })
    return wire.decodeFromJsonElement(reply.meta)
}

@Serializable
data class QueuesExtendResult(
    val id: String,
    val lease: String,
    val expiresAt: String
)

fun queuesExtend(database: String? = null, queue: String, id: String, lease: String, leaseSeconds: Double): QueuesExtendResult {
    val reply = call("ts_queues", "extend", buildJsonObject {
        database?.let { put("database", wire.encodeToJsonElement(it)) }
        put("queue", wire.encodeToJsonElement(queue))
        put("id", wire.encodeToJsonElement(id))
        put("lease", wire.encodeToJsonElement(lease))
        put("leaseSeconds", wire.encodeToJsonElement(leaseSeconds))
    })
    return wire.decodeFromJsonElement(reply.meta)
}
