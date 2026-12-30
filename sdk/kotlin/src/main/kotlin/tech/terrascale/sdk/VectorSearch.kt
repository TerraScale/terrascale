package tech.terrascale.sdk

import kotlinx.serialization.Serializable
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive

const val MAX_VECTOR_SEARCH_LIMIT: Int = 1000

data class VectorSearchOptions(
    val where: FilterNode? = null,
    val limit: Int? = null,
    val request: RequestOptions? = null,
)

@Serializable
data class VectorSearchHit(
    val id: String,
    val score: Double,
)

@Serializable
data class VectorSearchResponse(
    val items: List<VectorSearchHit>,
)

internal fun buildVectorSearchBodyText(field: String, vector: List<Double>, where: FilterNode?, limit: Int?): String {
    if (field.isBlank()) {
        throw vectorSearchInvalid("vectorSearch requires a non-empty field name.")
    }
    if (vector.isEmpty()) {
        throw vectorSearchInvalid("vectorSearch requires a non-empty vector of finite numbers.")
    }
    if (limit != null && (limit < 1 || limit > MAX_VECTOR_SEARCH_LIMIT)) {
        throw vectorSearchInvalid("vectorSearch limit must be between 1 and $MAX_VECTOR_SEARCH_LIMIT.")
    }
    val sb = StringBuilder(vector.size * 12 + 48)
    sb.append("{\"field\":")
    appendJsonString(sb, field)
    sb.append(",\"vector\":[")
    var i = 0
    val size = vector.size
    while (i < size) {
        val v = vector[i]
        if (!v.isFinite()) {
            throw vectorSearchInvalid("vectorSearch requires a non-empty vector of finite numbers.")
        }
        if (i > 0) {
            sb.append(',')
        }
        sb.append(v)
        i++
    }
    sb.append(']')
    if (where != null) {
        sb.append(",\"where\":")
        where.writeCanonicalJson(sb)
    }
    if (limit != null) {
        sb.append(",\"limit\":")
        sb.append(limit)
    }
    sb.append('}')
    return sb.toString()
}

internal fun buildVectorSearchBody(field: String, vector: List<Double>, where: FilterNode?, limit: Int?): JsonObject {
    if (field.isBlank()) {
        throw vectorSearchInvalid("vectorSearch requires a non-empty field name.")
    }
    if (vector.isEmpty() || vector.any { !it.isFinite() }) {
        throw vectorSearchInvalid("vectorSearch requires a non-empty vector of finite numbers.")
    }
    if (limit != null && (limit < 1 || limit > MAX_VECTOR_SEARCH_LIMIT)) {
        throw vectorSearchInvalid("vectorSearch limit must be between 1 and $MAX_VECTOR_SEARCH_LIMIT.")
    }
    val entries = LinkedHashMap<String, JsonElement>()
    entries["field"] = JsonPrimitive(field)
    entries["vector"] = JsonArray(vector.map(::JsonPrimitive))
    if (where != null) {
        entries["where"] = where.toJsonObject()
    }
    if (limit != null) {
        entries["limit"] = JsonPrimitive(limit)
    }
    return JsonObject(entries)
}

private fun vectorSearchInvalid(message: String): TerraScaleError = TerraScaleError(
    kind = TerraScaleErrorKind.INVALID,
    code = "validation_error",
    message = message,
)
