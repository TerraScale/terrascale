package tech.terrascale.sdk

import kotlinx.serialization.KSerializer
import kotlinx.serialization.Serializable
import kotlinx.serialization.SerializationException
import kotlinx.serialization.json.Json
import java.nio.charset.StandardCharsets
import java.time.OffsetDateTime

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
    val tenant: String? = null,
) {
    val ref: QueueLeaseRef get() = QueueLeaseRef(id, lease)

    suspend fun ack(options: RequestOptions? = null): QueueMutation = queue.ack(id, lease, options)

    suspend fun retry(options: QueueRetryOptions? = null): QueueMutation = queue.retry(id, lease, options)

    suspend fun extend(options: QueueExtendOptions? = null): QueueMutation = queue.extend(id, lease, options)
}

@Serializable
private data class RawQueueDelivery<T>(
    val id: String,
    val body: T,
    val group: String? = null,
    val attempt: Int,
    val enqueuedAt: String,
    val lease: String,
    val expiresAt: String,
    val tenant: String? = null,
)

@Serializable
private data class RawQueueReceiveResponse<T>(
    val messages: List<RawQueueDelivery<T>>,
    val acknowledged: Int = 0,
    val lost: List<String> = emptyList(),
)

class QueueExchange<T> internal constructor(
    val messages: List<QueueMessage<T>>,
    val acknowledged: Int,
    val lost: List<String>,
)

@Serializable
private data class RawQueueMessageInfo<T>(
    val id: String,
    val body: T,
    val state: String,
    val group: String? = null,
    val attempt: Int,
    val enqueuedAt: String,
    val dueAt: String? = null,
    val expiresAt: String? = null,
    val lastError: String? = null,
    val deadReason: String? = null,
    val tenant: String? = null,
)

@Serializable
private data class RawQueueMessagesResponse<T>(
    val messages: List<RawQueueMessageInfo<T>>,
    val nextCursor: String? = null,
)

class QueueHandle<T> internal constructor(
    private val transport: TerraScaleTransport,
    val projectId: String?,
    val database: String,
    val name: String,
    private val serializer: KSerializer<T>,
    autoBatch: Boolean = true,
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
    private val metricsPath: String = "$basePath/metrics"
    private val errorsPath: String = "$basePath/errors"
    private val receiveResponseSerializer: KSerializer<RawQueueReceiveResponse<T>> =
        RawQueueReceiveResponse.serializer(serializer)
    private val messagesResponseSerializer: KSerializer<RawQueueMessagesResponse<T>> =
        RawQueueMessagesResponse.serializer(serializer)
    private val messageInfoSerializer: KSerializer<RawQueueMessageInfo<T>> =
        RawQueueMessageInfo.serializer(serializer)
    private val useAutoBatch: Boolean = transport.autoBatch && autoBatch

    suspend fun getWithDeadReasons(options: RequestOptions? = null): QueueStats {
        return transport.sendJson(
            method = "GET",
            path = basePath,
            query = listOf("deadReasons" to "true"),
            options = options,
            deserializer = QueueStats.serializer(),
        )
    }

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
            tenant = options?.tenant,
            replaceDuplicate = options?.replaceDuplicate ?: false,
            priority = options?.priority,
            expiresInMs = options?.expiresInMs,
        )
        val payloadBytes = sb.toString().toByteArray(StandardCharsets.UTF_8)
        val idempotent = options?.deduplicationId != null && !options.replaceDuplicate
        val reqOpts = options?.request
        if (useAutoBatch && !hasCustomRequestOptions(reqOpts) && payloadBytes.size <= MAX_AUTO_BATCH_BYTES) {
            val credential = transport.resolveBatchCredential()
            return transport.queueBatchers.enqueueSend(
                transport = transport,
                queuePath = basePath,
                payloadBytes = payloadBytes,
                idempotent = idempotent,
                credential = credential,
            )
        }
        return transport.sendJsonBytes(
            method = "POST",
            path = sendPath,
            bodyBytes = payloadBytes,
            idempotent = idempotent,
            options = reqOpts,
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
            if (msg.deduplicationId == null || msg.replaceDuplicate) idempotent = false
            appendQueueSendObject(
                sb = sb,
                json = transport.json,
                serializer = serializer,
                body = msg.body,
                delayMs = msg.delayMs,
                deliverAt = msg.deliverAt,
                deduplicationId = msg.deduplicationId,
                group = msg.group,
                tenant = msg.tenant,
                replaceDuplicate = msg.replaceDuplicate,
                priority = msg.priority,
                expiresInMs = msg.expiresInMs,
            )
        }
        sb.append("]}")
        val response = transport.sendJsonBytes(
            method = "POST",
            path = batchPath,
            bodyBytes = sb.toString().toByteArray(StandardCharsets.UTF_8),
            idempotent = idempotent,
            options = options,
            deserializer = QueueBatchSent.serializer(),
        )
        return response.messages
    }

    suspend fun receive(options: QueueReceiveOptions? = null): List<QueueMessage<T>> {
        return ackAndReceive(emptyList(), options).messages
    }

    suspend fun ackAndReceive(messages: List<QueueLeaseRef>, options: QueueReceiveOptions? = null): QueueExchange<T> {
        if (messages.size > MAX_QUEUE_BATCH) {
            throw queueInvalid("ackAndReceive takes at most $MAX_QUEUE_BATCH messages.")
        }
        val limit = options?.limit
        val waitMs = options?.waitMs
        val visibilitySeconds = options?.visibilitySeconds
        requireIntInRange("limit", limit, 1, MAX_QUEUE_RECEIVE)
        requireLongInRange("waitMs", waitMs, 0L, MAX_QUEUE_WAIT_MS)
        requireIntInRange("visibilitySeconds", visibilitySeconds, 1, MAX_QUEUE_VISIBILITY_SECONDS)
        val bodyText = buildReceiveBody(limit, waitMs, visibilitySeconds, messages)
        val requestOptions = if (waitMs != null && waitMs > 0L && options.request?.timeoutMs == null) {
            RequestOptions(
                timeoutMs = waitMs + RECEIVE_TIMEOUT_MARGIN_MS,
                maxAttempts = options.request?.maxAttempts,
                headers = options.request?.headers,
            )
        } else {
            options?.request
        }
        val raw = transport.sendJsonBytes(
            method = "POST",
            path = receivePath,
            bodyBytes = bodyText.toByteArray(StandardCharsets.UTF_8),
            options = requestOptions,
            deserializer = receiveResponseSerializer,
        )
        val result = ArrayList<QueueMessage<T>>(raw.messages.size)
        for (item in raw.messages) {
            result.add(
                QueueMessage(
                    queue = this,
                    id = item.id,
                    lease = item.lease,
                    body = item.body,
                    group = item.group,
                    tenant = item.tenant,
                    attempt = item.attempt,
                    enqueuedAt = item.enqueuedAt,
                    expiresAt = item.expiresAt,
                ),
            )
        }
        return QueueExchange(result, raw.acknowledged, raw.lost)
    }

    suspend fun ack(message: QueueLeaseRef, options: RequestOptions? = null): QueueMutation {
        return ack(message.id, message.lease, options)
    }

    suspend fun ack(id: String, lease: String, options: RequestOptions? = null): QueueMutation {
        requireLease(id, lease)
        val payloadBytes = buildLeaseBody(id, lease, null, null, null).toByteArray(StandardCharsets.UTF_8)
        if (useAutoBatch && !hasCustomRequestOptions(options) && payloadBytes.size <= MAX_AUTO_BATCH_BYTES) {
            val credential = transport.resolveBatchCredential()
            return transport.queueBatchers.enqueueAck(
                transport = transport,
                queuePath = basePath,
                id = id,
                lease = lease,
                payloadBytes = payloadBytes,
                credential = credential,
            )
        }
        return transport.sendJsonBytes(
            method = "POST",
            path = ackPath,
            bodyBytes = payloadBytes,
            options = options,
            deserializer = QueueMutation.serializer(),
        )
    }

    suspend fun ackBatch(messages: List<QueueLeaseRef>, options: RequestOptions? = null): QueueAckBatchResponse =
        settleMany(ackBatchPath, messages, options, QueueAckBatchResponse.serializer())

    suspend fun release(messages: List<QueueLeaseRef>, options: RequestOptions? = null): QueueReleaseResponse =
        settleMany("$basePath/release", messages, options, QueueReleaseResponse.serializer())

    private suspend fun <R> settleMany(
        path: String,
        messages: List<QueueLeaseRef>,
        options: RequestOptions?,
        deserializer: KSerializer<R>,
    ): R {
        if (messages.isEmpty() || messages.size > MAX_QUEUE_BATCH) {
            throw queueInvalid("One call takes 1 to $MAX_QUEUE_BATCH messages.")
        }
        val sb = StringBuilder(messages.size * 80 + 16)
        sb.append("{\"messages\":")
        appendLeases(sb, messages)
        sb.append('}')
        return transport.sendJsonBytes(
            method = "POST",
            path = path,
            bodyBytes = sb.toString().toByteArray(StandardCharsets.UTF_8),
            options = options,
            deserializer = deserializer,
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
        return transport.sendJsonBytes(
            method = "POST",
            path = retryPath,
            bodyBytes = bodyText.toByteArray(StandardCharsets.UTF_8),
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
        return transport.sendJsonBytes(
            method = "POST",
            path = extendPath,
            bodyBytes = bodyText.toByteArray(StandardCharsets.UTF_8),
            options = options?.request,
            deserializer = QueueMutation.serializer(),
        )
    }

    suspend fun configure(configuration: QueueConfiguration, options: RequestOptions? = null): QueueStats {
        requireIntInRange("maxAttempts", configuration.maxAttempts, 1, MAX_QUEUE_ATTEMPTS)
        requireIntInRange("visibilitySeconds", configuration.visibilitySeconds, 1, MAX_QUEUE_VISIBILITY_SECONDS)
        requireIntInRange("deduplicationSeconds", configuration.deduplicationSeconds, 1, 604_800)
        requireIntInRange("maxInFlight", configuration.maxInFlight, 0, 100_000)
        requireIntInRange("rateLimit.messages", configuration.rateLimit?.messages, 0, 1_000_000)
        requireIntInRange("rateLimit.seconds", configuration.rateLimit?.seconds, 1, 3_600)
        val fields = listOf(
            "maxAttempts" to configuration.maxAttempts,
            "visibilitySeconds" to configuration.visibilitySeconds,
            "paused" to configuration.paused,
            "deduplicationSeconds" to configuration.deduplicationSeconds,
            "contentDeduplication" to configuration.contentDeduplication,
            "dropExpired" to configuration.dropExpired,
            "maxInFlight" to configuration.maxInFlight,
            "rateLimit" to configuration.rateLimit?.let { "{\"messages\":${it.messages},\"seconds\":${it.seconds}}" },
        )
        val sb = fields.filter { it.second != null }.joinToString(",", "{", "}") { "\"${it.first}\":${it.second}" }
        return transport.sendJsonBytes(
            method = "PATCH",
            path = basePath,
            bodyBytes = sb.toByteArray(StandardCharsets.UTF_8),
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
        requireIntInRange("limit", options?.limit, 1, MAX_QUEUE_PAGE)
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
            deserializer = messagesResponseSerializer,
        )
        val items = ArrayList<QueueMessageInfo<T>>(raw.messages.size)
        for (info in raw.messages) {
            items.add(
                QueueMessageInfo(
                    id = info.id,
                    body = info.body,
                    state = parseMessageState(info.state),
                    group = info.group,
                    tenant = info.tenant,
                    attempt = info.attempt,
                    enqueuedAt = info.enqueuedAt,
                    dueAt = info.dueAt,
                    expiresAt = info.expiresAt,
                    lastError = info.lastError,
                    deadReason = info.deadReason,
                ),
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
            deserializer = messageInfoSerializer,
        )
        return QueueMessageInfo(
            id = raw.id,
            body = raw.body,
            state = parseMessageState(raw.state),
            group = raw.group,
            tenant = raw.tenant,
            attempt = raw.attempt,
            enqueuedAt = raw.enqueuedAt,
            dueAt = raw.dueAt,
            expiresAt = raw.expiresAt,
            lastError = raw.lastError,
            deadReason = raw.deadReason,
        )
    }

    suspend fun cancel(id: String, options: RequestOptions? = null): QueueMutation {
        if (id.isEmpty()) {
            throw queueInvalid("Message id must not be empty.")
        }
        return transport.sendJson(
            method = "DELETE",
            path = appendPathSegment(messagesPath, id),
            options = options,
            deserializer = QueueMutation.serializer(),
        )
    }

    suspend fun pause(options: RequestOptions? = null): QueueStats = configure(QueueConfiguration(paused = true), options)

    suspend fun resume(options: RequestOptions? = null): QueueStats = configure(QueueConfiguration(paused = false), options)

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
        return transport.sendJsonBytes(
            method = "POST",
            path = replayPath,
            bodyBytes = bodyText.toByteArray(StandardCharsets.UTF_8),
            options = options,
            deserializer = QueueReplayResponse.serializer(),
        )
    }

    suspend fun purge(state: QueuePurgeState, options: RequestOptions? = null): QueuePurgeResponse {
        val bodyText = "{\"state\":\"${state.wireValue}\"}"
        return transport.sendJsonBytes(
            method = "POST",
            path = purgePath,
            bodyBytes = bodyText.toByteArray(StandardCharsets.UTF_8),
            options = options,
            deserializer = QueuePurgeResponse.serializer(),
        )
    }

    suspend fun purgeDead(olderThanSeconds: Int, limit: Int? = null, options: RequestOptions? = null): QueuePurgeResponse {
        requireIntInRange("olderThanSeconds", olderThanSeconds, 1, 366 * 86_400)
        requireIntInRange("limit", limit, 1, 100_000)
        val bounded = if (limit == null) "" else ",\"limit\":$limit"
        val bodyText = "{\"state\":\"dead\",\"olderThanSeconds\":$olderThanSeconds$bounded}"
        return transport.sendJsonBytes(
            method = "POST",
            path = purgePath,
            bodyBytes = bodyText.toByteArray(StandardCharsets.UTF_8),
            options = options,
            deserializer = QueuePurgeResponse.serializer(),
        )
    }

    suspend fun metrics(range: String = "24h", options: RequestOptions? = null): QueueMetricsResponse {
        if (range.isBlank()) {
            throw queueInvalid("range must not be empty.")
        }
        return transport.sendJson(
            method = "GET",
            path = metricsPath,
            query = listOf("range" to range),
            options = options,
            deserializer = QueueMetricsResponse.serializer(),
        )
    }

    suspend fun errors(options: RequestOptions? = null): QueueErrorsResponse {
        return transport.sendJson(
            method = "GET",
            path = errorsPath,
            options = options,
            deserializer = QueueErrorsResponse.serializer(),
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
}

private fun hasCustomRequestOptions(options: RequestOptions?): Boolean {
    if (options == null) return false
    return options.timeoutMs != null || options.maxAttempts != null || !options.headers.isNullOrEmpty()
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

internal fun <T> appendQueueSendObject(
    sb: StringBuilder,
    json: Json,
    serializer: KSerializer<T>,
    body: T,
    delayMs: Long?,
    deliverAt: String?,
    deduplicationId: String?,
    group: String?,
    tenant: String?,
    replaceDuplicate: Boolean = false,
    priority: Int? = null,
    expiresInMs: Long? = null,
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
            OffsetDateTime.parse(deliverAt).toInstant().toString()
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
    if (tenant != null && tenant.isEmpty()) {
        throw queueInvalid("tenant must not be empty.")
    }
    requireIntInRange("priority", priority, 0, MAX_QUEUE_PRIORITY)
    requireLongInRange("expiresInMs", expiresInMs, 1_000L, MAX_QUEUE_EXPIRY_MS)
    if ((group != null || tenant != null) && priority != null && priority > 0) {
        throw queueInvalid("A message with a group or tenant cannot have a priority.")
    }
    if (replaceDuplicate && deduplicationId == null) {
        throw queueInvalid("replaceDuplicate needs a deduplicationId.")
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
    if (tenant != null) {
        sb.append(",\"tenant\":")
        appendJsonString(sb, tenant)
    }
    if (replaceDuplicate) {
        sb.append(",\"onDuplicate\":\"replace\"")
    }
    if (priority != null) {
        sb.append(",\"priority\":").append(priority)
    }
    if (expiresInMs != null) {
        sb.append(",\"expiresInMs\":").append(expiresInMs)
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
            code in 0xD800..0xDBFF && i + 1 < len && text[i + 1].code in 0xDC00..0xDFFF -> {
                bytes += 4
                i++
            }
            else -> bytes += 3
        }
        i++
    }
    return bytes
}

private fun appendLeases(sb: StringBuilder, messages: List<QueueLeaseRef>) {
    sb.append('[')
    for (i in messages.indices) {
        if (i > 0) sb.append(',')
        val message = messages[i]
        requireLease(message.id, message.lease)
        sb.append(buildLeaseBody(message.id, message.lease, null, null, null))
    }
    sb.append(']')
}

private fun buildReceiveBody(limit: Int?, waitMs: Long?, visibilitySeconds: Int?, acks: List<QueueLeaseRef>): String {
    if (limit == null && waitMs == null && visibilitySeconds == null && acks.isEmpty()) {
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
        first = false
    }
    if (acks.isNotEmpty()) {
        if (!first) sb.append(',')
        sb.append("\"ack\":")
        appendLeases(sb, acks)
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
