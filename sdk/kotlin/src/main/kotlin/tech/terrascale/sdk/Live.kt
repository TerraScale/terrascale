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
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonElement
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

private class SseEvent(val name: String, val data: String)

internal fun <T> liveQueryFlow(
    transport: TerraScaleTransport,
    path: String,
    collection: String,
    request: QueryRequest,
    options: WatchOptions?,
    itemSerializer: KSerializer<StoredDocument<T>>,
): Flow<LiveSnapshot<T>> {
    val settings = options ?: WatchOptions()
    val entries = LinkedHashMap<String, JsonElement>()
    entries["collection"] = JsonPrimitive(collection)
    entries.putAll(request.toJsonObject())
    val body = JsonObject(
        mapOf(
            "snapshots" to JsonPrimitive(true),
            "queries" to JsonObject(mapOf(LIVE_QUERY_NAME to JsonObject(entries))),
        ),
    ).toString()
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
                is LiveOpened -> pumpStream(attempt.stream, transport, startRevision, settings, listSerializer) { failures = 0 }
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
    val contentType = stream.headers["content-type"]?.substringBefore(';')?.trim()?.lowercase(Locale.ROOT)
    if (contentType != "text/event-stream") {
        throw TerraScaleError(
            kind = TerraScaleErrorKind.PARSE,
            code = "unexpected_content_type",
            message = "The live stream responded with ${contentType ?: "no content type"} instead of text/event-stream.",
            status = stream.statusCode,
        )
    }
    val reader = SseReader(stream, settings.maxEventBytes)
    while (true) {
        val event = try {
            withContext(Dispatchers.IO) { reader.next() }
        } catch (ce: CancellationException) {
            throw ce
        } catch (error: TerraScaleError) {
            throw error
        } catch (cause: Throwable) {
            currentCoroutineContext().ensureActive()
            if (transport.sessionRevision != startRevision) {
                throw sessionChangedLiveError()
            }
            return LiveReconnect(streamFailure(cause, settings.idleTimeoutMs), null)
        }
        if (transport.sessionRevision != startRevision) {
            throw sessionChangedLiveError()
        }
        if (event == null) {
            return LiveReconnect(
                TerraScaleError(
                    kind = TerraScaleErrorKind.NETWORK,
                    code = "stream_ended",
                    message = "The live stream ended.",
                    retryable = true,
                ),
                null,
            )
        }
        when (event.name) {
            "live" -> {
                val snapshot = decodeLiveFrame(event.data, transport, listSerializer)
                if (snapshot != null) {
                    onSnapshot()
                    emit(snapshot)
                }
            }
            "error" -> {
                val wireError = liveWireError(event.data)
                if (wireError.isRetryable) {
                    return LiveReconnect(wireError, clampReconnectDelayMs(reader.retryMs, settings))
                }
                throw wireError
            }
            "revoked" -> {
                val reason = wireReason(event.data, "revoked")
                throw TerraScaleError(
                    kind = TerraScaleErrorKind.HTTP,
                    code = reason,
                    message = "The live stream was revoked ($reason).",
                    status = 401,
                )
            }
            "closed" -> {
                val reason = wireReason(event.data, "closed")
                throw TerraScaleError(
                    kind = TerraScaleErrorKind.HTTP,
                    code = reason,
                    message = "The live stream was closed ($reason).",
                    status = 404,
                )
            }
            "shutdown" -> {
                val reason = wireReason(event.data, "shutdown")
                return LiveReconnect(
                    TerraScaleError(
                        kind = TerraScaleErrorKind.NETWORK,
                        code = "server_shutting_down",
                        message = "The server is shutting down ($reason).",
                        retryable = true,
                    ),
                    clampReconnectDelayMs(reader.retryMs ?: LIVE_SHUTDOWN_RETRY_MS, settings),
                )
            }
            else -> Unit
        }
    }
}

private class SseReader(private val stream: StreamingHttpResponse, maxEventBytes: Int) {
    private val maxEventBytes: Int = maxEventBytes.coerceAtLeast(1)
    var retryMs: Long? = null
        private set

    fun next(): SseEvent? {
        var name: String? = null
        val data = StringBuilder()
        var hasData = false
        var dataBytes = 0
        while (true) {
            val remaining = (maxEventBytes - dataBytes).coerceAtLeast(1)
            val lineLimit = if (remaining > Int.MAX_VALUE - 64) Int.MAX_VALUE else remaining + 64
            val line = stream.readLine(lineLimit) ?: return null
            if (line.isEmpty()) {
                if (hasData) {
                    return SseEvent(name ?: "message", data.toString())
                }
                name = null
                dataBytes = 0
                continue
            }
            if (line.startsWith(":")) {
                continue
            }
            val colon = line.indexOf(':')
            val field = if (colon < 0) line else line.substring(0, colon)
            var value = if (colon < 0) "" else line.substring(colon + 1)
            if (value.startsWith(" ")) {
                value = value.substring(1)
            }
            when (field) {
                "event" -> name = value
                "data" -> {
                    val lineBytes = value.toByteArray(StandardCharsets.UTF_8).size
                    val nextBytes = dataBytes + lineBytes + (if (hasData) 1 else 0)
                    if (nextBytes > maxEventBytes) {
                        throw TerraScaleError(
                            kind = TerraScaleErrorKind.PARSE,
                            code = "event_too_large",
                            message = "A live event exceeded WatchOptions.maxEventBytes ($maxEventBytes).",
                        )
                    }
                    if (hasData) {
                        data.append('\n')
                    }
                    data.append(value)
                    dataBytes = nextBytes
                    hasData = true
                }
                "retry" -> value.toLongOrNull()?.takeIf { it >= 0L }?.let { retryMs = it }
                else -> Unit
            }
        }
    }
}

private fun <T> decodeLiveFrame(
    data: String,
    transport: TerraScaleTransport,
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
            transport.json.decodeFromJsonElement(listSerializer, put)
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
