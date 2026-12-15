package tech.terrascale.sdk

import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.delay
import kotlinx.coroutines.suspendCancellableCoroutine
import kotlinx.serialization.DeserializationStrategy
import kotlinx.serialization.SerializationException
import kotlinx.serialization.json.Json
import okhttp3.Call
import okhttp3.Callback
import okhttp3.MediaType.Companion.toMediaType
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.RequestBody.Companion.toRequestBody
import okhttp3.Response
import java.io.Closeable
import java.io.IOException
import java.io.InterruptedIOException
import java.net.SocketTimeoutException
import java.nio.charset.StandardCharsets
import java.util.Locale
import java.util.concurrent.TimeUnit
import kotlin.coroutines.resume
import kotlin.coroutines.resumeWithException
import kotlin.math.min
import kotlin.random.Random

const val DEFAULT_TIMEOUT_MS: Long = 30_000L
const val DEFAULT_MAX_ATTEMPTS: Int = 3
const val MAX_RETRY_AFTER_SECONDS: Int = 5
const val BOOKMARK_HEADER: String = "x-terrascale-bookmark"

private const val BASE_RETRY_DELAY_MS: Long = 100L
private const val MAX_RETRY_DELAY_MS: Long = 2_000L
private val JSON_MEDIA_TYPE = "application/json".toMediaType()
private val EMPTY_BODY = ByteArray(0).toRequestBody(null)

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

    override fun readLine(): String? = response.body?.source()?.readUtf8Line()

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
    private val client: OkHttpClient = OkHttpClient(),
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
        if (connectTimeoutMs != null && connectTimeoutMs > 0L) {
            builder.connectTimeout(connectTimeoutMs, TimeUnit.MILLISECONDS)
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
            bodyBytes != null -> bodyBytes.toRequestBody(JSON_MEDIA_TYPE)
            method == "POST" || method == "PUT" || method == "PATCH" -> EMPTY_BODY
            else -> null
        }
        requestBuilder.method(method, body)
        val effectiveClient = if (timeoutMs != null && timeoutMs > 0L) {
            client.newBuilder().callTimeout(timeoutMs, TimeUnit.MILLISECONDS).build()
        } else {
            client
        }
        val call = effectiveClient.newCall(requestBuilder.build())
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

internal class SessionState(token: String?, bookmark: String?) {
    private val lock = Any()
    private var tokenValue: String? = token
    private var bookmarkValue: String? = bookmark?.trim()?.takeIf { it.isNotEmpty() }
    private var revisionValue: Long = 1L

    val token: String?
        get() = synchronized(lock) { tokenValue }

    val bookmark: String?
        get() = synchronized(lock) { bookmarkValue }

    val revision: Long
        get() = synchronized(lock) { revisionValue }

    fun setToken(value: String?) {
        synchronized(lock) {
            if (value != tokenValue) {
                revisionValue++
            }
            tokenValue = value
        }
    }

    fun setBookmark(value: String?) {
        val normalized = value?.trim()?.takeIf { it.isNotEmpty() }
        synchronized(lock) {
            bookmarkValue = normalized
        }
    }

    fun observeBookmark(value: String?) {
        val normalized = value?.trim()?.takeIf { it.isNotEmpty() } ?: return
        synchronized(lock) {
            bookmarkValue = normalized
        }
    }
}

internal class TerraScaleTransport(
    rawBaseUrl: String,
    token: String? = null,
    private val tokenSource: TokenSource? = null,
    private val exclusiveToken: Boolean = false,
    headers: Map<String, String> = emptyMap(),
    private val timeoutMs: Long? = DEFAULT_TIMEOUT_MS,
    maxAttempts: Int = DEFAULT_MAX_ATTEMPTS,
    bookmark: String? = null,
    private val forwardBookmarks: Boolean = true,
    private val httpClient: TerraScaleHttpClient,
    private val ownsHttpClient: Boolean,
    val json: Json = defaultTerraScaleJson,
) {
    val baseUrl: String = validateAndNormalizeBaseUrl(rawBaseUrl)
    private val session = SessionState(token = token, bookmark = bookmark)
    private val defaultHeaders: Map<String, String> = validateAndCopyHeaders(headers)
    private val maxAttempts: Int = maxAttempts.coerceAtLeast(1)

    val token: String?
        get() = session.token

    val bookmark: String?
        get() = session.bookmark

    fun setToken(value: String?) {
        session.setToken(value)
    }

    fun setBookmark(value: String?) {
        session.setBookmark(value)
    }

    fun withToken(value: String?): TerraScaleTransport {
        return TerraScaleTransport(
            rawBaseUrl = baseUrl,
            token = value,
            tokenSource = null,
            exclusiveToken = true,
            headers = defaultHeaders,
            timeoutMs = timeoutMs,
            maxAttempts = maxAttempts,
            bookmark = session.bookmark,
            forwardBookmarks = forwardBookmarks,
            httpClient = httpClient,
            ownsHttpClient = false,
            json = json,
        )
    }

    fun withHeaders(headers: Map<String, String>): TerraScaleTransport {
        val merged = mergeHeaders(defaultHeaders, headers)
        return TerraScaleTransport(
            rawBaseUrl = baseUrl,
            token = session.token,
            tokenSource = tokenSource,
            exclusiveToken = exclusiveToken,
            headers = merged,
            timeoutMs = timeoutMs,
            maxAttempts = maxAttempts,
            bookmark = session.bookmark,
            forwardBookmarks = forwardBookmarks,
            httpClient = httpClient,
            ownsHttpClient = false,
            json = json,
        )
    }

    fun close() {
        if (ownsHttpClient) {
            httpClient.close()
        }
    }

    suspend fun <R> sendJson(
        method: String,
        path: String,
        query: List<Pair<String, String>> = emptyList(),
        bodyText: String? = null,
        idempotent: Boolean? = null,
        options: RequestOptions? = null,
        deserializer: DeserializationStrategy<R>,
    ): R {
        val requestHeaders = mergeHeaders(defaultHeaders, options?.headers)
        val hasAuthOverride = hasHeader(requestHeaders, "authorization")
        val hasAccept = hasHeader(requestHeaders, "accept")
        val hasBookmarkHeader = hasHeader(requestHeaders, BOOKMARK_HEADER)
        val url = buildRequestUrl(baseUrl, path, query)
        val bodyBytes = bodyText?.toByteArray(StandardCharsets.UTF_8)
        val isIdempotent = idempotent ?: (method == "GET" || method == "HEAD")
        val resolvedMaxAttempts = (options?.maxAttempts ?: maxAttempts).coerceAtLeast(1)
        val effectiveTimeoutMs = options?.timeoutMs ?: timeoutMs
        val deadlineMs = if (effectiveTimeoutMs != null && effectiveTimeoutMs > 0L) {
            System.currentTimeMillis() + effectiveTimeoutMs
        } else {
            null
        }
        val startRevision = session.revision

        var refreshed = false
        var renewedToken: String? = null
        var attempt = 1

        while (true) {
            if (session.revision != startRevision) {
                throw TerraScaleError(
                    kind = TerraScaleErrorKind.ABORTED,
                    code = "aborted",
                    message = "Request was aborted because the session token changed.",
                )
            }
            val resolvedAuth = resolveToken(renewedToken)
            val bearer = resolvedAuth.token
            if (bearer != null && !isValidHeaderValue(bearer)) {
                throw TerraScaleError(
                    kind = if (resolvedAuth.fromProvider) TerraScaleErrorKind.NETWORK else TerraScaleErrorKind.INVALID,
                    code = if (resolvedAuth.fromProvider) "token_unavailable" else "invalid_request",
                    message = if (resolvedAuth.fromProvider) {
                        "The token provider returned a token that is not a valid HTTP header value."
                    } else {
                        "The supplied token is not a valid HTTP header value; the request was not sent."
                    },
                )
            }

            val remainingMs = remainingTimeoutMs(deadlineMs, effectiveTimeoutMs)
            val outgoingHeaders = LinkedHashMap<String, String>(requestHeaders)
            if (!hasAccept) {
                outgoingHeaders["Accept"] = "application/json"
            }
            if (bodyBytes != null && !hasHeader(outgoingHeaders, "content-type")) {
                outgoingHeaders["Content-Type"] = "application/json"
            }
            if (!hasAuthOverride && bearer != null) {
                outgoingHeaders["Authorization"] = "Bearer $bearer"
            }
            val currentBookmark = session.bookmark
            if (forwardBookmarks && !hasBookmarkHeader && currentBookmark != null) {
                outgoingHeaders["X-TerraScale-Bookmark"] = currentBookmark
            }

            try {
                val response = executeOnce(
                    method = method,
                    url = url,
                    headers = outgoingHeaders,
                    bodyBytes = bodyBytes,
                    remainingMs = remainingMs,
                    configuredTimeoutMs = effectiveTimeoutMs,
                )
                session.observeBookmark(response.headers[BOOKMARK_HEADER])
                val text = String(response.bodyBytes, StandardCharsets.UTF_8)
                if (response.statusCode in 200..299) {
                    return decodeJsonResponse(text, response.statusCode, deserializer)
                }
                throw parseHttpError(
                    status = response.statusCode,
                    reasonPhrase = response.reasonPhrase,
                    headers = response.headers,
                    bodyText = text,
                )
            } catch (error: TerraScaleError) {
                if (error.kind == TerraScaleErrorKind.HTTP &&
                    error.status == 401 &&
                    resolvedAuth.fromProvider &&
                    !hasAuthOverride &&
                    !refreshed
                ) {
                    refreshed = true
                    val source = tokenSource
                    if (source != null) {
                        val latest = source.last
                        val next = if (latest != null && latest != bearer) {
                            latest
                        } else {
                            try {
                                source.refresh()
                            } catch (_: TerraScaleError) {
                                null
                            }
                        }
                        if (!next.isNullOrEmpty() && next != bearer) {
                            renewedToken = next
                            continue
                        }
                    }
                }
                val verdict = judgeRetry(error, isIdempotent)
                val annotated = error.withRetryInfo(
                    retryable = verdict.retry,
                    outcomeUnknown = verdict.outcomeUnknown,
                )
                if (!verdict.retry || attempt >= resolvedMaxAttempts) {
                    throw annotated
                }
                val delayMs = retryDelayMs(error, attempt) ?: throw annotated
                if (deadlineMs != null && System.currentTimeMillis() + delayMs >= deadlineMs) {
                    throw annotated
                }
                if (delayMs > 0L) {
                    delay(delayMs)
                }
                attempt++
            }
        }
    }

    suspend fun openStream(
        method: String,
        path: String,
        bodyText: String?,
        options: RequestOptions?,
        idleTimeoutMs: Long?,
    ): StreamingHttpResponse {
        val streamingClient = httpClient as? TerraScaleStreamingHttpClient
            ?: throw TerraScaleError(
                kind = TerraScaleErrorKind.INVALID,
                code = "streaming_unsupported",
                message = "The configured HTTP client does not support streaming responses.",
            )
        val requestHeaders = mergeHeaders(defaultHeaders, options?.headers)
        val hasAuthOverride = hasHeader(requestHeaders, "authorization")
        val hasBookmarkHeader = hasHeader(requestHeaders, BOOKMARK_HEADER)
        val url = buildRequestUrl(baseUrl, path, emptyList())
        val bodyBytes = bodyText?.toByteArray(StandardCharsets.UTF_8)
        val connectTimeoutMs = options?.timeoutMs ?: timeoutMs
        var refreshed = false
        var renewedToken: String? = null
        while (true) {
            val resolvedAuth = resolveToken(renewedToken)
            val bearer = resolvedAuth.token
            if (bearer != null && !isValidHeaderValue(bearer)) {
                throw TerraScaleError(
                    kind = if (resolvedAuth.fromProvider) TerraScaleErrorKind.NETWORK else TerraScaleErrorKind.INVALID,
                    code = if (resolvedAuth.fromProvider) "token_unavailable" else "invalid_request",
                    message = if (resolvedAuth.fromProvider) {
                        "The token provider returned a token that is not a valid HTTP header value."
                    } else {
                        "The supplied token is not a valid HTTP header value; the request was not sent."
                    },
                )
            }
            val outgoingHeaders = LinkedHashMap<String, String>(requestHeaders)
            outgoingHeaders.keys.removeAll { it.lowercase(Locale.ROOT) == "accept" }
            outgoingHeaders["Accept"] = "text/event-stream"
            if (bodyBytes != null && !hasHeader(outgoingHeaders, "content-type")) {
                outgoingHeaders["Content-Type"] = "application/json"
            }
            if (!hasAuthOverride && bearer != null) {
                outgoingHeaders["Authorization"] = "Bearer $bearer"
            }
            val currentBookmark = session.bookmark
            if (forwardBookmarks && !hasBookmarkHeader && currentBookmark != null) {
                outgoingHeaders["X-TerraScale-Bookmark"] = currentBookmark
            }
            val response = try {
                streamingClient.openStream(
                    method = method,
                    url = url,
                    headers = outgoingHeaders,
                    bodyBytes = bodyBytes,
                    connectTimeoutMs = connectTimeoutMs,
                    idleTimeoutMs = idleTimeoutMs,
                )
            } catch (ce: CancellationException) {
                throw ce
            } catch (error: TerraScaleError) {
                throw error
            } catch (cause: Throwable) {
                throw streamFailure(cause, connectTimeoutMs)
            }
            session.observeBookmark(response.headers[BOOKMARK_HEADER])
            if (response.statusCode in 200..299) {
                return response
            }
            val text = try {
                String(response.readBody(), StandardCharsets.UTF_8)
            } catch (_: IOException) {
                ""
            } finally {
                response.close()
            }
            val error = parseHttpError(
                status = response.statusCode,
                reasonPhrase = response.reasonPhrase,
                headers = response.headers,
                bodyText = text,
            )
            if (error.status == 401 && resolvedAuth.fromProvider && !hasAuthOverride && !refreshed) {
                refreshed = true
                val source = tokenSource
                if (source != null) {
                    val latest = source.last
                    val next = if (latest != null && latest != bearer) {
                        latest
                    } else {
                        try {
                            source.refresh()
                        } catch (_: TerraScaleError) {
                            null
                        }
                    }
                    if (!next.isNullOrEmpty() && next != bearer) {
                        renewedToken = next
                        continue
                    }
                }
            }
            throw error
        }
    }

    private suspend fun resolveToken(renewedToken: String?): ResolvedToken {
        if (renewedToken != null) {
            return ResolvedToken(token = renewedToken, fromProvider = true)
        }
        val staticToken = session.token
        if (exclusiveToken) {
            if (staticToken.isNullOrEmpty()) {
                throw TerraScaleError(
                    kind = TerraScaleErrorKind.INVALID,
                    code = "empty_token",
                    message = "The supplied token is empty; the request was not sent.",
                )
            }
            return ResolvedToken(token = staticToken, fromProvider = false)
        }
        if (!staticToken.isNullOrEmpty()) {
            return ResolvedToken(token = staticToken, fromProvider = false)
        }
        val source = tokenSource
        if (source != null) {
            return ResolvedToken(token = source.get(), fromProvider = true)
        }
        return ResolvedToken(token = null, fromProvider = false)
    }

    private fun remainingTimeoutMs(deadlineMs: Long?, configuredTimeoutMs: Long?): Long? {
        if (deadlineMs == null) {
            return null
        }
        val remaining = deadlineMs - System.currentTimeMillis()
        if (remaining <= 0L) {
            throw TerraScaleError(
                kind = TerraScaleErrorKind.TIMEOUT,
                code = "timeout",
                message = "Request timed out after ${configuredTimeoutMs ?: 0L}ms.",
                retryable = true,
            )
        }
        return remaining
    }

    private suspend fun executeOnce(
        method: String,
        url: String,
        headers: Map<String, String>,
        bodyBytes: ByteArray?,
        remainingMs: Long?,
        configuredTimeoutMs: Long?,
    ): HttpResponseData {
        return try {
            httpClient.execute(
                method = method,
                url = url,
                headers = headers,
                bodyBytes = bodyBytes,
                timeoutMs = remainingMs,
            )
        } catch (ce: CancellationException) {
            throw ce
        } catch (error: TerraScaleError) {
            throw error
        } catch (cause: SocketTimeoutException) {
            val ms = configuredTimeoutMs ?: remainingMs ?: 0L
            throw TerraScaleError(
                kind = TerraScaleErrorKind.TIMEOUT,
                code = "timeout",
                message = "Request timed out after ${ms}ms.",
                cause = cause,
            )
        } catch (cause: InterruptedIOException) {
            val ms = configuredTimeoutMs ?: remainingMs ?: 0L
            throw TerraScaleError(
                kind = TerraScaleErrorKind.TIMEOUT,
                code = "timeout",
                message = "Request timed out after ${ms}ms.",
                cause = cause,
            )
        } catch (cause: IOException) {
            throw TerraScaleError(
                kind = TerraScaleErrorKind.NETWORK,
                code = "network_error",
                message = "Network request failed: ${cause.message ?: cause}",
                cause = cause,
            )
        } catch (cause: Throwable) {
            throw TerraScaleError(
                kind = TerraScaleErrorKind.NETWORK,
                code = "network_error",
                message = "Network request failed: ${cause.message ?: cause}",
                cause = cause,
            )
        }
    }

    private fun <R> decodeJsonResponse(
        text: String,
        status: Int,
        deserializer: DeserializationStrategy<R>,
    ): R {
        if (text.isBlank()) {
            throw TerraScaleError(
                kind = TerraScaleErrorKind.PARSE,
                code = "empty_response",
                message = "Expected a JSON response body but the body was empty.",
                status = status,
            )
        }
        return try {
            json.decodeFromString(deserializer, text)
        } catch (cause: SerializationException) {
            throw TerraScaleError(
                kind = TerraScaleErrorKind.PARSE,
                code = "invalid_json",
                message = "Failed to parse JSON response: ${cause.message ?: cause}",
                status = status,
                cause = cause,
            )
        } catch (cause: IllegalArgumentException) {
            throw TerraScaleError(
                kind = TerraScaleErrorKind.PARSE,
                code = "invalid_json",
                message = "Failed to parse JSON response: ${cause.message ?: cause}",
                status = status,
                cause = cause,
            )
        }
    }
}

internal fun streamFailure(cause: Throwable, timeoutMs: Long?): TerraScaleError {
    return when (cause) {
        is TerraScaleError -> cause
        is SocketTimeoutException, is InterruptedIOException -> TerraScaleError(
            kind = TerraScaleErrorKind.TIMEOUT,
            code = "timeout",
            message = "Stream timed out after ${timeoutMs ?: 0L}ms.",
            retryable = true,
            cause = cause,
        )
        else -> TerraScaleError(
            kind = TerraScaleErrorKind.NETWORK,
            code = "network_error",
            message = "Network request failed: ${cause.message ?: cause}",
            retryable = true,
            cause = cause,
        )
    }
}

private data class ResolvedToken(val token: String?, val fromProvider: Boolean)

private data class RetryVerdict(val retry: Boolean, val outcomeUnknown: Boolean)

private fun judgeRetry(error: TerraScaleError, idempotent: Boolean): RetryVerdict {
    return when (error.kind) {
        TerraScaleErrorKind.HTTP -> {
            if (NON_RETRYABLE_ERROR_CODES.contains(error.code)) {
                RetryVerdict(retry = false, outcomeUnknown = false)
            } else if (error.status == 429) {
                RetryVerdict(retry = true, outcomeUnknown = false)
            } else if (error.status == 502 || error.status == 503 || error.status == 504) {
                if (idempotent) {
                    RetryVerdict(retry = true, outcomeUnknown = false)
                } else {
                    RetryVerdict(retry = false, outcomeUnknown = true)
                }
            } else {
                RetryVerdict(retry = false, outcomeUnknown = false)
            }
        }
        TerraScaleErrorKind.NETWORK,
        TerraScaleErrorKind.TIMEOUT,
        -> if (idempotent) {
            RetryVerdict(retry = true, outcomeUnknown = false)
        } else {
            RetryVerdict(retry = false, outcomeUnknown = true)
        }
        TerraScaleErrorKind.ABORTED,
        TerraScaleErrorKind.PARSE,
        TerraScaleErrorKind.INVALID,
        -> RetryVerdict(retry = false, outcomeUnknown = false)
    }
}

private fun retryDelayMs(error: TerraScaleError, attempt: Int): Long? {
    val hinted = error.retryAfterSeconds
    if (hinted != null) {
        return if (hinted > MAX_RETRY_AFTER_SECONDS) null else hinted * 1000L
    }
    val shift = (attempt - 1).coerceIn(0, 16)
    val ceiling = min(MAX_RETRY_DELAY_MS, BASE_RETRY_DELAY_MS * (1L shl shift))
    return (Random.nextDouble() * ceiling).toLong()
}

private fun validateAndCopyHeaders(headers: Map<String, String>): Map<String, String> {
    if (headers.isEmpty()) {
        return emptyMap()
    }
    val copy = LinkedHashMap<String, String>(headers.size)
    for ((name, value) in headers) {
        if (!isValidHeaderName(name) || !isValidHeaderValue(value)) {
            val subject = if (isValidHeaderName(name)) "The $name header" else "A header"
            throw TerraScaleError(
                kind = TerraScaleErrorKind.INVALID,
                code = "invalid_request",
                message = "$subject has a name or value that is not valid in HTTP; the request was not sent.",
            )
        }
        val lower = name.lowercase(Locale.ROOT)
        copy.keys.removeAll { it.lowercase(Locale.ROOT) == lower }
        copy[name] = value
    }
    return copy
}

private fun mergeHeaders(base: Map<String, String>, extra: Map<String, String>?): Map<String, String> {
    if (extra.isNullOrEmpty()) {
        return base
    }
    val merged = LinkedHashMap<String, String>(base)
    val validated = validateAndCopyHeaders(extra)
    for ((name, value) in validated) {
        val lower = name.lowercase(Locale.ROOT)
        merged.keys.removeAll { it.lowercase(Locale.ROOT) == lower }
        merged[name] = value
    }
    return merged
}

private fun hasHeader(headers: Map<String, String>, lowerName: String): Boolean {
    return headers.keys.any { it.lowercase(Locale.ROOT) == lowerName }
}

internal val defaultTerraScaleJson: Json = Json {
    ignoreUnknownKeys = true
    encodeDefaults = true
}
