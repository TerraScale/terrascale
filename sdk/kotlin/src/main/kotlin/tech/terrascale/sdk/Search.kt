package tech.terrascale.sdk

import kotlinx.serialization.Serializable

const val MAX_SEARCH_LIMIT: Int = 200
const val MAX_SEARCH_IDS_LIMIT: Int = 1000
private const val DEFAULT_SEARCH_LIMIT: Int = 20

enum class SearchMatch(val wireValue: String) {
    ALL("all"),
    ANY("any"),
}

enum class SearchLanguage(val wireValue: String) {
    PT("pt"),
    EN("en"),
}

data class SearchVector(
    val field: String,
    val vector: List<Double>,
)

data class SearchOptions(
    val where: FilterNode? = null,
    val include: List<IncludeSpec>? = null,
    val select: List<String>? = null,
    val limit: Int? = null,
    val offset: Int? = null,
    val includeTotal: Boolean? = null,
    val match: SearchMatch? = null,
    val languages: List<SearchLanguage>? = null,
    val scores: Boolean? = null,
    val vector: SearchVector? = null,
    val request: RequestOptions? = null,
)

@Serializable
data class SearchHit(
    val id: String,
    val score: Double,
)

@Serializable
data class SearchHits(
    val items: List<SearchHit>,
    val total: Int,
    val limit: Int,
    val offset: Int,
)

internal fun validateSearch(query: String, options: SearchOptions?, idsOnly: Boolean) {
    if (query.isBlank()) {
        throw searchInvalid("search requires a non-empty query.")
    }
    if (options == null) {
        return
    }
    if (idsOnly && (!options.select.isNullOrEmpty() || !options.include.isNullOrEmpty())) {
        throw searchInvalid("searchIds returns ids and scores only, so select and include cannot be set.")
    }
    val maxLimit = if (idsOnly) MAX_SEARCH_IDS_LIMIT else MAX_SEARCH_LIMIT
    if (options.limit != null && options.limit !in 1..maxLimit) {
        val method = if (idsOnly) "searchIds" else "search"
        throw searchInvalid("$method limit must be between 1 and $maxLimit.")
    }
    if (options.offset != null && options.offset < 0) {
        throw searchInvalid("search offset must be 0 or more.")
    }
    val vector = options.vector ?: return
    if (vector.field.isBlank()) {
        throw searchInvalid("The search vector requires a non-empty field name.")
    }
    if (vector.vector.isEmpty() || vector.vector.any { !it.isFinite() }) {
        throw searchInvalid("The search vector must be a non-empty list of finite numbers.")
    }
}

internal fun tryBuildSearchGetString(query: String, options: SearchOptions?, idsOnly: Boolean): String? {
    if (options?.vector != null) {
        return null
    }
    val include = encodeSimpleIncludes(options?.include)
    val select = encodeSimpleSelect(options?.select)
    if (include == UNREPRESENTABLE || select == UNREPRESENTABLE) {
        return null
    }
    val sb = StringBuilder(query.length + 64)
    if (idsOnly) {
        appendRawParam(sb, "idsOnly", "true")
    }
    if (include != null) {
        appendQueryParam(sb, "include", include)
    }
    if (options?.includeTotal == false) {
        appendRawParam(sb, "includeTotal", "false")
    }
    if (!options?.languages.isNullOrEmpty()) {
        appendQueryParam(sb, "languages", options!!.languages!!.joinToString(",") { it.wireValue })
    }
    if (options?.limit != null && options.limit != DEFAULT_SEARCH_LIMIT) {
        appendRawParam(sb, "limit", options.limit.toString())
    }
    if (options?.match == SearchMatch.ANY) {
        appendRawParam(sb, "match", SearchMatch.ANY.wireValue)
    }
    if (options?.offset != null && options.offset != 0) {
        appendRawParam(sb, "offset", options.offset.toString())
    }
    appendQueryParam(sb, "q", query)
    if (options?.scores == true && !idsOnly) {
        appendRawParam(sb, "scores", "true")
    }
    if (select != null) {
        appendQueryParam(sb, "select", select)
    }
    if (options?.where != null) {
        val where = StringBuilder(128)
        options.where.writeCanonicalJson(where)
        appendQueryParam(sb, "where", where.toString())
    }
    return if (sb.length - 1 > MAX_GET_QUERY_LENGTH) null else sb.toString()
}

internal fun buildSearchBodyText(query: String, options: SearchOptions?, idsOnly: Boolean): String {
    val vector = options?.vector
    val sb = StringBuilder(query.length + 128 + (vector?.vector?.size ?: 0) * 12)
    sb.append("{\"query\":")
    appendJsonString(sb, query)
    if (idsOnly) {
        sb.append(",\"idsOnly\":true")
    }
    if (options?.match != null) {
        sb.append(",\"match\":\"").append(options.match.wireValue).append('"')
    }
    if (!options?.languages.isNullOrEmpty()) {
        sb.append(",\"languages\":")
        options!!.languages!!.joinTo(sb, ",", "[", "]") { "\"${it.wireValue}\"" }
    }
    if (options?.scores != null && !idsOnly) {
        sb.append(",\"scores\":").append(options.scores)
    }
    if (vector != null) {
        sb.append(",\"vector\":{\"field\":")
        appendJsonString(sb, vector.field)
        sb.append(",\"vector\":")
        vector.vector.joinTo(sb, ",", "[", "]")
        sb.append('}')
    }
    if (options?.limit != null) {
        sb.append(",\"limit\":").append(options.limit)
    }
    if (options?.offset != null) {
        sb.append(",\"offset\":").append(options.offset)
    }
    if (options?.where != null) {
        sb.append(",\"where\":")
        options.where.writeCanonicalJson(sb)
    }
    if (!options?.include.isNullOrEmpty()) {
        sb.append(",\"include\":[")
        options!!.include!!.forEachIndexed { index, spec ->
            if (index > 0) {
                sb.append(',')
            }
            spec.writeCanonicalJson(sb)
        }
        sb.append(']')
    }
    if (!options?.select.isNullOrEmpty()) {
        sb.append(",\"select\":[")
        options!!.select!!.forEachIndexed { index, field ->
            if (index > 0) {
                sb.append(',')
            }
            appendJsonString(sb, field)
        }
        sb.append(']')
    }
    if (options?.includeTotal != null) {
        sb.append(",\"includeTotal\":").append(options.includeTotal)
    }
    return sb.append('}').toString()
}

private fun searchInvalid(message: String): TerraScaleError = TerraScaleError(
    kind = TerraScaleErrorKind.INVALID,
    code = "validation_error",
    message = message,
)
