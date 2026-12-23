package tech.terrascale.sdk

import kotlinx.coroutines.flow.Flow
import kotlinx.serialization.KSerializer
import kotlinx.serialization.SerializationException
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive

const val MAX_GET_MANY_IDS: Int = 500

class CollectionHandle<T> internal constructor(
    private val transport: TerraScaleTransport,
    val projectId: String?,
    val database: String,
    val name: String,
    private val serializer: KSerializer<T>,
) {
    private val storedDocumentSerializer = StoredDocument.serializer(serializer)
    private val queryResponseSerializer = QueryResponse.serializer(serializer)

    private fun documentsPath(): String =
        buildScopedPath(projectId, "databases", database, "collections", name, "documents")

    private fun queryPath(): String =
        buildScopedPath(projectId, "databases", database, "collections", name, "query")

    suspend fun insert(data: T, options: RequestOptions? = null): StoredDocument<T> {
        val bodyText = encodeDocumentObject(data, "Document")
        return transport.sendJson(
            method = "POST",
            path = documentsPath(),
            bodyText = bodyText,
            idempotent = false,
            options = options,
            deserializer = storedDocumentSerializer,
        )
    }

    suspend fun get(id: String, options: GetDocumentOptions? = null): StoredDocument<T> {
        val query = ArrayList<Pair<String, String>>(2)
        val include = options?.include
        if (!include.isNullOrEmpty()) {
            query.add("include" to include.joinToString(","))
        }
        val select = options?.select
        if (!select.isNullOrEmpty()) {
            query.add("select" to select.joinToString(","))
        }
        return transport.sendJson(
            method = "GET",
            path = appendPathSegment(documentsPath(), id),
            query = query,
            idempotent = true,
            options = options?.request,
            deserializer = storedDocumentSerializer,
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
        val includes = options?.include?.map { IncludeSpec(relation = it) }?.ifEmpty { null }
        val request = QueryRequest(
            where = Filter.inList("id", uniqueKeys),
            include = includes,
            select = options?.select?.ifEmpty { null },
            limit = uniqueKeys.size,
            includeTotal = false,
        )
        val response = runQuery(request, options?.request)
        val byId = HashMap<String, StoredDocument<T>>(response.items.size)
        for (item in response.items) {
            byId[item.id] = item
        }
        return requested.map { byId[it] }
    }

    suspend fun update(
        id: String,
        patch: JsonObject,
        options: UpdateDocumentOptions? = null,
    ): StoredDocument<T> {
        val merged = mergeUnsetPatch(patch, options?.unset)
        val query = options?.expectedUpdatedAt?.let { listOf("expectedUpdatedAt" to it) } ?: emptyList()
        return transport.sendJson(
            method = "PATCH",
            path = appendPathSegment(documentsPath(), id),
            query = query,
            bodyText = merged.toString(),
            idempotent = false,
            options = options?.request,
            deserializer = storedDocumentSerializer,
        )
    }

    suspend fun upsert(
        id: String,
        data: T,
        options: WriteConditionOptions? = null,
    ): StoredDocument<T> {
        val bodyText = encodeDocumentObject(data, "Document")
        val expected = options?.expectedUpdatedAt
        val query = expected?.let { listOf("expectedUpdatedAt" to it) } ?: emptyList()
        return transport.sendJson(
            method = "PUT",
            path = appendPathSegment(documentsPath(), id),
            query = query,
            bodyText = bodyText,
            idempotent = expected == null,
            options = options?.request,
            deserializer = storedDocumentSerializer,
        )
    }

    suspend fun delete(id: String, options: WriteConditionOptions? = null): DeletedResponse {
        val expected = options?.expectedUpdatedAt
        val query = expected?.let { listOf("expectedUpdatedAt" to it) } ?: emptyList()
        return transport.sendJson(
            method = "DELETE",
            path = appendPathSegment(documentsPath(), id),
            query = query,
            idempotent = false,
            options = options?.request,
            deserializer = DeletedResponse.serializer(),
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
    )

    fun watch(options: WatchOptions? = null): Flow<LiveSnapshot<T>> = query().watch(options)

    fun watchQuery(request: QueryRequest, options: WatchOptions? = null): Flow<LiveSnapshot<T>> =
        liveQueryFlow(
            transport = transport,
            path = buildScopedPath(projectId, "databases", database, "live"),
            collection = name,
            request = request,
            options = options,
            itemSerializer = storedDocumentSerializer,
        )

    suspend fun runQuery(request: QueryRequest, options: RequestOptions? = null): QueryResponse<T> {
        val getParams = tryBuildQueryGetParams(request)
        if (getParams != null) {
            return transport.sendJson(
                method = "GET",
                path = documentsPath(),
                query = getParams,
                idempotent = true,
                options = options,
                deserializer = queryResponseSerializer,
            )
        }
        return transport.sendJson(
            method = "POST",
            path = queryPath(),
            bodyText = request.toJsonObject().toString(),
            idempotent = true,
            options = options,
            deserializer = queryResponseSerializer,
        )
    }

    suspend fun aggregate(options: AggregateOptions? = null): AggregateResponse {
        val body = buildAggregateBody(options)
        val answer = transport.sendJson(
            method = "POST",
            path = buildScopedPath(projectId, "databases", database, "collections", name, "aggregate"),
            bodyText = body.toString(),
            idempotent = true,
            options = options?.request,
            deserializer = AggregateResponse.serializer(),
        )
        return checkAggregateAnswer(options, answer)
    }

    suspend fun vectorSearch(
        field: String,
        vector: List<Double>,
        options: VectorSearchOptions? = null,
    ): VectorSearchResponse {
        val body = buildVectorSearchBody(field, vector, options?.where, options?.limit)
        return transport.sendJson(
            method = "POST",
            path = buildScopedPath(projectId, "databases", database, "collections", name, "vector-search"),
            bodyText = body.toString(),
            idempotent = true,
            options = options?.request,
            deserializer = VectorSearchResponse.serializer(),
        )
    }

    private fun encodeDocumentObject(value: T, label: String): String {
        val element = try {
            transport.json.encodeToJsonElement(serializer, value)
        } catch (cause: SerializationException) {
            throw TerraScaleError(
                kind = TerraScaleErrorKind.INVALID,
                code = "invalid_document",
                message = "Failed to encode $label: ${cause.message ?: cause}",
                cause = cause,
            )
        }
        if (element !is JsonObject) {
            throw TerraScaleError(
                kind = TerraScaleErrorKind.INVALID,
                code = "invalid_document",
                message = "$label must be a JSON object.",
            )
        }
        return element.toString()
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
