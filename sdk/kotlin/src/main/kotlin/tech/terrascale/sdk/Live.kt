package tech.terrascale.sdk

import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.awaitCancellation
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.delay
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.flow.FlowCollector
import kotlinx.coroutines.flow.flow
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import kotlinx.serialization.KSerializer
import kotlinx.serialization.SerializationException
import kotlinx.serialization.builtins.ListSerializer
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonNull
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.booleanOrNull
import kotlinx.serialization.json.intOrNull
import java.nio.charset.StandardCharsets
import java.util.Locale
import kotlin.math.min
import kotlin.random.Random

const val DEFAULT_LIVE_RECONNECT_DELAY_MS: Long = 1_000L
const val DEFAULT_LIVE_MAX_RECONNECT_DELAY_MS: Long = 30_000L
const val DEFAULT_LIVE_IDLE_TIMEOUT_MS: Long = 60_000L
const val DEFAULT_LIVE_MAX_EVENT_BYTES: Int = 16 * 1024 * 1024

private const val LIVE_QUERY_NAME: String = "watch"
private const val LIVE_SHUTDOWN_RETRY_MS: Long = 5_000L

data class LiveSnapshot<T>(
    val items: List<StoredDocument<T>>,
    val total: Int? = null,
)

data class WatchOptions(
    val request: RequestOptions? = null,
    val reconnectDelayMs: Long = DEFAULT_LIVE_RECONNECT_DELAY_MS,
    val maxReconnectDelayMs: Long = DEFAULT_LIVE_MAX_RECONNECT_DELAY_MS,
    val maxReconnectAttempts: Int? = null,
    val idleTimeoutMs: Long = DEFAULT_LIVE_IDLE_TIMEOUT_MS,
    val maxEventBytes: Int = DEFAULT_LIVE_MAX_EVENT_BYTES,
)

private sealed interface LiveAttempt

private class LiveOpened(val stream: StreamingHttpResponse) : LiveAttempt

private class LiveReconnect(val error: TerraScaleError, val delayMs: Long?) : LiveAttempt

private fun buildLiveRequestBody(collection: String, request: QueryRequest): String {
    val sb = StringBuilder(160)
    sb.append("{\"snapshots\":true,\"queries\":{\"watch\":{\"collection\":")
    appendJsonString(sb, collection)
    val reqJson = request.toJsonString()
    if (reqJson.length > 2) {
        sb.append(',')
        sb.append(reqJson, 1, reqJson.length - 1)
    }
    sb.append("}}}")
    return sb.toString()
}

internal fun <T> liveQueryFlow(
    transport: TerraScaleTransport,
    path: String,
    collection: String,
    request: QueryRequest,
    options: WatchOptions?,
    itemSerializer: KSerializer<StoredDocument<T>>,
): Flow<LiveSnapshot<T>> {
    val settings = options ?: WatchOptions()
    val body = buildLiveRequestBody(collection, request)
    val listSerializer = ListSerializer(itemSerializer)
    return flow {
        val startRevision = transport.sessionRevision
        var failures = 0
        while (true) {
            currentCoroutineContext().ensureActive()
            if (transport.sessionRevision != startRevision) {
                throw sessionChangedLiveError()
            }
            val attempt: LiveAttempt = try {
                LiveOpened(
                    transport.openStream(
                        method = "POST",
                        path = path,
                        bodyText = body,
                        options = settings.request,
                        idleTimeoutMs = settings.idleTimeoutMs.takeIf { it > 0L },
                        expectedRevision = startRevision,
                    ),
                )
            } catch (ce: CancellationException) {
                throw ce
            } catch (error: TerraScaleError) {
                if (!isTransientLiveError(error)) {
                    throw error
                }
                val retryMs = error.retryAfterSeconds?.toLong()?.coerceAtLeast(0L)?.let { seconds ->
                    if (seconds > Long.MAX_VALUE / 1000L) Long.MAX_VALUE else seconds * 1000L
                }
                LiveReconnect(error, clampReconnectDelayMs(retryMs, settings))
            }
            val end = when (attempt) {
                is LiveReconnect -> attempt
                is LiveOpened -> pumpStream(
                    stream = attempt.stream,
                    transport = transport,
                    startRevision = startRevision,
                    settings = settings,
                    listSerializer = listSerializer,
                    onSnapshot = { failures = 0 },
                )
            }
            if (transport.sessionRevision != startRevision) {
                throw sessionChangedLiveError()
            }
            failures++
            val limit = settings.maxReconnectAttempts
            if (limit != null && failures > limit) {
                throw end.error
            }
            delay(clampReconnectDelayMs(end.delayMs, settings) ?: backoffMs(settings, failures))
        }
    }
}

private suspend fun <T> FlowCollector<LiveSnapshot<T>>.pumpStream(
    stream: StreamingHttpResponse,
    transport: TerraScaleTransport,
    startRevision: Long,
    settings: WatchOptions,
    listSerializer: KSerializer<List<StoredDocument<T>>>,
    onSnapshot: () -> Unit,
): LiveReconnect = coroutineScope {
    val unregister = transport.onSessionChange {
        stream.cancel()
    }
    val watcher = launch {
        try {
            awaitCancellation()
        } finally {
            stream.cancel()
        }
    }
    try {
        if (transport.sessionRevision != startRevision) {
            stream.cancel()
            throw sessionChangedLiveError()
        }
        readEvents(stream, transport, startRevision, settings, listSerializer, onSnapshot)
    } finally {
        unregister()
        watcher.cancel()
        stream.close()
    }
}

private suspend fun <T> FlowCollector<LiveSnapshot<T>>.readEvents(
    stream: StreamingHttpResponse,
    transport: TerraScaleTransport,
    startRevision: Long,
    settings: WatchOptions,
    listSerializer: KSerializer<List<StoredDocument<T>>>,
    onSnapshot: () -> Unit,
): LiveReconnect {
    val rawContentType = stream.headers["content-type"]
    val contentType = rawContentType?.substringBefore(';')?.trim()?.lowercase(Locale.ROOT)
    if (contentType != "text/event-stream") {
        throw TerraScaleError(
            kind = TerraScaleErrorKind.PARSE,
            code = "unexpected_content_type",
            message = "The live stream responded with ${contentType ?: "no content type"} instead of text/event-stream.",
            status = stream.statusCode,
        )
    }
    val okioSource = (stream as? OkHttpStreamingResponse)?.okioSource()
    val byteReader = if (okioSource != null) SseByteReader(okioSource, settings.maxEventBytes) else null
    val lineReader = if (byteReader == null) SseLineReader(stream, settings.maxEventBytes) else null
    var prevSnapshot: LiveSnapshot<T>? = null
    var prevRawBytes: ByteArray? = null
    var prevRawLen = 0
    var prevRawText: String? = null
    val json = transport.json

    while (true) {
        val eventKind: Int
        var dataText: String? = null
        var retryMs: Long? = null
        var isByteDuplicate = false
        try {
            if (byteReader != null) {
                while (true) {
                    val result = byteReader.tryNextEvent()
                    if (result == SSE_NEED_MORE) {
                        val filled = withContext(Dispatchers.IO) { byteReader.fill() }
                        if (!filled) {
                            byteReader.finishAtEof()
                        }
                        continue
                    }
                    eventKind = result
                    break
                }
                if (eventKind == SSE_EOF) {
                    checkRevision(transport, startRevision)
                    return streamEndedReconnect()
                }
                retryMs = byteReader.retryMs
                if (eventKind == EVENT_LIVE) {
                    val len = byteReader.dataLen
                    val buf = byteReader.dataBuf
                    val prev = prevRawBytes
                    if (prevSnapshot != null && prev != null && len == prevRawLen && equalsBytes(buf, prev, len)) {
                        isByteDuplicate = true
                    } else {
                        if (prev == null || prev.size < len) {
                            prevRawBytes = buf.copyOf(len)
                        } else {
                            System.arraycopy(buf, 0, prev, 0, len)
                        }
                        prevRawLen = len
                        dataText = String(buf, 0, len, StandardCharsets.UTF_8)
                    }
                } else if (eventKind != EVENT_OTHER) {
                    dataText = String(byteReader.dataBuf, 0, byteReader.dataLen, StandardCharsets.UTF_8)
                }
            } else {
                val lr = lineReader!!
                val kind = withContext(Dispatchers.IO) { lr.next() }
                if (kind == SSE_EOF) {
                    checkRevision(transport, startRevision)
                    return streamEndedReconnect()
                }
                eventKind = kind
                retryMs = lr.retryMs
                dataText = lr.lastData
            }
        } catch (ce: CancellationException) {
            throw ce
        } catch (error: TerraScaleError) {
            throw error
        } catch (cause: Throwable) {
            currentCoroutineContext().ensureActive()
            checkRevision(transport, startRevision)
            return LiveReconnect(streamFailure(cause, settings.idleTimeoutMs), null)
        }

        checkRevision(transport, startRevision)

        when (eventKind) {
            EVENT_LIVE -> {
                if (isByteDuplicate && prevSnapshot != null) {
                    onSnapshot()
                    emit(prevSnapshot)
                } else {
                    val text = dataText!!
                    if (byteReader == null && prevSnapshot != null && text == prevRawText) {
                        onSnapshot()
                        emit(prevSnapshot)
                    } else {
                        val decoded = decodeLiveFrameFast(text, json, listSerializer)
                        if (decoded != null) {
                            val snapshot = reuseUnchangedRows(prevSnapshot, decoded)
                            prevSnapshot = snapshot
                            if (byteReader == null) {
                                prevRawText = text
                            }
                            onSnapshot()
                            emit(snapshot)
                        }
                    }
                }
            }
            EVENT_ERROR -> {
                val wireError = liveWireError(dataText!!)
                if (wireError.isRetryable) {
                    return LiveReconnect(wireError, clampReconnectDelayMs(retryMs, settings))
                }
                throw wireError
            }
            EVENT_REVOKED -> {
                val reason = wireReason(dataText!!, "revoked")
                throw TerraScaleError(
                    kind = TerraScaleErrorKind.HTTP,
                    code = reason,
                    message = "The live stream was revoked ($reason).",
                    status = 401,
                )
            }
            EVENT_CLOSED -> {
                val reason = wireReason(dataText!!, "closed")
                throw TerraScaleError(
                    kind = TerraScaleErrorKind.HTTP,
                    code = reason,
                    message = "The live stream was closed ($reason).",
                    status = 404,
                )
            }
            EVENT_SHUTDOWN -> {
                val reason = wireReason(dataText!!, "shutdown")
                return LiveReconnect(
                    TerraScaleError(
                        kind = TerraScaleErrorKind.NETWORK,
                        code = "server_shutting_down",
                        message = "The server is shutting down ($reason).",
                        retryable = true,
                    ),
                    clampReconnectDelayMs(retryMs ?: LIVE_SHUTDOWN_RETRY_MS, settings),
                )
            }
            else -> Unit
        }
    }
}

private fun checkRevision(transport: TerraScaleTransport, startRevision: Long) {
    if (transport.sessionRevision != startRevision) {
        throw sessionChangedLiveError()
    }
}

private fun streamEndedReconnect(): LiveReconnect = LiveReconnect(
    TerraScaleError(
        kind = TerraScaleErrorKind.NETWORK,
        code = "stream_ended",
        message = "The live stream ended.",
        retryable = true,
    ),
    null,
)

private fun <T> reuseUnchangedRows(prev: LiveSnapshot<T>?, next: LiveSnapshot<T>): LiveSnapshot<T> {
    if (prev == null || prev.items.isEmpty() || next.items.isEmpty()) {
        return next
    }
    val prevItems = prev.items
    val nextItems = next.items
    val prevSize = prevItems.size
    val nextSize = nextItems.size
    var reused: ArrayList<StoredDocument<T>>? = null
    var allSame = prevSize == nextSize && prev.total == next.total
    var i = 0
    while (i < nextSize) {
        val item = nextItems[i]
        if (i < prevSize) {
            val old = prevItems[i]
            if (old.id == item.id && old.updatedAt == item.updatedAt && old.createdAt == item.createdAt && old.data == item.data) {
                if (reused == null) {
                    reused = ArrayList(nextSize)
                    var j = 0
                    while (j < i) {
                        reused.add(nextItems[j])
                        j++
                    }
                }
                reused.add(old)
                i++
                continue
            }
        }
        allSame = false
        reused?.add(item)
        i++
    }
    if (allSame) {
        return prev
    }
    return if (reused != null) LiveSnapshot(items = reused, total = next.total) else next
}

private fun <T> decodeLiveFrameFast(
    data: String,
    json: Json,
    listSerializer: KSerializer<List<StoredDocument<T>>>,
): LiveSnapshot<T>? {
    return try {
        val len = data.length
        var i = skipWs(data, 0, len)
        if (i >= len || data[i] != '{') {
            return decodeLiveFrameFallback(data, json, listSerializer)
        }
        i = skipWs(data, i + 1, len)
        if (i + 3 >= len || data[i] != '"' || data[i + 1] != 'q' || data[i + 2] != '"') {
            return decodeLiveFrameFallback(data, json, listSerializer)
        }
        i = skipWs(data, i + 3, len)
        if (i >= len || data[i] != ':') {
            return decodeLiveFrameFallback(data, json, listSerializer)
        }
        i = skipWs(data, i + 1, len)
        if (i >= len || data[i] != '{') {
            return decodeLiveFrameFallback(data, json, listSerializer)
        }
        val qEnd = findMatchingBracket(data, i, '{', '}')
        if (qEnd < 0) {
            return decodeLiveFrameFallback(data, json, listSerializer)
        }
        i = skipWs(data, i + 1, qEnd)
        if (i + 7 >= qEnd || !data.startsWith("\"watch\"", i)) {
            return decodeLiveFrameFallback(data, json, listSerializer)
        }
        decodeLiveFrameStreaming(data, i + 7, qEnd, json, listSerializer)
            ?: decodeLiveFrameFallback(data, json, listSerializer)
    } catch (_: SerializationException) {
        decodeLiveFrameFallback(data, json, listSerializer)
    } catch (_: IllegalArgumentException) {
        decodeLiveFrameFallback(data, json, listSerializer)
    }
}

private fun skipWs(s: String, start: Int, len: Int): Int {
    var i = start
    while (i < len) {
        val c = s[i]
        if (c != ' ' && c != '\n' && c != '\r' && c != '\t') {
            return i
        }
        i++
    }
    return len
}

private fun findMatchingBracket(s: String, openIdx: Int, open: Char, close: Char): Int {
    val len = s.length
    var depth = 0
    var inStr = false
    var i = openIdx
    while (i < len) {
        val c = s[i]
        if (inStr) {
            if (c == '\\') {
                i += 2
                continue
            }
            if (c == '"') {
                inStr = false
            }
        } else {
            when (c) {
                '"' -> inStr = true
                open -> depth++
                close -> {
                    depth--
                    if (depth == 0) {
                        return i
                    }
                }
            }
        }
        i++
    }
    return -1
}

private fun <T> decodeLiveFrameStreaming(
    data: String,
    afterWatch: Int,
    qEnd: Int,
    json: Json,
    listSerializer: KSerializer<List<StoredDocument<T>>>,
): LiveSnapshot<T>? {
    var i = skipWs(data, afterWatch, qEnd)
    if (i >= qEnd || data[i] != ':') {
        return null
    }
    i = skipWs(data, i + 1, qEnd)
    if (i >= qEnd || data[i] != '{') {
        return null
    }
    val objEnd = findMatchingBracket(data, i, '{', '}')
    if (objEnd < 0 || objEnd >= qEnd) {
        return null
    }
    var reset = false
    var hasReset = false
    var items: List<StoredDocument<T>> = emptyList()
    var total: Int? = null
    i = skipWs(data, i + 1, objEnd)
    while (i < objEnd) {
        if (data[i] != '"') {
            return null
        }
        val keyEnd = data.indexOf('"', i + 1)
        if (keyEnd < 0 || keyEnd >= objEnd) {
            return null
        }
        val keyLen = keyEnd - (i + 1)
        var v = skipWs(data, keyEnd + 1, objEnd)
        if (v >= objEnd || data[v] != ':') {
            return null
        }
        v = skipWs(data, v + 1, objEnd)
        when {
            keyLen == 5 && data.startsWith("reset", i + 1) -> {
                if (v + 4 <= objEnd && data.startsWith("true", v)) {
                    reset = true
                    hasReset = true
                    v += 4
                } else {
                    return null
                }
            }
            keyLen == 3 && data.startsWith("put", i + 1) -> {
                if (v + 4 <= objEnd && data.startsWith("null", v)) {
                    items = emptyList()
                    v += 4
                } else if (v < objEnd && data[v] == '[') {
                    val arrEnd = findMatchingBracket(data, v, '[', ']')
                    if (arrEnd < 0 || arrEnd > objEnd) {
                        return null
                    }
                    items = json.decodeFromString(listSerializer, data.substring(v, arrEnd + 1))
                    v = arrEnd + 1
                } else {
                    return null
                }
            }
            keyLen == 5 && data.startsWith("total", i + 1) -> {
                if (v + 4 <= objEnd && data.startsWith("null", v)) {
                    total = null
                    v += 4
                } else {
                    var numEnd = v
                    if (numEnd < objEnd && data[numEnd] == '-') {
                        numEnd++
                    }
                    val digitsStart = numEnd
                    while (numEnd < objEnd && data[numEnd] in '0'..'9') {
                        numEnd++
                    }
                    if (numEnd == digitsStart) {
                        return null
                    }
                    total = data.substring(v, numEnd).toIntOrNull() ?: return null
                    v = numEnd
                }
            }
            else -> return null
        }
        i = skipWs(data, v, objEnd)
        if (i < objEnd) {
            if (data[i] != ',') {
                return null
            }
            i = skipWs(data, i + 1, objEnd)
        }
    }
    if (!hasReset || !reset) {
        return null
    }
    return LiveSnapshot(items = items, total = total)
}

private fun <T> decodeLiveFrameFallback(
    data: String,
    json: Json,
    listSerializer: KSerializer<List<StoredDocument<T>>>,
): LiveSnapshot<T>? {
    val frame = parseLiveObject(data)
    val queries = frame["q"] as? JsonObject ?: return null
    val entry = queries[LIVE_QUERY_NAME] ?: return null
    if (entry !is JsonObject) {
        throw invalidLiveFrame("The live query entry is not a JSON object.")
    }
    if ((entry["reset"] as? JsonPrimitive)?.booleanOrNull != true) {
        throw TerraScaleError(
            kind = TerraScaleErrorKind.PARSE,
            code = "unsupported_live_delta",
            message = "The live stream sent an incremental update; only full snapshots are supported.",
        )
    }
    val put = entry["put"]
    val items = when (put) {
        null, is JsonNull -> emptyList()
        is JsonArray -> try {
            json.decodeFromJsonElement(listSerializer, put)
        } catch (cause: SerializationException) {
            throw invalidLiveFrame("Failed to decode live documents: ${cause.message ?: cause}", cause)
        } catch (cause: IllegalArgumentException) {
            throw invalidLiveFrame("Failed to decode live documents: ${cause.message ?: cause}", cause)
        }
        else -> throw invalidLiveFrame("The live query \"put\" field is not an array.")
    }
    val total = when (val raw = entry["total"]) {
        null, is JsonNull -> null
        is JsonPrimitive -> raw.intOrNull ?: throw invalidLiveFrame("The live query \"total\" field is not an integer.")
        else -> throw invalidLiveFrame("The live query \"total\" field is not an integer.")
    }
    return LiveSnapshot(items = items, total = total)
}

private fun parseLiveObject(data: String): JsonObject {
    val element = try {
        defaultTerraScaleJson.parseToJsonElement(data)
    } catch (cause: SerializationException) {
        throw invalidLiveFrame("Failed to parse live event: ${cause.message ?: cause}", cause)
    }
    return element as? JsonObject ?: throw invalidLiveFrame("The live event is not a JSON object.")
}

private fun looseObject(data: String): JsonObject? = try {
    defaultTerraScaleJson.parseToJsonElement(data) as? JsonObject
} catch (_: SerializationException) {
    null
}

private fun looseString(obj: JsonObject?, key: String): String? =
    (obj?.get(key) as? JsonPrimitive)?.takeIf { it.isString }?.content?.takeIf { it.isNotEmpty() }

private fun wireReason(data: String, fallback: String): String =
    looseString(looseObject(data), "reason") ?: fallback

private fun liveWireError(data: String): TerraScaleError {
    val obj = looseObject(data)
    val retryable = (obj?.get("retryable") as? JsonPrimitive)?.booleanOrNull ?: false
    return TerraScaleError(
        kind = TerraScaleErrorKind.HTTP,
        code = looseString(obj, "code") ?: "live_error",
        message = looseString(obj, "message") ?: "The live query failed.",
        retryable = retryable,
    )
}

private fun sessionChangedLiveError(): TerraScaleError =
    TerraScaleError(
        kind = TerraScaleErrorKind.ABORTED,
        code = "aborted",
        message = "The live query was stopped because the session token changed.",
    )

private fun clampReconnectDelayMs(delayMs: Long?, settings: WatchOptions): Long? {
    if (delayMs == null) {
        return null
    }
    val cap = settings.maxReconnectDelayMs.coerceAtLeast(0L)
    return delayMs.coerceIn(0L, cap)
}

private fun invalidLiveFrame(message: String, cause: Throwable? = null): TerraScaleError =
    TerraScaleError(
        kind = TerraScaleErrorKind.PARSE,
        code = "invalid_live_frame",
        message = message,
        cause = cause,
    )

private fun isTransientLiveError(error: TerraScaleError): Boolean = when (error.kind) {
    TerraScaleErrorKind.NETWORK,
    TerraScaleErrorKind.TIMEOUT,
    -> error.code != "token_unavailable"
    TerraScaleErrorKind.HTTP -> !NON_RETRYABLE_ERROR_CODES.contains(error.code) &&
        (error.status == 429 || error.status == 502 || error.status == 503 || error.status == 504)
    TerraScaleErrorKind.ABORTED,
    TerraScaleErrorKind.PARSE,
    TerraScaleErrorKind.INVALID,
    -> false
}

private fun backoffMs(settings: WatchOptions, failures: Int): Long {
    val base = settings.reconnectDelayMs.coerceAtLeast(0L)
    val cap = settings.maxReconnectDelayMs.coerceAtLeast(base)
    val shift = (failures - 1).coerceIn(0, 16)
    val factor = 1L shl shift
    val scaled = if (base > 0L && base > cap / factor) cap else base * factor
    val ceiling = min(cap, scaled)
    return ceiling / 2 + (Random.nextDouble() * (ceiling - ceiling / 2)).toLong()
}
