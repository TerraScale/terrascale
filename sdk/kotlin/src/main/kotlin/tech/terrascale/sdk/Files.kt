package tech.terrascale.sdk

import kotlinx.serialization.Serializable
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.put
import okhttp3.HttpUrl.Companion.toHttpUrl

@Serializable
data class TenantInfo(
    val id: String,
    val projectId: String,
    val type: String,
    val externalId: String,
    val displayName: String,
    val attributes: Map<String, String> = emptyMap(),
    val createdAt: String,
    val databaseCount: Int? = null,
)

@Serializable
data class BucketInfo(val id: String, val projectId: String, val name: String, val createdAt: String)

@Serializable
data class ObjectInfo(
    val id: String,
    val bucketId: String,
    val key: String,
    val contentType: String,
    val sizeBytes: Long,
    val sha256: String,
    val updatedAt: String,
)

@Serializable
data class FilesPage<T>(val items: List<T>, val nextCursor: String? = null)

class DownloadedObject internal constructor(
    val key: String,
    val status: Int,
    val headers: Map<String, String>,
    val bytes: ByteArray,
) {
    val notModified = status == 304
    val partial = status == 206
    val contentType = headers["content-type"] ?: "application/octet-stream"
    val contentLength = headers["content-length"]?.toLongOrNull()
    val contentRange = headers["content-range"]
    val etag = headers["etag"]
    val lastModified = headers["last-modified"]
    val sha256 = headers["x-terrascale-sha256"]
}

private val tenantPattern = Regex("[0-9a-f]{32}")

private fun invalidFilesArgument(message: String): Nothing =
    throw TerraScaleError(TerraScaleErrorKind.INVALID, "validation_error", message)

private fun checkedName(value: String): String {
    if (value.isBlank() || '/' in value || pathSegmentProblem(value) != null) {
        invalidFilesArgument("Expected a nonblank, safe path segment.")
    }
    return value
}

internal fun resolveFilesUrl(baseUrl: String, filesUrl: String?): String {
    if (!filesUrl.isNullOrEmpty()) return validateAndNormalizeBaseUrl(filesUrl)
    val url = baseUrl.toHttpUrl()
    if (url.host != "terrascale.tech" && url.host != "www.terrascale.tech") return baseUrl
    return trimTrailingSlashes(url.newBuilder().host("files.terrascale.tech").build().toString())
}

internal suspend fun ensureTenantRequest(
    transport: TerraScaleTransport,
    type: String,
    externalId: String,
    displayName: String,
    attributes: Map<String, String>?,
    projectId: String?,
    options: RequestOptions?,
): TenantInfo {
    if (type.isBlank() || externalId.isBlank() || displayName.isBlank()) {
        invalidFilesArgument("Tenant type, externalId and displayName are required.")
    }
    val body = buildJsonObject {
        put("type", type)
        put("externalId", externalId)
        put("displayName", displayName)
        if (attributes != null) put("attributes", JsonObject(attributes.mapValues { JsonPrimitive(it.value) }))
    }
    return transport.sendJson(
        "POST", buildScopedPath(projectId?.let(::checkedName), "tenants"),
        bodyText = body.toString(), idempotent = true, options = options, deserializer = TenantInfo.serializer(),
    )
}

private fun filesQuery(limit: Int?, cursor: String?, prefix: String? = null) = buildList {
    if (limit != null) add("limit" to limit.toString())
    if (!cursor.isNullOrEmpty()) add("cursor" to cursor)
    if (!prefix.isNullOrEmpty()) add("prefix" to prefix)
}

class FilesClient internal constructor(
    private val transport: TerraScaleTransport,
    val projectId: String?,
    val filesUrl: String,
    val tenantId: String? = null,
) {
    private val bucketsPath = run {
        projectId?.let(::checkedName)
        if (tenantId == null) {
            buildScopedPath(projectId, "buckets")
        } else {
            if (!tenantPattern.matches(tenantId)) {
                invalidFilesArgument("tenantId must be 32 lowercase hexadecimal characters.")
            }
            buildScopedPath(projectId, "tenants", tenantId, "buckets")
        }
    }

    fun forTenant(tenantId: String): FilesClient = FilesClient(transport, projectId, filesUrl, tenantId)

    private fun bucketPath(bucket: String) = appendPathSegment(bucketsPath, checkedName(bucket))

    private fun objectPath(bucket: String, key: String): String {
        val encoded = key.trimStart('/').split('/').joinToString("/") { encodePathSegment(it) }
        return "${bucketPath(bucket)}/objects/$encoded"
    }

    suspend fun createBucket(name: String, options: RequestOptions? = null): BucketInfo =
        transport.sendJsonBytes(
            "POST", bucketsPath, requestBaseUrl = filesUrl, options = options,
            bodyBytes = buildJsonObject { put("name", checkedName(name)) }.toString().encodeToByteArray(),
            deserializer = BucketInfo.serializer(),
        )

    suspend fun listBucketsPage(
        limit: Int? = null, cursor: String? = null, options: RequestOptions? = null,
    ): FilesPage<BucketInfo> = transport.sendJsonBytes(
        "GET", bucketsPath, query = filesQuery(limit, cursor), requestBaseUrl = filesUrl,
        options = options, deserializer = FilesPage.serializer(BucketInfo.serializer()),
    )

    suspend fun listBuckets(
        limit: Int? = null, cursor: String? = null, options: RequestOptions? = null,
    ): List<BucketInfo> = listBucketsPage(limit, cursor, options).items

    suspend fun deleteBucket(name: String, options: RequestOptions? = null): DeletedResponse =
        delete(bucketPath(name), options)

    suspend fun listObjectsPage(
        bucket: String, prefix: String? = null, limit: Int? = null, cursor: String? = null,
        options: RequestOptions? = null,
    ): FilesPage<ObjectInfo> = transport.sendJsonBytes(
        "GET", "${bucketPath(bucket)}/objects", query = filesQuery(limit, cursor, prefix),
        requestBaseUrl = filesUrl, options = options, deserializer = FilesPage.serializer(ObjectInfo.serializer()),
    )

    suspend fun listObjects(
        bucket: String, prefix: String? = null, limit: Int? = null, cursor: String? = null,
        options: RequestOptions? = null,
    ): List<ObjectInfo> = listObjectsPage(bucket, prefix, limit, cursor, options).items

    suspend fun putObject(
        bucket: String, key: String, body: ByteArray, contentType: String = "application/octet-stream",
        options: RequestOptions? = null,
    ): ObjectInfo {
        val headers = mergeHeaders(options?.headers.orEmpty(), mapOf("Content-Type" to contentType))
        return transport.sendJsonBytes(
            "PUT", objectPath(bucket, key), requestBaseUrl = filesUrl, bodyBytes = body,
            idempotent = true,
            options = (options ?: RequestOptions()).copy(headers = headers), deserializer = ObjectInfo.serializer(),
        )
    }

    suspend fun getObject(bucket: String, key: String, options: RequestOptions? = null): DownloadedObject {
        val headers = mergeHeaders(mapOf("Accept" to "*/*"), options?.headers)
        return transport.sendBytes(
            "GET", objectPath(bucket, key), filesUrl, (options ?: RequestOptions()).copy(headers = headers),
            download = true,
        ) { response ->
            DownloadedObject(key, response.statusCode, response.headers.orEmpty(), response.bodyBytes)
        }
    }

    suspend fun deleteObject(bucket: String, key: String, options: RequestOptions? = null): DeletedResponse =
        delete(objectPath(bucket, key), options)

    private suspend fun delete(path: String, options: RequestOptions?) = transport.sendJsonBytes(
        "DELETE", path, requestBaseUrl = filesUrl, options = options, idempotent = true,
        deserializer = DeletedResponse.serializer(),
    )
}
