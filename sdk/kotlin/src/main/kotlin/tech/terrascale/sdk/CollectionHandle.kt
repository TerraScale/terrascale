package tech.terrascale.sdk

import kotlinx.coroutines.flow.Flow
import kotlinx.serialization.DeserializationStrategy
import kotlinx.serialization.KSerializer
import kotlinx.serialization.SerializationException
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive

const val MAX_GET_MANY_IDS: Int = 500
private val documentName = Regex("[A-Za-z0-9_-]{1,128}")

class CollectionHandle<T> internal constructor(
    private val transport: TerraScaleTransport,
    val projectId: String?,
    val database: String,
    val name: String,
    private val serializer: KSerializer<T>,
) {
    private val storedDocumentSerializer = StoredDocument.serializer(serializer)
    private val queryResponseSerializer = QueryResponse.serializer(serializer)
    private val docsPath: String =
        buildScopedPath(projectId, "databases", database, "collections", name, "documents")
    private val docsPrefix: String = "$docsPath/"
    private val queryPath: String =
        buildScopedPath(projectId, "databases", database, "collections", name, "query")
    private val aggPath: String =
        buildScopedPath(projectId, "databases", database, "collections", name, "aggregate")
    private val searchPath: String =
        buildScopedPath(projectId, "databases", database, "collections", name, "vector-search")
    private val textSearchPath: String =
        buildScopedPath(projectId, "databases", database, "collections", name, "search")
    private val livePath: String =
        buildScopedPath(projectId, "databases", database, "live")
    private val scope: String = bookmarkScope(docsPath)
    private val inferredProject: Boolean = isInferredProjectPath(docsPath)

    private fun docPath(id: String): String {
        val encoded = encodePathSegment(id)
        val sb = StringBuilder(docsPrefix.length + encoded.length)
        sb.append(docsPrefix)
        sb.append(encoded)
        return sb.toString()
    }

    suspend fun insert(data: T, options: RequestOptions? = null): StoredDocument<T> {
        val bodyText = encodeDocumentObject(data, "Document")
        return transport.sendJson(
            method = "POST",
            path = docsPath,
            bodyText = bodyText,
            idempotent = false,
            options = options,
            deserializer = storedDocumentSerializer,
            precomputedScope = scope,
            precomputedInferred = inferredProject,
        )
    }

    suspend fun get(id: String, options: GetDocumentOptions? = null): StoredDocument<T> {
        val include = options?.include
        val select = options?.select
        val hasInclude = !include.isNullOrEmpty()
        val hasSelect = !select.isNullOrEmpty()
        val encodedQuery = if (hasInclude || hasSelect) {
            val sb = StringBuilder(48)
            if (hasInclude) {
                sb.append("?include=")
                appendJoinedPercentEncoded(sb, include!!)
            }
            if (hasSelect) {
                sb.append(if (sb.isEmpty()) "?select=" else "&select=")
                appendJoinedPercentEncoded(sb, select!!)
            }
            sb.toString()
        } else {
            null
        }
        return transport.sendJsonEncoded(
            method = "GET",
            path = docPath(id),
            encodedQuery = encodedQuery,
            idempotent = true,
            options = options?.request,
            deserializer = storedDocumentSerializer,
            precomputedScope = scope,
            precomputedInferred = inferredProject,
        )
    }

    suspend fun getMany(ids: List<String>, options: GetDocumentOptions? = null): List<StoredDocument<T>?> {
        if (ids.size > MAX_GET_MANY_IDS || ids.any { it.isEmpty() }) {
            throw TerraScaleError(
                kind = TerraScaleErrorKind.INVALID,
                code = "validation_error",
                message = "getMany accepts up to $MAX_GET_MANY_IDS non-empty document IDs.",
            )
        }
        if (ids.isEmpty()) {
            return emptyList()
        }
        val requested = ids.toList()
        val uniqueKeys = requested.toSet().sorted()
        val single = uniqueKeys.singleOrNull()
        val selection = options?.select
        if (single != null && documentName.matches(single) && options?.include.isNullOrEmpty() &&
            (selection == null || (selection.size <= 8 && selection.all(documentName::matches)))
        ) {
            val document = try {
                get(single, options)
            } catch (error: TerraScaleError) {
                if (error.status != 404 || error.code != "document_not_found") throw error
                null
            }
            return List(requested.size) { document }
        }
        val includes = options?.include?.map { IncludeSpec(relation = it) }?.ifEmpty { null }
        val request = QueryRequest(
            where = Filter.inList("id", uniqueKeys),
            include = includes,
            select = options?.select?.ifEmpty { null },
            limit = uniqueKeys.size,
            includeTotal = false,
        )
        val response = runQuery(request, options?.request)
        val byId = HashMap<String, StoredDocument<T>>(response.items.size * 2)
        for (i in 0 until response.items.size) {
            val item = response.items[i]
            byId[item.id] = item
        }
        val out = ArrayList<StoredDocument<T>?>(requested.size)
        for (i in 0 until requested.size) {
            out.add(byId[requested[i]])
        }
        return out
    }

    suspend fun update(
        id: String,
        patch: JsonObject,
        options: UpdateDocumentOptions? = null,
    ): StoredDocument<T> {
        val merged = mergeUnsetPatch(patch, options?.unset)
        val encodedQuery = options?.expectedUpdatedAt?.let {
            val sb = StringBuilder(20 + it.length)
            sb.append("?expectedUpdatedAt=")
            appendPercentEncoded(sb, it)
            sb.toString()
        }
        return transport.sendJsonEncoded(
            method = "PATCH",
            path = docPath(id),
            encodedQuery = encodedQuery,
            bodyText = jsonObjectText(merged),
            idempotent = false,
            options = options?.request,
            deserializer = storedDocumentSerializer,
            precomputedScope = scope,
            precomputedInferred = inferredProject,
        )
    }

    suspend fun upsert(
        id: String,
        data: T,
        options: WriteConditionOptions? = null,
    ): StoredDocument<T> {
        val bodyText = encodeDocumentObject(data, "Document")
        val expected = options?.expectedUpdatedAt
        val encodedQuery = expected?.let {
            val sb = StringBuilder(20 + it.length)
            sb.append("?expectedUpdatedAt=")
            appendPercentEncoded(sb, it)
            sb.toString()
        }
        return transport.sendJsonEncoded(
            method = "PUT",
            path = docPath(id),
            encodedQuery = encodedQuery,
            bodyText = bodyText,
            idempotent = expected == null,
            options = options?.request,
            deserializer = storedDocumentSerializer,
            precomputedScope = scope,
            precomputedInferred = inferredProject,
        )
    }

    suspend fun delete(id: String, options: WriteConditionOptions? = null): DeletedResponse {
        val expected = options?.expectedUpdatedAt
        val encodedQuery = expected?.let {
            val sb = StringBuilder(20 + it.length)
            sb.append("?expectedUpdatedAt=")
            appendPercentEncoded(sb, it)
            sb.toString()
        }
        return transport.sendJsonEncoded(
            method = "DELETE",
            path = docPath(id),
            encodedQuery = encodedQuery,
            idempotent = false,
            options = options?.request,
            deserializer = DeletedResponse.serializer(),
            precomputedScope = scope,
            precomputedInferred = inferredProject,
        )
    }

    suspend fun list(options: ListDocumentsOptions? = null): QueryResponse<T> {
        val cursor = options?.cursor?.takeIf { it.isNotEmpty() }
        val request = QueryRequest(
            where = options?.where,
            sort = options?.sort,
            include = options?.include,
            select = options?.select,
            limit = options?.limit,
            offset = options?.offset,
            cursor = cursor,
            includeTotal = options?.includeTotal,
        )
        return runQuery(request, options?.request)
    }

    fun query(): QueryBuilder<T> = QueryBuilder(
        execute = { request, options -> runQuery(request, options) },
        live = { request, options -> watchQuery(request, options) },
        collection = this,
    )

    fun watch(options: WatchOptions? = null): Flow<LiveSnapshot<T>> = query().watch(options)

    fun watchQuery(request: QueryRequest, options: WatchOptions? = null): Flow<LiveSnapshot<T>> =
        liveQueryFlow(
            transport = transport,
            path = livePath,
            collection = name,
            request = request,
            options = options,
            itemSerializer = storedDocumentSerializer,
        )

    internal suspend fun runGetQuery(encodedQuery: String, options: RequestOptions?): QueryResponse<T> =
        transport.sendJsonEncoded(
            method = "GET",
            path = docsPath,
            encodedQuery = encodedQuery,
            idempotent = true,
            options = options,
            deserializer = queryResponseSerializer,
            precomputedScope = scope,
            precomputedInferred = inferredProject,
        )

    suspend fun runQuery(request: QueryRequest, options: RequestOptions? = null): QueryResponse<T> {
        val encodedQuery = tryBuildQueryGetString(request)
        if (encodedQuery != null) {
            return transport.sendJsonEncoded(
                method = "GET",
                path = docsPath,
                encodedQuery = encodedQuery,
                idempotent = true,
                options = options,
                deserializer = queryResponseSerializer,
                precomputedScope = scope,
                precomputedInferred = inferredProject,
            )
        }
        return transport.sendJsonEncoded(
            method = "POST",
            path = queryPath,
            bodyText = request.toJsonString(),
            idempotent = true,
            options = options,
            deserializer = queryResponseSerializer,
            precomputedScope = scope,
            precomputedInferred = inferredProject,
        )
    }

    suspend fun aggregate(options: AggregateOptions? = null): AggregateResponse {
        val bodyText = buildAggregateBodyText(options)
        val answer = transport.sendJsonEncoded(
            method = "POST",
            path = aggPath,
            bodyText = bodyText,
            idempotent = true,
            options = options?.request,
            deserializer = AggregateResponse.serializer(),
            precomputedScope = scope,
            precomputedInferred = inferredProject,
        )
        return checkAggregateAnswer(options, answer)
    }

    suspend fun search(query: String, options: SearchOptions? = null): QueryResponse<T> =
        runSearch(query, options, idsOnly = false, queryResponseSerializer)

    suspend fun searchIds(query: String, options: SearchOptions? = null): SearchHits =
        runSearch(query, options, idsOnly = true, SearchHits.serializer())

    private suspend fun <R> runSearch(
        query: String,
        options: SearchOptions?,
        idsOnly: Boolean,
        deserializer: DeserializationStrategy<R>,
    ): R {
        validateSearch(query, options, idsOnly)
        val encodedQuery = tryBuildSearchGetString(query, options, idsOnly)
        return transport.sendJsonEncoded(
            method = if (encodedQuery == null) "POST" else "GET",
            path = textSearchPath,
            encodedQuery = encodedQuery,
            bodyText = if (encodedQuery == null) buildSearchBodyText(query, options, idsOnly) else null,
            idempotent = true,
            options = options?.request,
            deserializer = deserializer,
            precomputedScope = scope,
            precomputedInferred = inferredProject,
        )
    }

    suspend fun vectorSearch(
        field: String,
        vector: List<Double>,
        options: VectorSearchOptions? = null,
    ): VectorSearchResponse {
        val bodyText = buildVectorSearchBodyText(field, vector, options?.where, options?.limit)
        return transport.sendJsonEncoded(
            method = "POST",
            path = searchPath,
            bodyText = bodyText,
            idempotent = true,
            options = options?.request,
            deserializer = VectorSearchResponse.serializer(),
            precomputedScope = scope,
            precomputedInferred = inferredProject,
        )
    }

    private fun encodeDocumentObject(value: T, label: String): String {
        if (value is JsonObject && serializer === JsonObject.serializer()) {
            return jsonObjectText(value)
        }
        val text = try {
            transport.json.encodeToString(serializer, value)
        } catch (cause: SerializationException) {
            throw TerraScaleError(
                kind = TerraScaleErrorKind.INVALID,
                code = "invalid_document",
                message = "Failed to encode $label: ${cause.message ?: cause}",
                cause = cause,
            )
        }
        if (!text.startsWith('{')) {
            throw TerraScaleError(
                kind = TerraScaleErrorKind.INVALID,
                code = "invalid_document",
                message = "$label must be a JSON object.",
            )
        }
        return text
    }
}

private fun appendJoinedPercentEncoded(sb: StringBuilder, values: List<String>) {
    var i = 0
    val size = values.size
    while (i < size) {
        if (i > 0) {
            sb.append("%2C")
        }
        appendPercentEncoded(sb, values[i])
        i++
    }
}

fun mergeUnsetPatch(patch: JsonObject, unset: List<String>?): JsonObject {
    val hasExisting = patch.containsKey("\$unset")
    val existing = patch["\$unset"]
    if (!hasExisting && unset == null) {
        return patch
    }
    val current: List<JsonElement> = when {
        !hasExisting -> emptyList()
        existing is JsonArray -> existing
        else -> throw TerraScaleError(
            kind = TerraScaleErrorKind.INVALID,
            code = "validation_error",
            message = "\"\$unset\" must be an array of field names.",
        )
    }
    val extra = unset ?: emptyList()
    if (current.isEmpty() && extra.isEmpty()) {
        return patch
    }
    val merged = LinkedHashSet<String>()
    for (entry in current) {
        val primitive = entry as? JsonPrimitive
        if (primitive == null || !primitive.isString || primitive.content.trim().isEmpty()) {
            throw TerraScaleError(
                kind = TerraScaleErrorKind.INVALID,
                code = "validation_error",
                message = "\"\$unset\" entries must be non-empty field name strings.",
            )
        }
        merged.add(primitive.content)
    }
    for (field in extra) {
        if (field.trim().isEmpty()) {
            throw TerraScaleError(
                kind = TerraScaleErrorKind.INVALID,
                code = "validation_error",
                message = "\"\$unset\" entries must be non-empty field name strings.",
            )
        }
        merged.add(field)
    }
    val entries = LinkedHashMap<String, JsonElement>(patch)
    entries["\$unset"] = JsonArray(merged.map(::JsonPrimitive))
    return JsonObject(entries)
}
