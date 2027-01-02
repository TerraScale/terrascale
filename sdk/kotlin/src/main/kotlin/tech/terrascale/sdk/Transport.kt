package tech.terrascale.sdk

import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.delay
import kotlinx.serialization.DeserializationStrategy
import kotlinx.serialization.SerializationException
import kotlinx.serialization.json.Json
import java.io.IOException
import java.io.InterruptedIOException
import java.net.SocketTimeoutException
import java.nio.charset.StandardCharsets
import kotlin.math.min
import kotlin.random.Random

const val DEFAULT_TIMEOUT_MS: Long = 30_000L
const val DEFAULT_MAX_ATTEMPTS: Int = 3
const val MAX_RETRY_AFTER_SECONDS: Int = 5
const val BOOKMARK_HEADER: String = "x-terrascale-bookmark"

private const val BASE_RETRY_DELAY_MS: Long = 100L
private const val MAX_RETRY_DELAY_MS: Long = 2_000L

internal class TerraScaleTransport private constructor(
    val baseUrl: String,
    private val session: SessionState,
    private val tokenSource: TokenSource?,
    private val exclusiveToken: Boolean,
    private val defaultHeaders: Map<String, String>,
    private val timeoutMs: Long?,
    private val maxAttempts: Int,
    private val forwardBookmarks: Boolean,
    private val httpClient: TerraScaleHttpClient,
    private val ownsHttpClient: Boolean,
    val json: Json,
    val autoBatch: Boolean,
    val queueBatchers: QueueAutoBatcherRegistry,
) {
    private val hasDefaultAuth: Boolean = hasHeader(defaultHeaders, "authorization")
    private val hasDefaultAccept: Boolean = hasHeader(defaultHeaders, "accept")
    private val hasDefaultContentType: Boolean = hasHeader(defaultHeaders, "content-type")
    private val hasDefaultBookmark: Boolean = hasHeader(defaultHeaders, BOOKMARK_HEADER)
    private val okHttpClient: OkHttpTerraScaleClient? = httpClient as? OkHttpTerraScaleClient

    constructor(
        rawBaseUrl: String,
        token: String? = null,
        tokenSource: TokenSource? = null,
        exclusiveToken: Boolean = false,
        headers: Map<String, String> = emptyMap(),
        timeoutMs: Long? = DEFAULT_TIMEOUT_MS,
        maxAttempts: Int = DEFAULT_MAX_ATTEMPTS,
        bookmark: String? = null,
        forwardBookmarks: Boolean = true,
        httpClient: TerraScaleHttpClient,
        ownsHttpClient: Boolean,
        json: Json = defaultTerraScaleJson,
        autoBatch: Boolean = true,
    ) : this(
        baseUrl = validateAndNormalizeBaseUrl(rawBaseUrl),
        session = SessionState(token = token, bookmark = bookmark),
        tokenSource = tokenSource,
        exclusiveToken = exclusiveToken,
        defaultHeaders = validateAndCopyHeaders(headers),
        timeoutMs = timeoutMs,
        maxAttempts = maxAttempts.coerceAtLeast(1),
        forwardBookmarks = forwardBookmarks,
        httpClient = httpClient,
        ownsHttpClient = ownsHttpClient,
        json = json,
        autoBatch = autoBatch,
        queueBatchers = QueueAutoBatcherRegistry(),
    )

    val token: String?
        get() = session.token

    val bookmark: String?
        get() = session.bookmark

    val sessionRevision: Long
        get() = session.revision

    fun onSessionChange(listener: () -> Unit): () -> Unit = session.onSessionChange(listener)

    fun setToken(value: String?) {
        session.setToken(value)
    }

    fun setBookmark(value: String?) {
        session.setBookmark(value)
    }

    fun withToken(value: String?): TerraScaleTransport {
        return TerraScaleTransport(
            baseUrl = baseUrl,
            session = SessionState(token = value, bookmark = null),
            tokenSource = null,
            exclusiveToken = true,
            defaultHeaders = defaultHeaders,
            timeoutMs = timeoutMs,
            maxAttempts = maxAttempts,
            forwardBookmarks = forwardBookmarks,
            httpClient = httpClient,
            ownsHttpClient = false,
            json = json,
            autoBatch = autoBatch,
            queueBatchers = queueBatchers,
        )
    }

    fun withHeaders(headers: Map<String, String>): TerraScaleTransport {
        val merged = mergeHeaders(defaultHeaders, headers)
        return TerraScaleTransport(
            baseUrl = baseUrl,
            session = session,
            tokenSource = tokenSource,
            exclusiveToken = exclusiveToken,
            defaultHeaders = merged,
            timeoutMs = timeoutMs,
            maxAttempts = maxAttempts,
            forwardBookmarks = forwardBookmarks,
            httpClient = httpClient,
            ownsHttpClient = false,
            json = json,
            autoBatch = autoBatch,
            queueBatchers = queueBatchers,
        )
    }

    fun close() {
        queueBatchers.close()
        if (ownsHttpClient) {
            httpClient.close()
        }
    }

    suspend fun resolveBatchCredential(): BatchCredential {
        val startRevision = session.revision
        val resolved = resolveToken(null)
        return BatchCredential(
            revision = startRevision,
            token = resolved.token,
            fromProvider = resolved.fromProvider,
        )
    }

    internal fun webSocketClient(pingIntervalMs: Long): okhttp3.OkHttpClient {
        val base = okHttpClient?.client ?: defaultOkHttpClient()
        return base.newBuilder()
            .readTimeout(0, java.util.concurrent.TimeUnit.MILLISECONDS)
            .pingInterval(pingIntervalMs.coerceAtLeast(1_000L), java.util.concurrent.TimeUnit.MILLISECONDS)
            .build()
    }

    suspend fun <R> sendJson(
        method: String,
        path: String,
        query: List<Pair<String, String>> = emptyList(),
        bodyText: String? = null,
        idempotent: Boolean? = null,
        options: RequestOptions? = null,
        deserializer: DeserializationStrategy<R>,
        precomputedScope: String? = null,
        precomputedInferred: Boolean? = null,
    ): R = sendJsonEncoded(
        method = method,
        path = path,
        encodedQuery = if (query.isEmpty()) null else encodeQueryString(query),
        bodyText = bodyText,
        idempotent = idempotent,
        options = options,
        deserializer = deserializer,
        precomputedScope = precomputedScope,
        precomputedInferred = precomputedInferred,
    )

    suspend fun <R> sendJsonEncoded(
        method: String,
        path: String,
        encodedQuery: String? = null,
        bodyText: String? = null,
        idempotent: Boolean? = null,
        options: RequestOptions? = null,
        deserializer: DeserializationStrategy<R>,
        precomputedScope: String? = null,
        precomputedInferred: Boolean? = null,
    ): R {
        return sendJsonBytes(
            method = method,
            path = path,
            encodedQuery = encodedQuery,
            precomputedScope = precomputedScope,
            precomputedInferred = precomputedInferred,
            bodyBytes = bodyText?.toByteArray(StandardCharsets.UTF_8),
            idempotent = idempotent,
            options = options,
            deserializer = deserializer,
            expectedRevision = null,
        )
    }

    suspend fun <R> sendJsonBytes(
        method: String,
        path: String,
        query: List<Pair<String, String>> = emptyList(),
        bodyBytes: ByteArray? = null,
        idempotent: Boolean? = null,
        options: RequestOptions? = null,
        deserializer: DeserializationStrategy<R>,
        expectedRevision: Long? = null,
        encodedQuery: String? = if (query.isEmpty()) null else encodeQueryString(query),
        precomputedScope: String? = null,
        precomputedInferred: Boolean? = null,
        requestBaseUrl: String = baseUrl,
    ): R = sendBytes(
        method, path, requestBaseUrl, options, encodedQuery, bodyBytes, idempotent,
        expectedRevision, precomputedScope, precomputedInferred,
    ) { response ->
        decodeJsonResponse(response.bodyBytes.toString(StandardCharsets.UTF_8), response.statusCode, deserializer)
    }

    internal suspend fun <R> sendBytes(
        method: String,
        path: String,
        requestBaseUrl: String,
        options: RequestOptions?,
        encodedQuery: String? = null,
        bodyBytes: ByteArray? = null,
        idempotent: Boolean? = null,
        expectedRevision: Long? = null,
        precomputedScope: String? = null,
        precomputedInferred: Boolean? = null,
        download: Boolean = false,
        decode: (FastHttpResponse) -> R,
    ): R {
        val extraHeaders = options?.headers
        val hasExtra = !extraHeaders.isNullOrEmpty()
        val requestHeaders = if (hasExtra) mergeHeaders(defaultHeaders, extraHeaders) else defaultHeaders
        val hasAuthOverride = if (hasExtra) hasHeader(requestHeaders, "authorization") else hasDefaultAuth
        val hasAccept = if (hasExtra) hasHeader(requestHeaders, "accept") else hasDefaultAccept
        val hasContentType = if (hasExtra) hasHeader(requestHeaders, "content-type") else hasDefaultContentType
        val hasBookmarkHeader = if (hasExtra) hasHeader(requestHeaders, BOOKMARK_HEADER) else hasDefaultBookmark
        val scope = precomputedScope ?: bookmarkScope(path)
        val inferredProject = precomputedInferred ?: isInferredProjectPath(path)
        val conditionalPut = method == "PUT" &&
            (hasHeader(requestHeaders, "if-match") || hasHeader(requestHeaders, "if-none-match"))
        val isIdempotent = !conditionalPut && (idempotent ?: (method == "GET" || method == "HEAD"))
        val resolvedMaxAttempts = (options?.maxAttempts ?: maxAttempts).coerceAtLeast(1)
        val effectiveTimeoutMs = options?.timeoutMs ?: timeoutMs
        val deadlineMs = if (effectiveTimeoutMs != null && effectiveTimeoutMs > 0L) {
            System.currentTimeMillis() + effectiveTimeoutMs
        } else {
            null
        }
        val startRevision = expectedRevision ?: session.revision

        var edgeTokenFailed = false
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
            val currentBookmark = if (forwardBookmarks && !hasBookmarkHeader) session.bookmarkForScope(scope) else null
            val effectiveHasBookmark = hasBookmarkHeader || currentBookmark != null
            val readProjectKey = if (hasAuthOverride || effectiveHasBookmark) {
                null
            } else {
                eligibleReadProjectKey(method, path)
            }
            val sessionAuth = resolveToken(renewedToken)
            var usedEdgeToken: String? = null
            var attemptPath = path
            if (!edgeTokenFailed && readProjectKey != null) {
                val cached = session.readTokens.get(readProjectKey, sessionAuth.token)
                if (cached != null) {
                    usedEdgeToken = cached.token
                    if (inferredProject) {
                        attemptPath = "/projects/${encodePathSegment(cached.projectId)}$path"
                    }
                }
            }
            val url = buildRequestUrl(requestBaseUrl, attemptPath, encodedQuery)
            val resolvedAuthHeader: String?
            val bearer: String?
            val fromProvider: Boolean
            if (usedEdgeToken != null) {
                bearer = usedEdgeToken
                fromProvider = false
                if (!isValidHeaderValue(usedEdgeToken)) {
                    throw TerraScaleError(
                        kind = TerraScaleErrorKind.INVALID,
                        code = "invalid_request",
                        message = "The supplied token is not a valid HTTP header value; the request was not sent.",
                    )
                }
                resolvedAuthHeader = "Bearer $usedEdgeToken"
            } else {
                bearer = sessionAuth.token
                fromProvider = sessionAuth.fromProvider
                if (bearer != null && !sessionAuth.valid) {
                    throw TerraScaleError(
                        kind = if (fromProvider) TerraScaleErrorKind.NETWORK else TerraScaleErrorKind.INVALID,
                        code = if (fromProvider) "token_unavailable" else "invalid_request",
                        message = if (fromProvider) {
                            "The token provider returned a token that is not a valid HTTP header value."
                        } else {
                            "The supplied token is not a valid HTTP header value; the request was not sent."
                        },
                    )
                }
                resolvedAuthHeader = sessionAuth.header
            }

            val remainingMs = remainingTimeoutMs(deadlineMs, effectiveTimeoutMs)
            val outgoingHeaders = HashMap<String, String>((requestHeaders.size + 4) * 2)
            if (requestHeaders.isNotEmpty()) {
                outgoingHeaders.putAll(requestHeaders)
            }
            if (!hasAccept) {
                outgoingHeaders["Accept"] = "application/json"
            }
            if (bodyBytes != null && !hasContentType) {
                outgoingHeaders["Content-Type"] = "application/json"
            }
            if (!hasAuthOverride && resolvedAuthHeader != null) {
                outgoingHeaders["Authorization"] = resolvedAuthHeader
            }
            if (currentBookmark != null) {
                outgoingHeaders["X-TerraScale-Bookmark"] = currentBookmark
            }

            try {
                val fast = executeOnceFast(
                    download = download,
                    method = method,
                    url = url,
                    headers = outgoingHeaders,
                    bodyBytes = bodyBytes,
                    remainingMs = remainingMs,
                    configuredTimeoutMs = effectiveTimeoutMs,
                )
                val responseHeaders = fast.headers
                redirectError(
                    method = method,
                    path = path,
                    url = url,
                    statusCode = fast.statusCode,
                    location = fast.locationHeader ?: responseHeaders?.get("location"),
                )?.let { throw it }
                val respBookmark = fast.bookmarkHeader
                if (respBookmark != null) {
                    session.observeBookmark(respBookmark, scope, startRevision)
                }
                if (session.revision == startRevision && !hasAuthOverride) {
                    val code = fast.statusCode
                    if (code in 200..299 || code == 304) {
                        val rt = fast.readTokenHeader
                        if (rt != null) {
                            session.readTokens.observe(rt, inferredProject, sessionAuth.token)
                        }
                    } else if (code == 401 || code == 403) {
                        if (code == 401 && usedEdgeToken != null && readProjectKey != null) {
                            session.readTokens.evict(readProjectKey, usedEdgeToken)
                        } else {
                            session.readTokens.clear()
                        }
                    }
                }
                if (fast.statusCode in 200..299 || (download && fast.statusCode == 304)) {
                    return decode(fast)
                }
                val text = fast.bodyBytes.toString(StandardCharsets.UTF_8)
                throw parseHttpError(
                    status = fast.statusCode,
                    reasonPhrase = fast.reasonPhrase,
                    headers = responseHeaders ?: emptyMap(),
                    bodyText = text,
                )
            } catch (error: TerraScaleError) {
                if (error.kind == TerraScaleErrorKind.HTTP &&
                    error.status == 401 &&
                    usedEdgeToken != null &&
                    readProjectKey != null
                ) {
                    session.readTokens.evict(readProjectKey, usedEdgeToken)
                    edgeTokenFailed = true
                    continue
                }
                if (error.kind == TerraScaleErrorKind.HTTP &&
                    error.status == 401 &&
                    fromProvider &&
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
                            session.readTokens.clear()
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
        expectedRevision: Long? = null,
        accept: String = "text/event-stream",
    ): StreamingHttpResponse {
        val streamingClient = httpClient as? TerraScaleStreamingHttpClient
            ?: throw TerraScaleError(
                kind = TerraScaleErrorKind.INVALID,
                code = "streaming_unsupported",
                message = "The configured HTTP client does not support streaming responses.",
            )
        val extraHeaders = options?.headers
        val hasExtra = !extraHeaders.isNullOrEmpty()
        val requestHeaders = if (hasExtra) mergeHeaders(defaultHeaders, extraHeaders) else defaultHeaders
        val hasAuthOverride = if (hasExtra) hasHeader(requestHeaders, "authorization") else hasDefaultAuth
        val hasContentType = if (hasExtra) hasHeader(requestHeaders, "content-type") else hasDefaultContentType
        val hasBookmarkHeader = if (hasExtra) hasHeader(requestHeaders, BOOKMARK_HEADER) else hasDefaultBookmark
        val url = buildRequestUrl(baseUrl, path, null)
        val scope = bookmarkScope(path)
        val bodyBytes = bodyText?.toByteArray(StandardCharsets.UTF_8)
        val connectTimeoutMs = options?.timeoutMs ?: timeoutMs
        val startRevision = expectedRevision ?: session.revision
        var refreshed = false
        var renewedToken: String? = null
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
            if (bearer != null && !resolvedAuth.valid) {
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
            val outgoingHeaders = HashMap<String, String>((requestHeaders.size + 4) * 2)
            if (requestHeaders.isNotEmpty()) {
                for ((k, v) in requestHeaders) {
                    if (!equalsIgnoreCaseAscii(k, "accept")) {
                        outgoingHeaders[k] = v
                    }
                }
            }
            outgoingHeaders["Accept"] = accept
            if (bodyBytes != null && !hasContentType) {
                outgoingHeaders["Content-Type"] = "application/json"
            }
            if (!hasAuthOverride && resolvedAuth.header != null) {
                outgoingHeaders["Authorization"] = resolvedAuth.header
            }
            val currentBookmark = if (forwardBookmarks && !hasBookmarkHeader) session.bookmarkForScope(scope) else null
            if (currentBookmark != null) {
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
            if (session.revision != startRevision) {
                response.close()
                throw TerraScaleError(
                    kind = TerraScaleErrorKind.ABORTED,
                    code = "aborted",
                    message = "Request was aborted because the session token changed.",
                )
            }
            val respBookmark = response.headers[BOOKMARK_HEADER]
            if (respBookmark != null) {
                session.observeBookmark(respBookmark, scope, startRevision)
            }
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
            return ResolvedToken(
                token = renewedToken,
                header = "Bearer $renewedToken",
                valid = isValidHeaderValue(renewedToken),
                fromProvider = true,
            )
        }
        val cached = session.cachedBearer
        if (exclusiveToken) {
            if (cached == null) {
                throw TerraScaleError(
                    kind = TerraScaleErrorKind.INVALID,
                    code = "empty_token",
                    message = "The supplied token is empty; the request was not sent.",
                )
            }
            return ResolvedToken(cached.token, cached.header, cached.valid, fromProvider = false)
        }
        if (cached != null) {
            return ResolvedToken(cached.token, cached.header, cached.valid, fromProvider = false)
        }
        val source = tokenSource
        if (source != null) {
            val t = source.get()
            if (t == null) {
                return ResolvedToken.EMPTY
            }
            return ResolvedToken(
                token = t,
                header = "Bearer $t",
                valid = isValidHeaderValue(t),
                fromProvider = true,
            )
        }
        return ResolvedToken.EMPTY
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

    private suspend fun executeOnceFast(
        download: Boolean,
        method: String,
        url: String,
        headers: Map<String, String>,
        bodyBytes: ByteArray?,
        remainingMs: Long?,
        configuredTimeoutMs: Long?,
    ): FastHttpResponse {
        return try {
            if (okHttpClient != null) {
                return okHttpClient.executeFast(method, url, headers, bodyBytes, remainingMs, download)
            }
            val response = httpClient.execute(method, url, headers, bodyBytes, remainingMs)
            FastHttpResponse(
                statusCode = response.statusCode,
                reasonPhrase = response.reasonPhrase,
                bookmarkHeader = response.headers[BOOKMARK_HEADER],
                readTokenHeader = response.headers[READ_TOKEN_HEADER],
                locationHeader = response.headers["location"],
                headers = response.headers,
                bodyBytes = response.bodyBytes,
            )
        } catch (ce: CancellationException) {
            throw ce
        } catch (error: TerraScaleError) {
            throw error
        } catch (cause: InterruptedIOException) {
            val ms = configuredTimeoutMs ?: remainingMs ?: 0L
            throw TerraScaleError(
                kind = TerraScaleErrorKind.TIMEOUT,
                code = "timeout",
                message = "Request timed out after ${ms}ms.",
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

private class ResolvedToken(
    val token: String?,
    val header: String?,
    val valid: Boolean,
    val fromProvider: Boolean,
) {
    companion object {
        val EMPTY = ResolvedToken(null, null, true, false)
    }
}

private fun judgeRetry(error: TerraScaleError, idempotent: Boolean): Int {
    return when (error.kind) {
        TerraScaleErrorKind.HTTP -> {
            if (NON_RETRYABLE_ERROR_CODES.contains(error.code)) {
                VERDICT_STOP
            } else if (error.status == 429 || error.code == "queue_moving" || error.code == "strong_owner_unavailable") {
                VERDICT_RETRY
            } else if (error.status == 502 || error.status == 503 || error.status == 504) {
                if (idempotent) VERDICT_RETRY else VERDICT_UNKNOWN
            } else {
                VERDICT_STOP
            }
        }
        TerraScaleErrorKind.NETWORK,
        TerraScaleErrorKind.TIMEOUT,
        -> if (idempotent) VERDICT_RETRY else VERDICT_UNKNOWN
        TerraScaleErrorKind.ABORTED,
        TerraScaleErrorKind.PARSE,
        TerraScaleErrorKind.INVALID,
        -> VERDICT_STOP
    }
}

private const val VERDICT_STOP = 0
private const val VERDICT_RETRY = 1
private const val VERDICT_UNKNOWN = 2

private val Int.retry: Boolean get() = this == VERDICT_RETRY
private val Int.outcomeUnknown: Boolean get() = this == VERDICT_UNKNOWN

private fun retryDelayMs(error: TerraScaleError, attempt: Int): Long? {
    val hinted = error.retryAfterSeconds
    if (hinted != null) {
        return if (hinted > MAX_RETRY_AFTER_SECONDS) null else hinted * 1000L
    }
    val shift = (attempt - 1).coerceIn(0, 16)
    val ceiling = min(MAX_RETRY_DELAY_MS, BASE_RETRY_DELAY_MS * (1L shl shift))
    return (Random.nextDouble() * ceiling).toLong()
}

internal val defaultTerraScaleJson: Json = Json {
    ignoreUnknownKeys = true
    encodeDefaults = true
}
