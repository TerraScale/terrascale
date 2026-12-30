package tech.terrascale.sdk

import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.channels.BufferOverflow
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.flow.MutableSharedFlow
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asSharedFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.launch
import kotlinx.coroutines.withTimeout
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonNull
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.contentOrNull
import kotlinx.serialization.json.doubleOrNull
import kotlinx.serialization.json.jsonPrimitive
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.Response
import okhttp3.WebSocket
import okhttp3.WebSocketListener
import java.io.Closeable
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicLong
import java.util.concurrent.atomic.AtomicReference
import kotlin.math.min
import kotlin.random.Random

const val MAX_CHANNEL_FRAME_BYTES: Int = 64 * 1024

val FATAL_CHANNEL_CLOSE_REASONS: Set<String> = setOf(
    "api_key_revoked",
    "session_revoked",
    "unauthorized",
    "forbidden",
    "insufficient_scope",
    "insufficient_role",
    "project_deleted",
    "database_deleted",
    "quota_exceeded",
)

private val CHANNEL_NAME_REGEX = Regex("^[A-Za-z0-9_:-]{1,96}$")

enum class ChannelSocketStatus {
    CONNECTING,
    OPEN,
    RECONNECTING,
    CLOSED,
}

enum class ChannelEventOp {
    SUBSCRIBED,
    UNSUBSCRIBED,
    BROADCAST,
    PRESENCE,
    ERROR,
    UNKNOWN,
}

data class PresenceMember(
    val id: String,
    val data: JsonElement = JsonNull,
)

data class ChannelEvent(
    val op: ChannelEventOp,
    val channel: String,
    val event: String? = null,
    val data: JsonElement? = null,
    val code: String? = null,
    val message: String? = null,
    val retryAfterMs: Long? = null,
) {
    fun presence(): List<PresenceMember> {
        val arr = data as? JsonArray ?: return emptyList()
        return arr.mapNotNull { el ->
            val obj = el as? JsonObject ?: return@mapNotNull null
            PresenceMember(
                id = obj["id"]?.jsonPrimitive?.contentOrNull ?: "",
                data = obj["data"] ?: JsonNull,
            )
        }
    }

    fun error(): TerraScaleError? {
        if (op != ChannelEventOp.ERROR) {
            return null
        }
        return TerraScaleError(
            kind = TerraScaleErrorKind.HTTP,
            code = if (!code.isNullOrEmpty()) code else "internal_error",
            message = if (!message.isNullOrEmpty()) message else "Channel request failed.",
        )
    }

    companion object {
        internal fun parse(raw: String): ChannelEvent? {
            val obj = try {
                defaultTerraScaleJson.parseToJsonElement(raw) as? JsonObject
            } catch (_: Exception) {
                null
            } ?: return null
            val opStr = obj["op"]?.jsonPrimitive?.contentOrNull ?: return null
            val op = when (opStr) {
                "subscribed" -> ChannelEventOp.SUBSCRIBED
                "unsubscribed" -> ChannelEventOp.UNSUBSCRIBED
                "broadcast" -> ChannelEventOp.BROADCAST
                "presence" -> ChannelEventOp.PRESENCE
                "error" -> ChannelEventOp.ERROR
                else -> ChannelEventOp.UNKNOWN
            }
            val retry = obj["retryAfterMs"]?.jsonPrimitive?.doubleOrNull?.takeIf { it > 0 }?.toLong()
            return ChannelEvent(
                op = op,
                channel = obj["channel"]?.jsonPrimitive?.contentOrNull ?: "",
                event = obj["event"]?.jsonPrimitive?.contentOrNull,
                data = obj["data"],
                code = obj["code"]?.jsonPrimitive?.contentOrNull,
                message = obj["message"]?.jsonPrimitive?.contentOrNull,
                retryAfterMs = retry,
            )
        }
    }
}

data class ChannelSocketOptions(
    val reconnect: Boolean = true,
    val minReconnectDelayMs: Long = 500L,
    val maxReconnectDelayMs: Long = 30_000L,
    val maxReconnectAttempts: Int? = null,
    val pingIntervalMs: Long = 25_000L,
    val buffer: Int = 256,
    val joinTimeoutMs: Long = 30_000L,
)

class Channel internal constructor(
    private val socket: ChannelSocket,
    val name: String,
    buffer: Int,
) : Closeable {
    private val _events = MutableSharedFlow<ChannelEvent>(
        extraBufferCapacity = buffer.coerceAtLeast(16),
        onBufferOverflow = BufferOverflow.DROP_OLDEST,
    )
    @Volatile
    internal var joined = CompletableDeferred<Unit>()
    @Volatile
    internal var tracked: JsonElement? = null
    @Volatile
    internal var hasTracked: Boolean = false
    @Volatile
    private var members: List<PresenceMember> = emptyList()
    private val left = AtomicBoolean(false)

    val events: Flow<ChannelEvent> = _events.asSharedFlow()

    val presence: List<PresenceMember>
        get() = members

    fun broadcast(event: String, data: JsonElement = JsonNull) {
        if (event.isEmpty()) {
            throw TerraScaleError(
                kind = TerraScaleErrorKind.INVALID,
                code = "invalid_event",
                message = "Channel event name must not be empty.",
            )
        }
        val frame = buildJsonObject {
            put("op", JsonPrimitive("broadcast"))
            put("channel", JsonPrimitive(name))
            put("event", JsonPrimitive(event))
            put("data", data)
        }
        socket.sendFrame(frame.toString())
    }

    fun track(data: JsonElement = JsonNull) {
        tracked = data
        hasTracked = true
        val frame = buildJsonObject {
            put("op", JsonPrimitive("track"))
            put("channel", JsonPrimitive(name))
            put("data", data)
        }
        socket.sendFrame(frame.toString())
    }

    fun untrack() {
        tracked = null
        hasTracked = false
        val frame = buildJsonObject {
            put("op", JsonPrimitive("untrack"))
            put("channel", JsonPrimitive(name))
        }
        socket.sendFrame(frame.toString())
    }

    fun leave() {
        if (!left.compareAndSet(false, true)) {
            return
        }
        socket.leaveChannel(name)
    }

    override fun close() {
        leave()
    }

    internal fun onEvent(event: ChannelEvent) {
        when (event.op) {
            ChannelEventOp.SUBSCRIBED -> joined.complete(Unit)
            ChannelEventOp.PRESENCE -> members = event.presence()
            ChannelEventOp.ERROR -> if (!joined.isCompleted) {
                joined.completeExceptionally(event.error()!!)
            }
            else -> Unit
        }
        _events.tryEmit(event)
    }
}

class ChannelSocket private constructor(
    private val transport: TerraScaleTransport,
    private val path: String,
    private val options: ChannelSocketOptions,
) : Closeable {
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
    private val wsClient: OkHttpClient = transport.webSocketClient(options.pingIntervalMs)
    private val channels = ConcurrentHashMap<String, Channel>()
    private val wsRef = AtomicReference<WebSocket?>(null)
    private val closed = AtomicBoolean(false)
    private val _status = MutableStateFlow(ChannelSocketStatus.CONNECTING)
    private val fatalReason = AtomicReference<String?>(null)
    private val retryAfterMs = AtomicLong(0L)
    @Volatile
    private var lastError: TerraScaleError? = null

    val status: StateFlow<ChannelSocketStatus> = _status.asStateFlow()

    val error: TerraScaleError?
        get() = lastError

    suspend fun join(name: String): Channel {
        if (!CHANNEL_NAME_REGEX.matches(name)) {
            throw TerraScaleError(
                kind = TerraScaleErrorKind.INVALID,
                code = "invalid_channel",
                message = "Channel name must match ^[A-Za-z0-9_:-]{1,96}$.",
            )
        }
        if (closed.get()) {
            throw lastError ?: TerraScaleError(
                kind = TerraScaleErrorKind.ABORTED,
                code = "socket_closed",
                message = "The channel socket is closed.",
            )
        }
        val ch = Channel(this, name, options.buffer)
        channels[name] = ch
        val frame = buildJsonObject {
            put("op", JsonPrimitive("subscribe"))
            put("channel", JsonPrimitive(name))
        }
        sendFrame(frame.toString())
        try {
            withTimeout(options.joinTimeoutMs) {
                ch.joined.await()
            }
        } catch (ex: Throwable) {
            leaveChannel(name)
            throw ex
        }
        return ch
    }

    override fun close() {
        if (!closed.compareAndSet(false, true)) {
            return
        }
        _status.value = ChannelSocketStatus.CLOSED
        val ws = wsRef.getAndSet(null)
        ws?.close(1000, "closed")
        val err = TerraScaleError(
            kind = TerraScaleErrorKind.ABORTED,
            code = "socket_closed",
            message = "The channel socket is closed.",
        )
        for (ch in channels.values) {
            ch.joined.completeExceptionally(err)
        }
        channels.clear()
        scope.cancel()
    }

    internal fun sendFrame(text: String) {
        if (text.toByteArray(Charsets.UTF_8).size > MAX_CHANNEL_FRAME_BYTES) {
            throw TerraScaleError(
                kind = TerraScaleErrorKind.INVALID,
                code = "frame_too_large",
                message = "Channel frames are limited to 64 KiB.",
            )
        }
        if (closed.get()) {
            throw lastError ?: TerraScaleError(
                kind = TerraScaleErrorKind.ABORTED,
                code = "socket_closed",
                message = "The channel socket is closed.",
            )
        }
        val ws = wsRef.get() ?: throw TerraScaleError(
            kind = TerraScaleErrorKind.NETWORK,
            code = "socket_closed",
            message = "The channel socket is reconnecting.",
        )
        ws.send(text)
    }

    internal fun leaveChannel(name: String) {
        val removed = channels.remove(name) ?: return
        if (!closed.get()) {
            val frame = buildJsonObject {
                put("op", JsonPrimitive("unsubscribe"))
                put("channel", JsonPrimitive(removed.name))
            }
            wsRef.get()?.send(frame.toString())
        }
    }

    private suspend fun openOnce(): Unit {
        val base = transport.baseUrl.trimEnd('/')
        val wsBase = when {
            base.startsWith("https://") -> "wss://${base.substring(8)}"
            base.startsWith("http://") -> "ws://${base.substring(7)}"
            else -> base
        }
        val cred = transport.resolveBatchCredential()
        val reqBuilder = Request.Builder().url("$wsBase$path")
        if (!cred.token.isNullOrEmpty()) {
            reqBuilder.header("Authorization", "Bearer ${cred.token}")
        }
        val opened = CompletableDeferred<Unit>()
        lateinit var socket: WebSocket
        socket = wsClient.newWebSocket(
            reqBuilder.build(),
            object : WebSocketListener() {
                override fun onOpen(webSocket: WebSocket, response: Response) {
                    if (closed.get()) {
                        webSocket.close(1000, "closed")
                        opened.complete(Unit)
                        return
                    }
                    wsRef.set(webSocket)
                    _status.value = ChannelSocketStatus.OPEN
                    for (ch in channels.values) {
                        ch.joined = CompletableDeferred()
                        val sub = buildJsonObject {
                            put("op", JsonPrimitive("subscribe"))
                            put("channel", JsonPrimitive(ch.name))
                        }
                        webSocket.send(sub.toString())
                        if (ch.hasTracked) {
                            val tr = buildJsonObject {
                                put("op", JsonPrimitive("track"))
                                put("channel", JsonPrimitive(ch.name))
                                put("data", ch.tracked ?: JsonNull)
                            }
                            webSocket.send(tr.toString())
                        }
                    }
                    opened.complete(Unit)
                }

                override fun onMessage(webSocket: WebSocket, text: String) {
                    if (wsRef.get() !== webSocket) {
                        return
                    }
                    val event = ChannelEvent.parse(text) ?: return
                    event.retryAfterMs?.let { retryAfterMs.set(it) }
                    if (event.op == ChannelEventOp.ERROR && event.channel.isEmpty() && event.code in FATAL_CHANNEL_CLOSE_REASONS) {
                        fatalReason.set(event.code)
                    }
                    channels[event.channel]?.onEvent(event)
                }

                override fun onClosing(webSocket: WebSocket, code: Int, reason: String) {
                    webSocket.close(code, reason)
                }

                override fun onClosed(webSocket: WebSocket, code: Int, reason: String) {
                    handleDisconnect(webSocket, reason, null)
                }

                override fun onFailure(webSocket: WebSocket, t: Throwable, response: Response?) {
                    val status = response?.code
                    if (!opened.isCompleted) {
                        val err = if (status == 401 || status == 403) {
                            TerraScaleError(
                                kind = TerraScaleErrorKind.HTTP,
                                code = if (status == 401) "unauthorized" else "forbidden",
                                message = "WebSocket upgrade failed with HTTP $status.",
                                status = status,
                            )
                        } else {
                            TerraScaleError(
                                kind = TerraScaleErrorKind.NETWORK,
                                code = "socket_closed",
                                message = t.message ?: "WebSocket connection failed.",
                            )
                        }
                        opened.completeExceptionally(err)
                        return
                    }
                    handleDisconnect(webSocket, "", status)
                }
            },
        )
        opened.await()
    }

    private fun handleDisconnect(webSocket: WebSocket, reason: String, httpStatus: Int?) {
        if (!wsRef.compareAndSet(webSocket, null) || closed.get()) {
            return
        }
        val fatal = fatalReason.getAndSet(null)
            ?: reason.takeIf { it in FATAL_CHANNEL_CLOSE_REASONS }
        if (fatal != null) {
            fail(TerraScaleError(kind = TerraScaleErrorKind.HTTP, code = fatal, message = "The connection was closed: $fatal."))
            return
        }
        if (httpStatus == 401 || httpStatus == 403) {
            fail(
                TerraScaleError(
                    kind = TerraScaleErrorKind.HTTP,
                    code = if (httpStatus == 401) "unauthorized" else "forbidden",
                    message = "WebSocket connection refused with HTTP $httpStatus.",
                    status = httpStatus,
                ),
            )
            return
        }
        if (!options.reconnect) {
            fail(TerraScaleError(kind = TerraScaleErrorKind.NETWORK, code = "socket_closed", message = "The channel socket closed."))
            return
        }
        scope.launch {
            reconnectLoop()
        }
    }

    private suspend fun reconnectLoop() {
        var attempt = 0
        while (!closed.get()) {
            val maxAttempts = options.maxReconnectAttempts
            if (maxAttempts != null && attempt >= maxAttempts) {
                fail(TerraScaleError(kind = TerraScaleErrorKind.NETWORK, code = "socket_closed", message = "Channel reconnect limit reached."))
                return
            }
            _status.value = ChannelSocketStatus.RECONNECTING
            val hint = retryAfterMs.getAndSet(0L)
            val delayMs = if (hint > 0L) {
                min(hint, 60_000L)
            } else {
                val cap = min(options.maxReconnectDelayMs, options.minReconnectDelayMs shl min(attempt, 10))
                (cap * 0.25 + Random.nextDouble() * cap * 0.75).toLong()
            }
            attempt++
            delay(delayMs)
            if (closed.get()) {
                return
            }
            try {
                openOnce()
                return
            } catch (err: TerraScaleError) {
                if (err.status == 401 || err.status == 403) {
                    fail(err)
                    return
                }
            } catch (_: Throwable) {
            }
        }
    }

    private fun fail(err: TerraScaleError) {
        if (!closed.compareAndSet(false, true)) {
            return
        }
        lastError = err
        _status.value = ChannelSocketStatus.CLOSED
        for (ch in channels.values) {
            ch.joined.completeExceptionally(err)
            ch.onEvent(ChannelEvent(op = ChannelEventOp.ERROR, channel = ch.name, code = err.code, message = err.message))
        }
        channels.clear()
        scope.cancel()
    }

    companion object {
        internal suspend fun connect(
            transport: TerraScaleTransport,
            projectId: String?,
            database: String,
            options: ChannelSocketOptions,
        ): ChannelSocket {
            val path = buildScopedPath(projectId, "databases", database, "channels", "socket")
            val socket = ChannelSocket(transport, path, options)
            socket.openOnce()
            return socket
        }
    }
}
