package tech.terrascale.sdk

import kotlinx.coroutines.flow.Flow
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonNull
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive

const val MAX_GET_QUERY_LENGTH: Int = 2048
private const val DEFAULT_QUERY_LIMIT: Int = 50
private const val UNREPRESENTABLE: String = "\u0000"

data class IncludeSpec(
    val relation: String,
    val alias: String? = null,
    val where: FilterNode? = null,
    val sort: List<SortSpec>? = null,
    val limit: Int? = null,
    val include: List<IncludeSpec>? = null,
) {
    fun toJsonObject(): JsonObject {
        val entries = LinkedHashMap<String, JsonElement>()
        entries["relation"] = JsonPrimitive(relation)
        if (alias != null) {
            entries["as"] = JsonPrimitive(alias)
        }
        if (where != null) {
            entries["where"] = where.toJsonObject()
        }
        if (!sort.isNullOrEmpty()) {
            entries["sort"] = JsonArray(sort.map { it.toJsonObject() })
        }
        if (limit != null) {
            entries["limit"] = JsonPrimitive(limit)
        }
        if (!include.isNullOrEmpty()) {
            entries["include"] = JsonArray(include.map { it.toJsonObject() })
        }
        return JsonObject(entries)
    }
}

data class QueryRequest(
    val where: FilterNode? = null,
    val sort: List<SortSpec>? = null,
    val include: List<IncludeSpec>? = null,
    val select: List<String>? = null,
    val limit: Int? = null,
    val offset: Int? = null,
    val cursor: String? = null,
    val includeTotal: Boolean? = null,
    val computed: List<ComputedField>? = null,
    val orderBy: List<QuerySort>? = null,
) {
    fun toJsonObject(): JsonObject {
        val entries = LinkedHashMap<String, JsonElement>()
        if (where != null) {
            entries["where"] = where.toJsonObject()
        }
        val sortEntries = sort.orEmpty().map { it.toJsonObject() } + orderBy.orEmpty().map { it.toJsonObject() }
        if (sortEntries.isNotEmpty()) {
            entries["sort"] = JsonArray(sortEntries)
        }
        if (!include.isNullOrEmpty()) {
            entries["include"] = JsonArray(include.map { it.toJsonObject() })
        }
        val selectEntries = select.orEmpty().map(::JsonPrimitive) + computed.orEmpty().map { it.toJsonObject() }
        if (selectEntries.isNotEmpty()) {
            entries["select"] = JsonArray(selectEntries)
        }
        if (limit != null) {
            entries["limit"] = JsonPrimitive(limit)
        }
        if (offset != null) {
            entries["offset"] = JsonPrimitive(offset)
        }
        if (!cursor.isNullOrEmpty()) {
            entries["cursor"] = JsonPrimitive(cursor)
        }
        if (includeTotal != null) {
            entries["includeTotal"] = JsonPrimitive(includeTotal)
        }
        return JsonObject(entries)
    }
}

data class ListDocumentsOptions(
    val where: FilterNode? = null,
    val sort: List<SortSpec>? = null,
    val include: List<IncludeSpec>? = null,
    val select: List<String>? = null,
    val limit: Int? = null,
    val offset: Int? = null,
    val cursor: String? = null,
    val includeTotal: Boolean? = null,
    val request: RequestOptions? = null,
)

class QueryBuilder<T> internal constructor(
    private val execute: suspend (QueryRequest, RequestOptions?) -> QueryResponse<T>,
    private val live: (QueryRequest, WatchOptions?) -> Flow<LiveSnapshot<T>>,
    private val whereNode: FilterNode? = null,
    private val sorts: List<QuerySort> = emptyList(),
    private val includes: List<IncludeSpec> = emptyList(),
    private val selectedFields: List<String>? = null,
    private val limitValue: Int? = null,
    private val offsetValue: Int? = null,
    private val cursorValue: String? = null,
    private val includeTotalValue: Boolean? = null,
    private val computedFields: List<ComputedField> = emptyList(),
) {
    fun where(filter: FilterNode): QueryBuilder<T> =
        copyState(whereNode = combineFilters(FilterOperator.AND, whereNode, filter))

    fun and(filter: FilterNode): QueryBuilder<T> =
        copyState(whereNode = combineFilters(FilterOperator.AND, whereNode, filter))

    fun or(filter: FilterNode): QueryBuilder<T> =
        copyState(whereNode = combineFilters(FilterOperator.OR, whereNode, filter))

    fun not(filter: FilterNode): QueryBuilder<T> =
        copyState(whereNode = combineFilters(FilterOperator.AND, whereNode, Filter.not(filter)))

    fun whereEq(field: String, value: JsonElement): QueryBuilder<T> = where(Filter.eq(field, value))

    fun whereEq(field: String, value: String?): QueryBuilder<T> = where(Filter.eq(field, value))

    fun whereEq(field: String, value: Number): QueryBuilder<T> = where(Filter.eq(field, value))

    fun whereEq(field: String, value: Boolean): QueryBuilder<T> = where(Filter.eq(field, value))

    fun whereNeq(field: String, value: JsonElement): QueryBuilder<T> = where(Filter.neq(field, value))

    fun whereNeq(field: String, value: String?): QueryBuilder<T> = where(Filter.neq(field, value))

    fun whereNeq(field: String, value: Number): QueryBuilder<T> = where(Filter.neq(field, value))

    fun whereNeq(field: String, value: Boolean): QueryBuilder<T> = where(Filter.neq(field, value))

    fun whereGt(field: String, value: JsonElement): QueryBuilder<T> = where(Filter.gt(field, value))

    fun whereGt(field: String, value: String): QueryBuilder<T> = where(Filter.gt(field, value))

    fun whereGt(field: String, value: Number): QueryBuilder<T> = where(Filter.gt(field, value))

    fun whereGte(field: String, value: JsonElement): QueryBuilder<T> = where(Filter.gte(field, value))

    fun whereGte(field: String, value: String): QueryBuilder<T> = where(Filter.gte(field, value))

    fun whereGte(field: String, value: Number): QueryBuilder<T> = where(Filter.gte(field, value))

    fun whereLt(field: String, value: JsonElement): QueryBuilder<T> = where(Filter.lt(field, value))

    fun whereLt(field: String, value: String): QueryBuilder<T> = where(Filter.lt(field, value))

    fun whereLt(field: String, value: Number): QueryBuilder<T> = where(Filter.lt(field, value))

    fun whereLte(field: String, value: JsonElement): QueryBuilder<T> = where(Filter.lte(field, value))

    fun whereLte(field: String, value: String): QueryBuilder<T> = where(Filter.lte(field, value))

    fun whereLte(field: String, value: Number): QueryBuilder<T> = where(Filter.lte(field, value))

    fun whereIn(field: String, values: List<JsonElement>): QueryBuilder<T> = where(Filter.inList(field, values))

    @JvmName("whereInStrings")
    fun whereIn(field: String, values: List<String>): QueryBuilder<T> = where(Filter.inList(field, values))

    fun whereNotIn(field: String, values: List<JsonElement>): QueryBuilder<T> = where(Filter.notIn(field, values))

    @JvmName("whereNotInStrings")
    fun whereNotIn(field: String, values: List<String>): QueryBuilder<T> = where(Filter.notIn(field, values))

    fun whereContains(field: String, value: String): QueryBuilder<T> = where(Filter.contains(field, value))

    fun whereIContains(field: String, value: String): QueryBuilder<T> = where(Filter.iContains(field, value))

    fun whereStartsWith(field: String, value: String): QueryBuilder<T> = where(Filter.startsWith(field, value))

    fun whereEndsWith(field: String, value: String): QueryBuilder<T> = where(Filter.endsWith(field, value))

    fun whereArrayContains(field: String, value: JsonElement): QueryBuilder<T> = where(Filter.arrayContains(field, value))

    fun whereArrayContains(field: String, value: String): QueryBuilder<T> = where(Filter.arrayContains(field, value))

    fun whereIsNull(field: String): QueryBuilder<T> = where(Filter.isNull(field))

    fun whereIsNotNull(field: String): QueryBuilder<T> = where(Filter.isNotNull(field))

    fun whereExists(field: String, present: Boolean = true): QueryBuilder<T> = where(Filter.exists(field, present))

    fun whereRelation(relation: String, where: FilterNode? = null): QueryBuilder<T> =
        this.where(Filter.relation(relation, where))

    fun sort(field: String, direction: SortDirection = SortDirection.ASC): QueryBuilder<T> =
        copyState(sorts = sorts + QuerySort.ByField(SortSpec(field, direction)))

    fun sort(expr: ExpressionNode, direction: SortDirection = SortDirection.ASC): QueryBuilder<T> =
        copyState(sorts = sorts + QuerySort.ByExpression(ExpressionSort(expr, direction)))

    fun compute(alias: String, expr: ExpressionNode): QueryBuilder<T> =
        copyState(computedFields = computedFields + ComputedField(alias, expr))

    fun include(
        relation: String,
        alias: String? = null,
        where: FilterNode? = null,
        sort: List<SortSpec>? = null,
        limit: Int? = null,
        include: List<IncludeSpec>? = null,
    ): QueryBuilder<T> = includeSpec(IncludeSpec(relation, alias, where, sort, limit, include))

    fun includeSpec(spec: IncludeSpec): QueryBuilder<T> =
        copyState(includes = includes + spec)

    fun select(fields: List<String>): QueryBuilder<T> =
        copyState(selectedFields = fields.toList())

    fun select(vararg fields: String): QueryBuilder<T> =
        copyState(selectedFields = fields.toList())

    fun limit(value: Int): QueryBuilder<T> = copyState(limitValue = value)

    fun offset(value: Int): QueryBuilder<T> = copyState(offsetValue = value)

    fun cursor(value: String?): QueryBuilder<T> =
        copyState(cursorValue = if (value.isNullOrEmpty()) null else value, setCursor = true)

    fun includeTotal(value: Boolean = true): QueryBuilder<T> = copyState(includeTotalValue = value)

    fun toRequest(): QueryRequest {
        val fieldSorts = sorts.mapNotNull { (it as? QuerySort.ByField)?.spec }
        val onlyFields = fieldSorts.size == sorts.size
        return QueryRequest(
            where = whereNode,
            sort = if (onlyFields) fieldSorts.ifEmpty { null } else null,
            include = includes.ifEmpty { null },
            select = selectedFields,
            limit = limitValue,
            offset = offsetValue,
            cursor = cursorValue,
            includeTotal = includeTotalValue,
            computed = computedFields.ifEmpty { null },
            orderBy = if (onlyFields) null else sorts,
        )
    }

    suspend fun run(options: RequestOptions? = null): QueryResponse<T> = execute(toRequest(), options)

    fun watch(options: WatchOptions? = null): Flow<LiveSnapshot<T>> = live(toRequest(), options)

    suspend fun first(options: RequestOptions? = null): StoredDocument<T>? {
        val response = copyState(limitValue = 1, includeTotalValue = false).run(options)
        return response.items.firstOrNull()
    }

    private fun copyState(
        whereNode: FilterNode? = this.whereNode,
        sorts: List<QuerySort> = this.sorts,
        includes: List<IncludeSpec> = this.includes,
        selectedFields: List<String>? = this.selectedFields,
        limitValue: Int? = this.limitValue,
        offsetValue: Int? = this.offsetValue,
        cursorValue: String? = this.cursorValue,
        setCursor: Boolean = false,
        includeTotalValue: Boolean? = this.includeTotalValue,
        computedFields: List<ComputedField> = this.computedFields,
    ): QueryBuilder<T> = QueryBuilder(
        execute = execute,
        live = live,
        whereNode = whereNode,
        sorts = sorts,
        includes = includes,
        selectedFields = selectedFields,
        limitValue = limitValue,
        offsetValue = offsetValue,
        cursorValue = if (setCursor) cursorValue else this.cursorValue,
        includeTotalValue = includeTotalValue,
        computedFields = computedFields,
    )
}

internal fun tryBuildQueryGetParams(request: QueryRequest): List<Pair<String, String>>? {
    if (!request.computed.isNullOrEmpty() || !request.orderBy.isNullOrEmpty()) {
        return null
    }
    val include = encodeSimpleIncludes(request.include)
    if (include == UNREPRESENTABLE) {
        return null
    }
    val sort = encodeSimpleSorts(request.sort)
    if (sort == UNREPRESENTABLE) {
        return null
    }
    val select = encodeSimpleSelect(request.select)
    if (select == UNREPRESENTABLE) {
        return null
    }
    val whereJson = request.where?.let { canonicalJsonEncode(it.toJsonObject()) }
    val params = ArrayList<Pair<String, String>>(8)
    if (!request.cursor.isNullOrEmpty()) {
        params.add("cursor" to request.cursor)
    }
    if (include != null) {
        params.add("include" to include)
    }
    if (request.includeTotal == false) {
        params.add("includeTotal" to "false")
    }
    if (request.limit != null && request.limit != DEFAULT_QUERY_LIMIT) {
        params.add("limit" to request.limit.toString())
    }
    if (request.offset != null && request.offset != 0) {
        params.add("offset" to request.offset.toString())
    }
    if (select != null) {
        params.add("select" to select)
    }
    if (sort != null) {
        params.add("sort" to sort)
    }
    if (whereJson != null) {
        params.add("where" to whereJson)
    }
    val encoded = encodeQueryString(params)
    if (encoded.isNotEmpty() && encoded.length - 1 > MAX_GET_QUERY_LENGTH) {
        return null
    }
    return params
}

private fun isSimpleToken(value: String): Boolean =
    value.isNotEmpty() && value.trim() == value && !value.contains(',')

private fun encodeSimpleIncludes(includes: List<IncludeSpec>?): String? {
    if (includes.isNullOrEmpty()) {
        return null
    }
    val names = ArrayList<String>(includes.size)
    for (spec in includes) {
        if (spec.alias != null ||
            spec.where != null ||
            !spec.sort.isNullOrEmpty() ||
            spec.limit != null ||
            !spec.include.isNullOrEmpty() ||
            !isSimpleToken(spec.relation)
        ) {
            return UNREPRESENTABLE
        }
        names.add(spec.relation)
    }
    return names.joinToString(",")
}

private fun encodeSimpleSorts(sorts: List<SortSpec>?): String? {
    if (sorts.isNullOrEmpty()) {
        return null
    }
    val entries = ArrayList<String>(sorts.size)
    for (spec in sorts) {
        if (!isSimpleToken(spec.field) || spec.field.startsWith("-") || spec.field.startsWith("+")) {
            return UNREPRESENTABLE
        }
        entries.add(if (spec.direction == SortDirection.DESC) "-${spec.field}" else spec.field)
    }
    return entries.joinToString(",")
}

private fun encodeSimpleSelect(select: List<String>?): String? {
    if (select.isNullOrEmpty()) {
        return null
    }
    for (field in select) {
        if (!isSimpleToken(field)) {
            return UNREPRESENTABLE
        }
    }
    return select.joinToString(",")
}

internal fun canonicalJsonEncode(element: JsonElement): String {
    return when (element) {
        is JsonNull -> "null"
        is JsonPrimitive -> element.toString()
        is JsonArray -> element.joinToString(prefix = "[", postfix = "]", separator = ",") { canonicalJsonEncode(it) }
        is JsonObject -> {
            val keys = element.keys.sorted()
            val sb = StringBuilder("{")
            for ((index, key) in keys.withIndex()) {
                if (index > 0) {
                    sb.append(',')
                }
                sb.append(JsonPrimitive(key).toString())
                sb.append(':')
                sb.append(canonicalJsonEncode(element.getValue(key)))
            }
            sb.append('}')
            sb.toString()
        }
    }
}
