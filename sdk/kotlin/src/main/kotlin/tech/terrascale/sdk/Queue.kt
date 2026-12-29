package tech.terrascale.sdk

import kotlinx.serialization.KSerializer
import kotlinx.serialization.Serializable
import kotlinx.serialization.SerializationException
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonObject
import java.time.Instant

private const val RECEIVE_TIMEOUT_MARGIN_MS: Long = 10_000L

class QueueMessage<T> internal constructor(
    private val queue: QueueHandle<T>,
    val id: String,
    val lease: String,
    val body: T,
    val group: String?,
    val attempt: Int,
    val enqueuedAt: String,
    val expiresAt: String,
) {
    val ref: QueueLeaseRef get() = QueueLeaseRef(id, lease)

    suspend fun ack(options: RequestOptions? = null): QueueMutation = queue.ack(id, lease, options)

    suspend fun retry(options: QueueRetryOptions? = null): QueueMutation = queue.retry(id, lease, options)

    suspend fun extend(options: QueueExtendOptions? = null): QueueMutation = queue.extend(id, lease, options)
}

@Serializable
private data class RawQueueDelivery(
    val id: String,
    val body: JsonElement,
    val group: String? = null,
    val attempt: Int,
    val enqueuedAt: String,
    val lease: String,
    val expiresAt: String,
)

@Serializable
private data class RawQueueReceiveResponse(
    val messages: List<RawQueueDelivery>,
)

@Serializable
private data class RawQueueMessageInfo(
    val id: String,
    val body: JsonElement,
    val state: String,
    val group: String? = null,
    val attempt: Int,
    val enqueuedAt: String,
    val dueAt: String? = null,
    val expiresAt: String? = null,
    val lastError: String? = null,
    val deadReason: String? = null,
)

@Serializable
private data class RawQueueMessagesResponse(
    val messages: List<RawQueueMessageInfo>,
    val nextCursor: String? = null,
)

class QueueHandle<T> internal constructor(
    private val transport: TerraScaleTransport,
    val projectId: String?,
    val database: String,
    val name: String,
    private val serializer: KSerializer<T>,
) {
    private val basePath: String = buildQueueBasePath(projectId, database, name)
    private val sendPath: String = "$basePath/send"
    private val batchPath: String = "$basePath/batch"
    private val receivePath: String = "$basePath/receive"
    private val ackPath: String = "$basePath/ack"
    private val ackBatchPath: String = "$basePath/ack/batch"
    private val retryPath: String = "$basePath/retry"
    private val extendPath: String = "$basePath/extend"
    private val messagesPath: String = "$basePath/messages"
    private val replayPath: String = "$basePath/replay"
    private val purgePath: String = "$basePath/purge"
    private val isJsonElement: Boolean = serializer === JsonElement.serializer()
    private val isJsonObject: Boolean = serializer === JsonObject.serializer()

    suspend fun get(options: RequestOptions? = null): QueueStats {
        return transport.sendJson(
            method = "GET",
            path = basePath,
            options = options,
            deserializer = QueueStats.serializer(),
        )
    }

    suspend fun send(body: T, options: QueueSendOptions? = null): QueueSent {
        val sb = StringBuilder(96)
        appendQueueSendObject(
            sb = sb,
            json = transport.json,
            serializer = serializer,
            body = body,
            delayMs = options?.delayMs,
            deliverAt = options?.deliverAt,
            deduplicationId = options?.deduplicationId,
            group = options?.group,
        )
        return transport.sendJson(
            method = "POST",
            path = sendPath,
            bodyText = sb.toString(),
            idempotent = options?.deduplicationId != null,
            options = options?.request,
            deserializer = QueueSent.serializer(),
        )
    }

    suspend fun sendBatch(messages: List<QueueBatchMessage<T>>, options: RequestOptions? = null): List<QueueSent> {
        if (messages.isEmpty() || messages.size > MAX_QUEUE_BATCH) {
            throw queueInvalid("A queue batch holds 1 to $MAX_QUEUE_BATCH messages.")
        }
        val sb = StringBuilder(messages.size * 64 + 16)
        sb.append("{\"messages\":[")
        var idempotent = true
        for (i in messages.indices) {
            if (i > 0) sb.append(',')
            val msg = messages[i]
            if (msg.deduplicationId == null) idempotent = false
            appendQueueSendObject(
                sb = sb,
                json = transport.json,
                serializer = serializer,
                body = msg.body,
                delayMs = msg.delayMs,
                deliverAt = msg.deliverAt,
                deduplicationId = msg.deduplicationId,
                group = msg.group,
            )
        }
        sb.append("]}")
        val response = transport.sendJson(
            method = "POST",
            path = batchPath,
            bodyText = sb.toString(),
            idempotent = idempotent,
            options = options,
            deserializer = QueueBatchSent.serializer(),
        )
        return response.messages
    }

    suspend fun receive(options: QueueReceiveOptions? = null): List<QueueMessage<T>> {
        val limit = options?.limit
        val waitMs = options?.waitMs
        val visibilitySeconds = options?.visibilitySeconds
        requireIntInRange("limit", limit, 1, MAX_QUEUE_RECEIVE)
        requireLongInRange("waitMs", waitMs, 0L, MAX_QUEUE_WAIT_MS)
        requireIntInRange("visibilitySeconds", visibilitySeconds, 1, MAX_QUEUE_VISIBILITY_SECONDS)
        val bodyText = buildReceiveBody(limit, waitMs, visibilitySeconds)
        val requestOptions = if (waitMs != null && waitMs > 0L && options.request?.timeoutMs == null) {
            RequestOptions(
                timeoutMs = waitMs + RECEIVE_TIMEOUT_MARGIN_MS,
                maxAttempts = options.request?.maxAttempts,
                headers = options.request?.headers,
            )
        } else {
            options?.request
        }
        val raw = transport.sendJson(
            method = "POST",
            path = receivePath,
            bodyText = bodyText,
            options = requestOptions,
            deserializer = RawQueueReceiveResponse.serializer(),
        )
        if (raw.messages.isEmpty()) {
            return emptyList()
        }
        val result = ArrayList<QueueMessage<T>>(raw.messages.size)
        for (item in raw.messages) {
            result.add(
                QueueMessage(
                    queue = this,
                    id = item.id,
                    lease = item.lease,
                    body = decodeBody(item.body),
                    group = item.group,
                    attempt = item.attempt,
                    enqueuedAt = item.enqueuedAt,
                    expiresAt = item.expiresAt,
                ),
            )
        }
        return result
    }

    suspend fun ack(message: QueueLeaseRef, options: RequestOptions? = null): QueueMutation {
        return ack(message.id, message.lease, options)
    }

    suspend fun ack(id: String, lease: String, options: RequestOptions? = null): QueueMutation {
        requireLease(id, lease)
        val bodyText = buildLeaseBody(id, lease, null, null, null)
        return transport.sendJson(
            method = "POST",
            path = ackPath,
            bodyText = bodyText,
            options = options,
            deserializer = QueueMutation.serializer(),
        )
    }

    suspend fun ackBatch(messages: List<QueueLeaseRef>, options: RequestOptions? = null): QueueAckBatchResponse {
        if (messages.isEmpty() || messages.size > MAX_QUEUE_BATCH) {
            throw queueInvalid("ackBatch holds 1 to $MAX_QUEUE_BATCH messages.")
        }
        val sb = StringBuilder(messages.size * 80 + 16)
        sb.append("{\"messages\":[")
        for (i in messages.indices) {
            if (i > 0) sb.append(',')
            val msg = messages[i]
            requireLease(msg.id, msg.lease)
            sb.append("{\"id\":")
            appendJsonString(sb, msg.id)
            sb.append(",\"lease\":")
            appendJsonString(sb, msg.lease)
            sb.append('}')
        }
        sb.append("]}")
        return transport.sendJson(
            method = "POST",
            path = ackBatchPath,
            bodyText = sb.toString(),
            options = options,
            deserializer = QueueAckBatchResponse.serializer(),
        )
    }

    suspend fun retry(message: QueueLeaseRef, options: QueueRetryOptions? = null): QueueMutation {
        return retry(message.id, message.lease, options)
    }

    suspend fun retry(id: String, lease: String, options: QueueRetryOptions? = null): QueueMutation {
        requireLease(id, lease)
        val delayMs = options?.delayMs
        if (delayMs != null && delayMs < 0L) {
            throw queueInvalid("delayMs must be a non-negative integer.")
        }
        val error = options?.error
        if (error != null && error.length > MAX_QUEUE_ERROR_LENGTH) {
            throw queueInvalid("error must be at most $MAX_QUEUE_ERROR_LENGTH characters.")
        }
        val bodyText = buildLeaseBody(id, lease, delayMs, null, error)
        return transport.sendJson(
            method = "POST",
            path = retryPath,
            bodyText = bodyText,
            options = options?.request,
            deserializer = QueueMutation.serializer(),
        )
    }

    suspend fun extend(message: QueueLeaseRef, options: QueueExtendOptions? = null): QueueMutation {
        return extend(message.id, message.lease, options)
    }

    suspend fun extend(id: String, lease: String, options: QueueExtendOptions? = null): QueueMutation {
        requireLease(id, lease)
        val seconds = options?.visibilitySeconds
        requireIntInRange("visibilitySeconds", seconds, 1, MAX_QUEUE_VISIBILITY_SECONDS)
        val bodyText = buildLeaseBody(id, lease, null, seconds, null)
        return transport.sendJson(
            method = "POST",
            path = extendPath,
            bodyText = bodyText,
            options = options?.request,
            deserializer = QueueMutation.serializer(),
        )
    }

    suspend fun configure(configuration: QueueConfiguration, options: RequestOptions? = null): QueueStats {
        requireIntInRange("maxAttempts", configuration.maxAttempts, 1, MAX_QUEUE_ATTEMPTS)
        requireIntInRange("visibilitySeconds", configuration.visibilitySeconds, 1, MAX_QUEUE_VISIBILITY_SECONDS)
        val sb = StringBuilder(48)
        sb.append('{')
        var first = true
        if (configuration.maxAttempts != null) {
            sb.append("\"maxAttempts\":").append(configuration.maxAttempts)
            first = false
        }
        if (configuration.visibilitySeconds != null) {
            if (!first) sb.append(',')
            sb.append("\"visibilitySeconds\":").append(configuration.visibilitySeconds)
        }
        sb.append('}')
        return transport.sendJson(
            method = "PATCH",
            path = basePath,
            bodyText = sb.toString(),
            idempotent = true,
            options = options,
            deserializer = QueueStats.serializer(),
        )
    }

    suspend fun delete(options: QueueDeleteOptions? = null): QueueDeletedResponse {
        val query = if (options?.force == true) listOf("force" to "true") else emptyList()
        return transport.sendJson(
            method = "DELETE",
            path = basePath,
            query = query,
            idempotent = true,
            options = options?.request,
            deserializer = QueueDeletedResponse.serializer(),
        )
    }

    suspend fun listMessages(options: QueueBrowseOptions? = null): QueueMessagesResponse<T> {
        val state = options?.state ?: QueueMessageState.READY
        requireIntInRange("limit", options?.limit, 1, MAX_QUEUE_RECEIVE)
        val query = ArrayList<Pair<String, String>>(3)
        query.add("state" to state.wireValue)
        if (options?.limit != null) {
            query.add("limit" to options.limit.toString())
        }
        if (!options?.cursor.isNullOrEmpty()) {
            query.add("cursor" to options!!.cursor!!)
        }
        val raw = transport.sendJson(
            method = "GET",
            path = messagesPath,
            query = query,
            options = options?.request,
            deserializer = RawQueueMessagesResponse.serializer(),
        )
        val items = raw.messages.map { info ->
            QueueMessageInfo(
                id = info.id,
                body = decodeBody(info.body),
                state = parseMessageState(info.state),
                group = info.group,
                attempt = info.attempt,
                enqueuedAt = info.enqueuedAt,
                dueAt = info.dueAt,
                expiresAt = info.expiresAt,
                lastError = info.lastError,
                deadReason = info.deadReason,
            )
        }
        return QueueMessagesResponse(messages = items, nextCursor = raw.nextCursor)
    }

    suspend fun getMessage(id: String, options: RequestOptions? = null): QueueMessageInfo<T> {
        if (id.isEmpty()) {
            throw queueInvalid("Message id must not be empty.")
        }
        val raw = transport.sendJson(
            method = "GET",
            path = appendPathSegment(messagesPath, id),
            options = options,
            deserializer = RawQueueMessageInfo.serializer(),
        )
        return QueueMessageInfo(
            id = raw.id,
            body = decodeBody(raw.body),
            state = parseMessageState(raw.state),
            group = raw.group,
            attempt = raw.attempt,
            enqueuedAt = raw.enqueuedAt,
            dueAt = raw.dueAt,
            expiresAt = raw.expiresAt,
            lastError = raw.lastError,
            deadReason = raw.deadReason,
        )
    }

    suspend fun replay(id: String, options: RequestOptions? = null): QueueReplayResponse {
        return replay(QueueReplayRequest.Single(id), options)
    }

    suspend fun replay(request: QueueReplayRequest, options: RequestOptions? = null): QueueReplayResponse {
        val bodyText = when (request) {
            is QueueReplayRequest.Single -> {
                if (request.id.isEmpty()) {
                    throw queueInvalid("Message id must not be empty.")
                }
                val sb = StringBuilder(request.id.length + 16)
                sb.append("{\"id\":")
                appendJsonString(sb, request.id)
                sb.append('}')
                sb.toString()
            }
            is QueueReplayRequest.Batch -> {
                if (request.ids.isEmpty() || request.ids.size > MAX_QUEUE_REPLAY_IDS) {
                    throw queueInvalid("ids must contain 1 to $MAX_QUEUE_REPLAY_IDS message IDs.")
                }
                val sb = StringBuilder(request.ids.size * 32 + 16)
                sb.append("{\"ids\":[")
                for (i in request.ids.indices) {
                    if (i > 0) sb.append(',')
                    appendJsonString(sb, request.ids[i])
                }
                sb.append("]}")
                sb.toString()
            }
            QueueReplayRequest.All -> "{\"all\":true}"
        }
        return transport.sendJson(
            method = "POST",
            path = replayPath,
            bodyText = bodyText,
            options = options,
            deserializer = QueueReplayResponse.serializer(),
        )
    }

    suspend fun purge(state: QueuePurgeState, options: RequestOptions? = null): QueuePurgeResponse {
        val bodyText = "{\"state\":\"${state.wireValue}\"}"
        return transport.sendJson(
            method = "POST",
            path = purgePath,
            bodyText = bodyText,
            options = options,
            deserializer = QueuePurgeResponse.serializer(),
        )
    }

    suspend fun consume(
        options: QueueConsumeOptions = QueueConsumeOptions(),
        handler: suspend (QueueMessage<T>) -> QueueDecision,
    ): QueueConsumeSummary {
        return consumeQueue(this, options, handler)
    }

    suspend fun consumeUnit(
        options: QueueConsumeOptions = QueueConsumeOptions(),
        handler: suspend (QueueMessage<T>) -> Unit,
    ): QueueConsumeSummary {
        return consumeQueue(this, options) { message ->
            handler(message)
            QueueDecision.Ack
        }
    }

    @Suppress("UNCHECKED_CAST")
    private fun decodeBody(element: JsonElement): T {
        if (isJsonElement) {
            return element as T
        }
        if (isJsonObject && element is JsonObject) {
            return element as T
        }
        return try {
            transport.json.decodeFromJsonElement(serializer, element)
        } catch (cause: SerializationException) {
            throw TerraScaleError(
                kind = TerraScaleErrorKind.PARSE,
                code = "invalid_json",
                message = "Failed to decode queue message body: ${cause.message ?: cause}",
                cause = cause,
            )
        }
    }
}

internal suspend fun listQueuesRequest(
    transport: TerraScaleTransport,
    projectId: String?,
    database: String,
    options: QueueListOptions?,
): QueueListResponse {
    requireIntInRange("limit", options?.limit, 1, MAX_QUEUE_RECEIVE)
    val query = ArrayList<Pair<String, String>>(2)
    if (options?.limit != null) {
        query.add("limit" to options.limit.toString())
    }
    if (!options?.cursor.isNullOrEmpty()) {
        query.add("cursor" to options!!.cursor!!)
    }
    val path = buildScopedPath(projectId, "databases", database, "queues")
    return transport.sendJson(
        method = "GET",
        path = path,
        query = query,
        options = options?.request,
        deserializer = QueueListResponse.serializer(),
    )
}

internal fun validateQueueName(name: String) {
    if (name.isEmpty() || name.length > MAX_QUEUE_RESOURCE_NAME_LENGTH) {
        throw queueInvalid("Queue names must be 1 to $MAX_QUEUE_RESOURCE_NAME_LENGTH characters.", "invalid_name")
    }
    for (i in 0 until name.length) {
        val c = name[i]
        val valid = (c in 'a'..'z') || (c in 'A'..'Z') || (c in '0'..'9') || c == '_' || c == ':' || c == '-'
        if (!valid) {
            throw queueInvalid("Invalid queue name '$name': use 1 to $MAX_QUEUE_RESOURCE_NAME_LENGTH letters, digits, '_', ':' or '-'.", "invalid_name")
        }
    }
}

private fun buildQueueBasePath(projectId: String?, database: String, name: String): String {
    validateQueueName(name)
    return buildScopedPath(projectId, "databases", database, "queues", name)
}

private fun <T> appendQueueSendObject(
    sb: StringBuilder,
    json: Json,
    serializer: KSerializer<T>,
    body: T,
    delayMs: Long?,
    deliverAt: String?,
    deduplicationId: String?,
    group: String?,
) {
    val bodyJson = try {
        json.encodeToString(serializer, body)
    } catch (cause: SerializationException) {
        throw queueInvalid("Queue message body could not be encoded as JSON: ${cause.message ?: cause}", "invalid_document")
    } catch (cause: IllegalArgumentException) {
        throw queueInvalid("Queue message body could not be encoded as JSON: ${cause.message ?: cause}", "invalid_document")
    }
    val size = utf8ByteLength(bodyJson)
    if (size > MAX_QUEUE_BODY_BYTES) {
        throw TerraScaleError(
            kind = TerraScaleErrorKind.INVALID,
            code = "payload_too_large",
            message = "Queue message body is $size bytes; the limit is $MAX_QUEUE_BODY_BYTES.",
        )
    }
    if (delayMs != null && (delayMs < 0L || delayMs > MAX_QUEUE_DELAY_MS)) {
        throw queueInvalid("delayMs must be an integer from 0 to $MAX_QUEUE_DELAY_MS.")
    }
    if (delayMs != null && deliverAt != null) {
        throw queueInvalid("Pass delayMs or deliverAt, not both.")
    }
    val normalizedDeliverAt = if (deliverAt != null) {
        try {
            Instant.parse(deliverAt).toString()
        } catch (_: Exception) {
            throw queueInvalid("deliverAt must be a valid ISO-8601 timestamp.")
        }
    } else {
        null
    }
    if (deduplicationId != null && deduplicationId.isEmpty()) {
        throw queueInvalid("deduplicationId must not be empty.")
    }
    if (group != null && group.isEmpty()) {
        throw queueInvalid("group must not be empty.")
    }
    sb.append("{\"body\":").append(bodyJson)
    if (delayMs != null) {
        sb.append(",\"delayMs\":").append(delayMs)
    }
    if (normalizedDeliverAt != null) {
        sb.append(",\"deliverAt\":")
        appendJsonString(sb, normalizedDeliverAt)
    }
    if (deduplicationId != null) {
        sb.append(",\"deduplicationId\":")
        appendJsonString(sb, deduplicationId)
    }
    if (group != null) {
        sb.append(",\"group\":")
        appendJsonString(sb, group)
    }
    sb.append('}')
}

private fun utf8ByteLength(text: String): Int {
    var bytes = 0
    var i = 0
    val len = text.length
    while (i < len) {
        val code = text[i].code
        when {
            code < 0x80 -> bytes += 1
            code < 0x800 -> bytes += 2
            code in 0xD800..0xDBFF && i + 1 < len -> {
                bytes += 4
                i++
            }
            else -> bytes += 3
        }
        i++
    }
    return bytes
}

private fun buildReceiveBody(limit: Int?, waitMs: Long?, visibilitySeconds: Int?): String {
    if (limit == null && waitMs == null && visibilitySeconds == null) {
        return "{}"
    }
    val sb = StringBuilder(48)
    sb.append('{')
    var first = true
    if (limit != null) {
        sb.append("\"limit\":").append(limit)
        first = false
    }
    if (waitMs != null) {
        if (!first) sb.append(',')
        sb.append("\"waitMs\":").append(waitMs)
        first = false
    }
    if (visibilitySeconds != null) {
        if (!first) sb.append(',')
        sb.append("\"visibilitySeconds\":").append(visibilitySeconds)
    }
    sb.append('}')
    return sb.toString()
}

private fun buildLeaseBody(id: String, lease: String, delayMs: Long?, visibilitySeconds: Int?, error: String?): String {
    val sb = StringBuilder(id.length + lease.length + 48)
    sb.append("{\"id\":")
    appendJsonString(sb, id)
    sb.append(",\"lease\":")
    appendJsonString(sb, lease)
    if (delayMs != null) {
        sb.append(",\"delayMs\":").append(delayMs)
    }
    if (visibilitySeconds != null) {
        sb.append(",\"visibilitySeconds\":").append(visibilitySeconds)
    }
    if (error != null) {
        sb.append(",\"error\":")
        appendJsonString(sb, error)
    }
    sb.append('}')
    return sb.toString()
}

internal fun appendJsonString(sb: StringBuilder, value: String) {
    sb.append('"')
    for (i in 0 until value.length) {
        val c = value[i]
        when {
            c == '"' -> sb.append("\\\"")
            c == '\\' -> sb.append("\\\\")
            c == '\b' -> sb.append("\\b")
            c == '\u000C' -> sb.append("\\f")
            c == '\n' -> sb.append("\\n")
            c == '\r' -> sb.append("\\r")
            c == '\t' -> sb.append("\\t")
            c < ' ' -> {
                val hex = c.code.toString(16).padStart(4, '0')
                sb.append("\\u").append(hex)
            }
            else -> sb.append(c)
        }
    }
    sb.append('"')
}

private fun requireLease(id: String, lease: String) {
    if (id.isEmpty() || lease.isEmpty()) {
        throw queueInvalid("A queue message id and lease are required.")
    }
}

internal fun requireIntInRange(name: String, value: Int?, min: Int, max: Int) {
    if (value != null && (value < min || value > max)) {
        throw queueInvalid("$name must be an integer from $min to $max.")
    }
}

internal fun requireLongInRange(name: String, value: Long?, min: Long, max: Long) {
    if (value != null && (value < min || value > max)) {
        throw queueInvalid("$name must be an integer from $min to $max.")
    }
}

private fun parseMessageState(wire: String): QueueMessageState {
    return when (wire) {
        "ready" -> QueueMessageState.READY
        "delayed" -> QueueMessageState.DELAYED
        "in_flight" -> QueueMessageState.IN_FLIGHT
        "dead" -> QueueMessageState.DEAD
        else -> throw TerraScaleError(
            kind = TerraScaleErrorKind.PARSE,
            code = "parse_error",
            message = "Unknown queue message state: $wire",
        )
    }
}

internal fun queueInvalid(message: String, code: String = "validation_error"): TerraScaleError {
    return TerraScaleError(
        kind = TerraScaleErrorKind.INVALID,
        code = code,
        message = message,
    )
}
