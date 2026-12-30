package tech.terrascale.sdk

import kotlinx.serialization.Serializable
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive

enum class SortDirection(val wireValue: String) {
    ASC("Asc"),
    DESC("Desc"),
}

data class SortSpec(
    val field: String,
    val direction: SortDirection = SortDirection.ASC,
) {
    fun toJsonObject(): JsonObject = JsonObject(
        mapOf(
            "field" to JsonPrimitive(field),
            "direction" to JsonPrimitive(direction.wireValue),
        ),
    )

    internal fun writeCanonicalJson(sb: StringBuilder) {
        sb.append("{\"direction\":\"")
        sb.append(direction.wireValue)
        sb.append("\",\"field\":")
        appendJsonString(sb, field)
        sb.append('}')
    }

    companion object {
        fun parse(shorthand: String): SortSpec {
            val trimmed = shorthand.trim()
            return when {
                trimmed.startsWith("-") -> SortSpec(trimmed.substring(1), SortDirection.DESC)
                trimmed.startsWith("+") -> SortSpec(trimmed.substring(1), SortDirection.ASC)
                else -> SortSpec(trimmed, SortDirection.ASC)
            }
        }
    }
}

@Serializable
data class StoredDocument<T>(
    val id: String,
    val createdAt: String,
    val updatedAt: String,
    val data: T,
    val score: Double? = null,
)

@Serializable
data class QueryResponse<T>(
    val items: List<StoredDocument<T>>,
    val total: Int,
    val limit: Int,
    val offset: Int,
    val nextCursor: String? = null,
)

@Serializable
data class DeletedResponse(
    val id: String,
    val deleted: Boolean,
)

data class RequestOptions(
    val timeoutMs: Long? = null,
    val maxAttempts: Int? = null,
    val headers: Map<String, String>? = null,
)

data class GetDocumentOptions(
    val include: List<String>? = null,
    val select: List<String>? = null,
    val request: RequestOptions? = null,
)

data class WriteConditionOptions(
    val expectedUpdatedAt: String? = null,
    val request: RequestOptions? = null,
)

data class UpdateDocumentOptions(
    val expectedUpdatedAt: String? = null,
    val unset: List<String>? = null,
    val request: RequestOptions? = null,
)
