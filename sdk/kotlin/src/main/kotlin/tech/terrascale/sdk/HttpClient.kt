package tech.terrascale.sdk

import kotlinx.coroutines.suspendCancellableCoroutine
import okhttp3.Call
import okhttp3.Callback
import okhttp3.ConnectionPool
import okhttp3.Dispatcher
import okhttp3.MediaType.Companion.toMediaType
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.RequestBody
import okhttp3.RequestBody.Companion.toRequestBody
import okhttp3.Response
import okhttp3.brotli.BrotliInterceptor
import okio.BufferedSink
import okio.BufferedSource
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.Socket
import java.io.Closeable
import java.io.EOFException
import java.io.IOException
import java.util.concurrent.TimeUnit
import javax.net.SocketFactory
import kotlin.coroutines.resume
import kotlin.coroutines.resumeWithException

private val JSON_MEDIA_TYPE = "application/json".toMediaType()
private val EMPTY_BODY = ByteArray(0).toRequestBody(null)
private val EMPTY_SENT_ONCE = object : RequestBody() {
    override fun contentType() = null
    override fun contentLength() = 0L
    override fun isOneShot() = true
    override fun writeTo(sink: BufferedSink) {}
}

private object NoDelaySocketFactory : SocketFactory() {
    override fun createSocket(): Socket = Socket().apply { tcpNoDelay = true }

    override fun createSocket(host: String, port: Int): Socket =
        createSocket().apply { connect(InetSocketAddress(host, port)) }

    override fun createSocket(host: String, port: Int, localHost: InetAddress, localPort: Int): Socket =
        createSocket().apply {
            bind(InetSocketAddress(localHost, localPort))
            connect(InetSocketAddress(host, port))
        }

    override fun createSocket(host: InetAddress, port: Int): Socket =
        createSocket().apply { connect(InetSocketAddress(host, port)) }

    override fun createSocket(address: InetAddress, port: Int, localAddress: InetAddress, localPort: Int): Socket =
        createSocket().apply {
            bind(InetSocketAddress(localAddress, localPort))
            connect(InetSocketAddress(address, port))
        }
}

internal fun defaultOkHttpClient(): OkHttpClient {
    val dispatcher = Dispatcher().apply {
        maxRequests = 512
        maxRequestsPerHost = 64
    }
    return OkHttpClient.Builder()
        .dispatcher(dispatcher)
        .addInterceptor { chain ->
            if (chain.request().header("Range") == null) BrotliInterceptor.intercept(chain)
            else chain.proceed(chain.request())
        }
        .socketFactory(NoDelaySocketFactory)
        .connectionPool(ConnectionPool(64, 5, TimeUnit.MINUTES))
        .build()
}

private class SentOnceBytesBody(private val bytes: ByteArray, private val hasContentType: Boolean) : RequestBody() {
    override fun contentType() = if (hasContentType) null else JSON_MEDIA_TYPE

    override fun contentLength() = bytes.size.toLong()

    override fun isOneShot() = true

    override fun writeTo(sink: BufferedSink) {
        sink.write(bytes)
    }
}

internal class FastHttpResponse(
    val statusCode: Int,
    val reasonPhrase: String?,
    val bookmarkHeader: String?,
    val readTokenHeader: String?,
    val locationHeader: String?,
    val headers: Map<String, String>?,
    val bodyBytes: ByteArray,
)

private class CachedTimeoutClients(
    val timeoutMs: Long,
    val readClient: OkHttpClient,
    val writeClient: OkHttpClient,
)

class HttpResponseData(
    val statusCode: Int,
    val reasonPhrase: String?,
    val headers: Map<String, String>,
    val bodyBytes: ByteArray,
)

interface TerraScaleHttpClient {
    suspend fun execute(
        method: String,
        url: String,
        headers: Map<String, String>,
        bodyBytes: ByteArray?,
        timeoutMs: Long?,
    ): HttpResponseData

    fun close() {}
}

interface StreamingHttpResponse : Closeable {
    val statusCode: Int
    val reasonPhrase: String?
    val headers: Map<String, String>

    fun readLine(): String?

    fun readLine(maxLineBytes: Int): String? = readLine()

    fun readBody(): ByteArray

    fun cancel()
}

interface TerraScaleStreamingHttpClient : TerraScaleHttpClient {
    suspend fun openStream(
        method: String,
        url: String,
        headers: Map<String, String>,
        bodyBytes: ByteArray?,
        connectTimeoutMs: Long?,
        idleTimeoutMs: Long?,
    ): StreamingHttpResponse
}

internal class OkHttpStreamingResponse(
    private val call: Call,
    private val response: Response,
) : StreamingHttpResponse {
    override val statusCode: Int = response.code
    override val reasonPhrase: String? = response.message
    override val headers: Map<String, String> = lowercaseHeaders(response)

    internal fun okioSource(): BufferedSource? = response.body?.source()

    override fun readLine(): String? = readLine(DEFAULT_LIVE_MAX_EVENT_BYTES)

    override fun readLine(maxLineBytes: Int): String? {
        val source = response.body?.source() ?: return null
        if (source.exhausted()) {
            return null
        }
        val limit = maxLineBytes.coerceAtLeast(1).toLong()
        return try {
            source.readUtf8LineStrict(limit)
        } catch (_: EOFException) {
            if (source.buffer.size > limit) {
                throw TerraScaleError(
                    kind = TerraScaleErrorKind.PARSE,
                    code = "event_too_large",
                    message = "A live event line exceeded WatchOptions.maxEventBytes ($limit).",
                )
            }
            null
        }
    }

    override fun readBody(): ByteArray = response.body?.bytes() ?: ByteArray(0)

    override fun cancel() {
        call.cancel()
    }

    override fun close() {
        response.close()
    }
}

private fun lowercaseHeaders(response: Response): Map<String, String> {
    val h = response.headers
    val size = h.size
    if (size == 0) {
        return emptyMap()
    }
    val result = HashMap<String, String>(size * 2)
    var i = 0
    while (i < size) {
        result[lowercaseAscii(h.name(i))] = h.value(i)
        i++
    }
    return result
}

class OkHttpTerraScaleClient(
    internal val client: OkHttpClient = defaultOkHttpClient(),
    private val ownsClient: Boolean = false,
) : TerraScaleStreamingHttpClient {
    @Volatile
    private var cachedClients: CachedTimeoutClients? = null

    private fun clientsFor(timeoutMs: Long): CachedTimeoutClients {
        val existing = cachedClients
        if (existing != null && existing.timeoutMs == timeoutMs) {
            return existing
        }
        val readClient = client.newBuilder()
            .callTimeout(timeoutMs, TimeUnit.MILLISECONDS)
            .connectTimeout(timeoutMs, TimeUnit.MILLISECONDS)
            .readTimeout(timeoutMs, TimeUnit.MILLISECONDS)
            .writeTimeout(timeoutMs, TimeUnit.MILLISECONDS)
            .build()
        val writeClient = if (!readClient.followRedirects) {
            readClient
        } else {
            readClient.newBuilder().followRedirects(false).build()
        }
        val created = CachedTimeoutClients(timeoutMs, readClient, writeClient)
        cachedClients = created
        return created
    }

    private val fastClients = clientsFor(0L)

    override suspend fun openStream(
        method: String,
        url: String,
        headers: Map<String, String>,
        bodyBytes: ByteArray?,
        connectTimeoutMs: Long?,
        idleTimeoutMs: Long?,
    ): StreamingHttpResponse {
        val requestBuilder = Request.Builder().url(url)
        for ((name, value) in headers) {
            requestBuilder.header(name, value)
        }
        val body = when {
            bodyBytes != null -> bodyBytes.toRequestBody(JSON_MEDIA_TYPE)
            method == "POST" || method == "PUT" || method == "PATCH" -> EMPTY_BODY
            else -> null
        }
        requestBuilder.method(method, body)
        val connectMs = if (connectTimeoutMs != null && connectTimeoutMs > 0L) connectTimeoutMs else 0L
        val readMs = idleTimeoutMs?.coerceAtLeast(0L) ?: 0L
        val writeMs = connectTimeoutMs?.coerceAtLeast(0L) ?: 0L
        val builder = client.newBuilder()
            .callTimeout(0L, TimeUnit.MILLISECONDS)
            .readTimeout(readMs, TimeUnit.MILLISECONDS)
            .writeTimeout(writeMs, TimeUnit.MILLISECONDS)
            .connectTimeout(connectMs, TimeUnit.MILLISECONDS)
        val call = builder.build().newCall(requestBuilder.build())
        return suspendCancellableCoroutine { continuation ->
            continuation.invokeOnCancellation {
                call.cancel()
            }
            call.enqueue(
                object : Callback {
                    override fun onFailure(call: Call, e: IOException) {
                        if (continuation.isActive) {
                            continuation.resumeWithException(e)
                        }
                    }

                    override fun onResponse(call: Call, response: Response) {
                        if (continuation.isActive) {
                            continuation.resume(OkHttpStreamingResponse(call, response))
                        } else {
                            response.close()
                        }
                    }
                },
            )
        }
    }

    internal suspend fun executeFast(
        method: String,
        url: String,
        headers: Map<String, String>,
        bodyBytes: ByteArray?,
        timeoutMs: Long?,
        download: Boolean = false,
    ): FastHttpResponse {
        val requestBuilder = Request.Builder().url(url)
        for ((name, value) in headers) {
            requestBuilder.header(name, value)
        }
        val body = when {
            bodyBytes != null -> SentOnceBytesBody(bodyBytes, hasHeader(headers, "content-type"))
            method == "GET" || method == "HEAD" -> null
            else -> EMPTY_SENT_ONCE
        }
        requestBuilder.method(method, body)
        val sender = if (isWrite(method, url)) fastClients.writeClient else fastClients.readClient
        val call = sender.newCall(requestBuilder.build())
        if (timeoutMs != null && timeoutMs > 0L) {
            call.timeout().timeout(timeoutMs, TimeUnit.MILLISECONDS)
        } else {
            call.timeout().clearTimeout()
        }
        return suspendCancellableCoroutine { continuation ->
            continuation.invokeOnCancellation {
                call.cancel()
            }
            call.enqueue(
                object : Callback {
                    override fun onFailure(call: Call, e: IOException) {
                        if (continuation.isActive) {
                            continuation.resumeWithException(e)
                        }
                    }

                    override fun onResponse(call: Call, response: Response) {
                        try {
                            response.use { res ->
                                val code = res.code
                                val needAllHeaders = download || code !in 200..299 && code != 304
                                val bytes = res.body?.bytes() ?: ByteArray(0)
                                val result = FastHttpResponse(
                                    statusCode = code,
                                    reasonPhrase = res.message,
                                    bookmarkHeader = res.headers[BOOKMARK_HEADER],
                                    readTokenHeader = res.headers[READ_TOKEN_HEADER],
                                    locationHeader = if (code in 300..399) res.headers["location"] else null,
                                    headers = if (needAllHeaders) lowercaseHeaders(res) else null,
                                    bodyBytes = bytes,
                                )
                                if (continuation.isActive) {
                                    continuation.resume(result)
                                }
                            }
                        } catch (cause: Throwable) {
                            if (continuation.isActive) {
                                continuation.resumeWithException(cause)
                            }
                        }
                    }
                },
            )
        }
    }

    override suspend fun execute(
        method: String,
        url: String,
        headers: Map<String, String>,
        bodyBytes: ByteArray?,
        timeoutMs: Long?,
    ): HttpResponseData {
        val requestBuilder = Request.Builder().url(url)
        for ((name, value) in headers) {
            requestBuilder.header(name, value)
        }
        val body = when {
            bodyBytes != null -> SentOnceBytesBody(bodyBytes, hasHeader(headers, "content-type"))
            method == "GET" || method == "HEAD" -> null
            else -> EMPTY_SENT_ONCE
        }
        requestBuilder.method(method, body)
        val normalizedTimeout = if (timeoutMs != null && timeoutMs > 0L) timeoutMs else 0L
        val pair = clientsFor(normalizedTimeout)
        val sender = if (isWrite(method, url)) pair.writeClient else pair.readClient
        val call = sender.newCall(requestBuilder.build())
        return suspendCancellableCoroutine { continuation ->
            continuation.invokeOnCancellation {
                call.cancel()
            }
            call.enqueue(
                object : Callback {
                    override fun onFailure(call: Call, e: IOException) {
                        if (continuation.isActive) {
                            continuation.resumeWithException(e)
                        }
                    }

                    override fun onResponse(call: Call, response: Response) {
                        try {
                            response.use { res ->
                                val responseHeaders = lowercaseHeaders(res)
                                val bytes = res.body?.bytes() ?: ByteArray(0)
                                val result = HttpResponseData(
                                    statusCode = res.code,
                                    reasonPhrase = res.message,
                                    headers = responseHeaders,
                                    bodyBytes = bytes,
                                )
                                if (continuation.isActive) {
                                    continuation.resume(result)
                                }
                            }
                        } catch (cause: Throwable) {
                            if (continuation.isActive) {
                                continuation.resumeWithException(cause)
                            }
                        }
                    }
                },
            )
        }
    }

    override fun close() {
        if (ownsClient) {
            client.dispatcher.executorService.shutdown()
            client.connectionPool.evictAll()
            client.cache?.close()
        }
    }
}
