package terrascale

import kotlinx.serialization.*
import kotlinx.serialization.json.*

@Serializable
data class FilesPutResult(
    val key: String,
    val sizeBytes: Int,
    val sha256: String,
    val contentType: String,
    val etag: String,
    val updatedAt: String
)

fun filesPut(bucket: String, key: String, contentType: String? = null, ifNoneMatch: JsonElement? = null, body: ByteArray = byteArrayOf()): FilesPutResult {
    val reply = call("ts_files", "put", buildJsonObject {
        put("bucket", wire.encodeToJsonElement(bucket))
        put("key", wire.encodeToJsonElement(key))
        contentType?.let { put("contentType", wire.encodeToJsonElement(it)) }
        ifNoneMatch?.let { put("ifNoneMatch", wire.encodeToJsonElement(it)) }
    }, body)
    return wire.decodeFromJsonElement(reply.meta)
}

@Serializable
data class FilesGetResult(
    val key: String,
    val sizeBytes: Int,
    val sha256: String,
    val contentType: String,
    val etag: String,
    val updatedAt: String
)

fun filesGet(bucket: String, key: String, offset: Int? = null, length: Int? = null): Binary<FilesGetResult> {
    val reply = call("ts_files", "get", buildJsonObject {
        put("bucket", wire.encodeToJsonElement(bucket))
        put("key", wire.encodeToJsonElement(key))
        offset?.let { put("offset", wire.encodeToJsonElement(it)) }
        length?.let { put("length", wire.encodeToJsonElement(it)) }
    })
    return Binary(wire.decodeFromJsonElement<FilesGetResult>(reply.meta), reply.body)
}

fun filesHead(bucket: String, key: String): FilesPutResult? {
    val reply = call("ts_files", "head", buildJsonObject {
        put("bucket", wire.encodeToJsonElement(bucket))
        put("key", wire.encodeToJsonElement(key))
    })
    return wire.decodeFromJsonElement(reply.meta)
}

@Serializable
data class FilesListResult(
    val items: List<FilesPutResult>,
    val nextCursor: String? = null
)

fun filesList(bucket: String, prefix: String? = null, limit: Int? = null, cursor: String? = null): FilesListResult {
    val reply = call("ts_files", "list", buildJsonObject {
        put("bucket", wire.encodeToJsonElement(bucket))
        prefix?.let { put("prefix", wire.encodeToJsonElement(it)) }
        limit?.let { put("limit", wire.encodeToJsonElement(it)) }
        cursor?.let { put("cursor", wire.encodeToJsonElement(it)) }
    })
    return wire.decodeFromJsonElement(reply.meta)
}

fun filesDelete(bucket: String, key: String): DbDeleteResult {
    val reply = call("ts_files", "delete", buildJsonObject {
        put("bucket", wire.encodeToJsonElement(bucket))
        put("key", wire.encodeToJsonElement(key))
    })
    return wire.decodeFromJsonElement(reply.meta)
}
