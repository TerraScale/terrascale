package tech.terrascale.sdk

import kotlinx.serialization.KSerializer
import kotlinx.serialization.Serializable
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.buildJsonObject
import java.nio.charset.StandardCharsets

@Serializable
data class TopicSubscriber(
    val queue: String,
    val filter: JsonObject? = null,
)

@Serializable
data class QueueTopic(
    val topic: String,
    val queues: List<TopicSubscriber> = emptyList(),
)

@Serializable
data class TopicDelivery(
    val queue: String,
    val id: String,
    val duplicate: Boolean = false,
)

@Serializable
data class TopicPublished(
    val queues: List<TopicDelivery> = emptyList(),
)

@Serializable
private data class TopicBatchPublished(
    val messages: List<TopicPublished> = emptyList(),
)

@Serializable
private data class TopicList(
    val topics: List<QueueTopic> = emptyList(),
)

class TopicHandle<T> internal constructor(
    private val transport: TerraScaleTransport,
    projectId: String?,
    database: String,
    val name: String,
    private val serializer: KSerializer<T>,
) {
    private val path: String = topicPath(projectId, database, name)

    suspend fun get(options: RequestOptions? = null): QueueTopic =
        transport.sendJson(method = "GET", path = path, options = options, deserializer = QueueTopic.serializer())

    suspend fun publish(body: T, options: QueueSendOptions? = null): TopicPublished {
        val sb = StringBuilder(96)
        append(sb, body, options)
        return transport.sendJsonBytes(
            method = "POST",
            path = "$path/publish",
            bodyBytes = sb.toString().toByteArray(StandardCharsets.UTF_8),
            idempotent = options?.deduplicationId != null && !options.replaceDuplicate,
            options = options?.request,
            deserializer = TopicPublished.serializer(),
        )
    }

    suspend fun publishBatch(messages: List<QueueBatchMessage<T>>, options: RequestOptions? = null): List<TopicPublished> {
        if (messages.isEmpty() || messages.size > MAX_TOPIC_BATCH) {
            throw queueInvalid("A topic batch holds 1 to $MAX_TOPIC_BATCH messages.")
        }
        val sb = StringBuilder(messages.size * 64 + 16)
        sb.append("{\"messages\":[")
        messages.forEachIndexed { index, message ->
            if (index > 0) sb.append(',')
            val send = QueueSendOptions(
                delayMs = message.delayMs,
                deliverAt = message.deliverAt,
                deduplicationId = message.deduplicationId,
                group = message.group,
                tenant = message.tenant,
                replaceDuplicate = message.replaceDuplicate,
                priority = message.priority,
                expiresInMs = message.expiresInMs,
            )
            append(sb, message.body, send)
        }
        sb.append("]}")
        return transport.sendJsonBytes(
            method = "POST",
            path = "$path/batch",
            bodyBytes = sb.toString().toByteArray(StandardCharsets.UTF_8),
            idempotent = false,
            options = options,
            deserializer = TopicBatchPublished.serializer(),
        ).messages
    }

    suspend fun subscribe(queue: String, filter: JsonObject? = null, options: RequestOptions? = null): QueueStats {
        val body = buildJsonObject { if (filter != null) put("filter", filter) }
        return transport.sendJsonBytes(
            method = "PUT",
            path = queuePath(queue),
            bodyBytes = body.toString().toByteArray(StandardCharsets.UTF_8),
            idempotent = true,
            options = options,
            deserializer = QueueStats.serializer(),
        )
    }

    suspend fun unsubscribe(queue: String, options: RequestOptions? = null): QueueStats =
        transport.sendJson(method = "DELETE", path = queuePath(queue), options = options, deserializer = QueueStats.serializer())

    private fun append(sb: StringBuilder, body: T, options: QueueSendOptions?) = appendQueueSendObject(
        sb = sb,
        json = transport.json,
        serializer = serializer,
        body = body,
        delayMs = options?.delayMs,
        deliverAt = options?.deliverAt,
        deduplicationId = options?.deduplicationId,
        group = options?.group,
        tenant = options?.tenant,
        replaceDuplicate = options?.replaceDuplicate ?: false,
        priority = options?.priority,
        expiresInMs = options?.expiresInMs,
    )

    private fun queuePath(queue: String): String {
        validateQueueName(queue)
        return "$path/queues/$queue"
    }
}

internal suspend fun listTopicsRequest(
    transport: TerraScaleTransport,
    projectId: String?,
    database: String,
    options: RequestOptions?,
): List<QueueTopic> = transport.sendJson(
    method = "GET",
    path = buildScopedPath(projectId, "databases", database, "topics"),
    options = options,
    deserializer = TopicList.serializer(),
).topics

private fun topicPath(projectId: String?, database: String, name: String): String {
    validateQueueName(name)
    return buildScopedPath(projectId, "databases", database, "topics", name)
}
