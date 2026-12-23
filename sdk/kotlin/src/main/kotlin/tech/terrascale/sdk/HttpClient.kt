package tech.terrascale.sdk

import kotlinx.coroutines.suspendCancellableCoroutine
import okhttp3.Call
import okhttp3.Callback
import okhttp3.ConnectionPool
import okhttp3.MediaType.Companion.toMediaType
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.RequestBody
import okhttp3.RequestBody.Companion.toRequestBody
import okhttp3.Response
import okio.BufferedSink
import java.io.Closeable
import java.io.EOFException
import java.io.IOException
import java.util.Locale
import java.util.concurrent.TimeUnit
import kotlin.coroutines.resume
import kotlin.coroutines.resumeWithException

private val JSON_MEDIA_TYPE = "application/json".toMediaType()
private val EMPTY_BODY = ByteArray(0).toRequestBody(null)

internal fun defaultOkHttpClient(): OkHttpClient =
    OkHttpClient.Builder().connectionPool(ConnectionPool(5, 100, TimeUnit.SECONDS)).build()

private class SentOnceBody(private val body: RequestBody) : RequestBody() {
    override fun contentType() = body.contentType()

    override fun contentLength() = body.contentLength()

    override fun isOneShot() = true

    override fun writeTo(sink: BufferedSink) = body.writeTo(sink)
}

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

private class OkHttpStreamingResponse(
    private val call: Call,
    private val response: Response,
) : StreamingHttpResponse {
    override val statusCode: Int = response.code
    override val reasonPhrase: String? = response.message
    override val headers: Map<String, String> = lowercaseHeaders(response)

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
    val result = LinkedHashMap<String, String>()
    for (i in 0 until response.headers.size) {
        result[response.headers.name(i).lowercase(Locale.ROOT)] = response.headers.value(i)
    }
    return result
}

class OkHttpTerraScaleClient(
    private val client: OkHttpClient = defaultOkHttpClient(),
    private val ownsClient: Boolean = false,
) : TerraScaleStreamingHttpClient {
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
        val builder = client.newBuilder()
            .callTimeout(0L, TimeUnit.MILLISECONDS)
            .readTimeout(idleTimeoutMs?.coerceAtLeast(0L) ?: 0L, TimeUnit.MILLISECONDS)
            .writeTimeout(connectTimeoutMs?.coerceAtLeast(0L) ?: 0L, TimeUnit.MILLISECONDS)
        if (connectTimeoutMs != null && connectTimeoutMs > 0L) {
            builder.connectTimeout(connectTimeoutMs, TimeUnit.MILLISECONDS)
        } else {
            builder.connectTimeout(0L, TimeUnit.MILLISECONDS)
        }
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
            bodyBytes != null -> SentOnceBody(bodyBytes.toRequestBody(JSON_MEDIA_TYPE))
            method == "GET" || method == "HEAD" -> null
            else -> SentOnceBody(EMPTY_BODY)
        }
        requestBuilder.method(method, body)
        val effectiveClient = if (timeoutMs != null && timeoutMs > 0L) {
            client.newBuilder()
                .callTimeout(timeoutMs, TimeUnit.MILLISECONDS)
                .connectTimeout(timeoutMs, TimeUnit.MILLISECONDS)
                .readTimeout(timeoutMs, TimeUnit.MILLISECONDS)
                .writeTimeout(timeoutMs, TimeUnit.MILLISECONDS)
                .build()
        } else {
            client.newBuilder()
                .callTimeout(0L, TimeUnit.MILLISECONDS)
                .connectTimeout(0L, TimeUnit.MILLISECONDS)
                .readTimeout(0L, TimeUnit.MILLISECONDS)
                .writeTimeout(0L, TimeUnit.MILLISECONDS)
                .build()
        }
        val sender = if (isWrite(method, url)) {
            effectiveClient.newBuilder().followRedirects(false).build()
        } else {
            effectiveClient
        }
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
