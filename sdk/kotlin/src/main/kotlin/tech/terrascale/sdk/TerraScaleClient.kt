package tech.terrascale.sdk

import kotlinx.serialization.json.Json
import okhttp3.OkHttpClient
import java.io.Closeable

class TerraScaleClient private constructor(
    private val transport: TerraScaleTransport,
) : Closeable {
    constructor(
        url: String,
        tokenProvider: TokenProvider? = null,
        token: String? = null,
        headers: Map<String, String> = emptyMap(),
        timeoutMs: Long? = DEFAULT_TIMEOUT_MS,
        maxAttempts: Int = DEFAULT_MAX_ATTEMPTS,
        bookmark: String? = null,
        forwardBookmarks: Boolean = true,
        httpClient: TerraScaleHttpClient? = null,
        okHttpClient: OkHttpClient? = null,
        json: Json = defaultTerraScaleJson,
        autoBatch: Boolean = true,
    ) : this(
        TerraScaleTransport(
            rawBaseUrl = url,
            token = token,
            tokenSource = tokenProvider?.let(::TokenSource),
            headers = headers,
            timeoutMs = timeoutMs,
            maxAttempts = maxAttempts,
            bookmark = bookmark,
            forwardBookmarks = forwardBookmarks,
            httpClient = httpClient ?: if (okHttpClient != null) {
                OkHttpTerraScaleClient(client = okHttpClient, ownsClient = false)
            } else {
                OkHttpTerraScaleClient(client = defaultOkHttpClient(), ownsClient = true)
            },
            ownsHttpClient = httpClient == null && okHttpClient == null,
            json = json,
            autoBatch = autoBatch,
        ),
    )

    val url: String
        get() = transport.baseUrl

    val token: String?
        get() = transport.token

    val bookmark: String?
        get() = transport.bookmark

    fun setToken(token: String?) {
        transport.setToken(token)
    }

    fun setBookmark(bookmark: String?) {
        transport.setBookmark(bookmark)
    }

    fun withToken(token: String?): TerraScaleClient {
        return TerraScaleClient(transport.withToken(token))
    }

    fun withHeaders(headers: Map<String, String>): TerraScaleClient {
        return TerraScaleClient(transport.withHeaders(headers))
    }

    fun files(projectId: String? = null, filesUrl: String? = null): FilesClient =
        FilesClient(transport, projectId, resolveFilesUrl(url, filesUrl))

    suspend fun ensureTenant(
        type: String,
        externalId: String,
        displayName: String,
        attributes: Map<String, String>? = null,
        projectId: String? = null,
        options: RequestOptions? = null,
    ): TenantInfo = ensureTenantRequest(transport, type, externalId, displayName, attributes, projectId, options)

    fun db(database: String, projectId: String? = null): DatabaseClient {
        return DatabaseClient(
            transport = transport,
            projectId = projectId,
            name = database,
        )
    }

    suspend fun listProjectQueues(
        projectId: String? = null,
        options: ProjectQueueListOptions? = null,
    ): ProjectQueuesResponse {
        return listProjectQueuesRequest(transport, projectId, options)
    }

    suspend fun getProjectQueueMetrics(
        projectId: String? = null,
        range: String,
        database: String? = null,
        options: RequestOptions? = null,
    ): ProjectQueueMetricsResponse {
        return getProjectQueueMetricsRequest(transport, projectId, range, database, options)
    }

    suspend fun callFunction(
        function: String,
        handler: String,
        args: kotlinx.serialization.json.JsonElement? = null,
        projectId: String? = null,
        environment: String? = null,
        idempotencyKey: String? = null,
        options: RequestOptions? = null,
    ): kotlinx.serialization.json.JsonElement {
        return callFunctionRequest(transport, projectId, function, handler, args, environment, idempotencyKey, options)
    }

    override fun close() {
        transport.close()
    }

    override fun toString(): String = "TerraScaleClient(url=$url)"
}
