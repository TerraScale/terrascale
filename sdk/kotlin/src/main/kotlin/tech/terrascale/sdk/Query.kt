package tech.terrascale.sdk

import kotlinx.coroutines.flow.Flow
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive

const val MAX_GET_QUERY_LENGTH: Int = 4095

data class IncludeSpec(
    val relation: String,
    val alias: String? = null,
    val where: FilterNode? = null,
    val sort: List<SortSpec>? = null,
    val limit: Int? = null,
    val include: List<IncludeSpec>? = null,
) {
    fun toJsonObject(): JsonObject {
        val entries = LinkedHashMap<String, JsonElement>(6)
        entries["relation"] = JsonPrimitive(relation)
        if (alias != null) {
            entries["as"] = JsonPrimitive(alias)
        }
        if (where != null) {
            entries["where"] = where.toJsonObject()
        }
        if (!sort.isNullOrEmpty()) {
            val arr = ArrayList<JsonElement>(sort.size)
            for (i in 0 until sort.size) {
                arr.add(sort[i].toJsonObject())
            }
            entries["sort"] = JsonArray(arr)
        }
        if (limit != null) {
            entries["limit"] = JsonPrimitive(limit)
        }
        if (!include.isNullOrEmpty()) {
            val arr = ArrayList<JsonElement>(include.size)
            for (i in 0 until include.size) {
                arr.add(include[i].toJsonObject())
            }
            entries["include"] = JsonArray(arr)
        }
        return JsonObject(entries)
    }

    internal fun writeCanonicalJson(sb: StringBuilder) {
        sb.append('{')
        var first = true
        if (alias != null) {
            first = false
            sb.append("\"as\":")
            appendJsonString(sb, alias)
        }
        if (!include.isNullOrEmpty()) {
            if (!first) {
                sb.append(',')
            }
            first = false
            sb.append("\"include\":[")
            var i = 0
            val size = include.size
            while (i < size) {
                if (i > 0) {
                    sb.append(',')
                }
                include[i].writeCanonicalJson(sb)
                i++
            }
            sb.append(']')
        }
        if (limit != null) {
            if (!first) {
                sb.append(',')
            }
            first = false
            sb.append("\"limit\":")
            sb.append(limit)
        }
        if (!first) {
            sb.append(',')
        }
        sb.append("\"relation\":")
        appendJsonString(sb, relation)
        if (!sort.isNullOrEmpty()) {
            sb.append(",\"sort\":[")
            var i = 0
            val size = sort.size
            while (i < size) {
                if (i > 0) {
                    sb.append(',')
                }
                sort[i].writeCanonicalJson(sb)
                i++
            }
            sb.append(']')
        }
        if (where != null) {
            sb.append(",\"where\":")
            where.writeCanonicalJson(sb)
        }
        sb.append('}')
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
        val entries = LinkedHashMap<String, JsonElement>(8)
        if (where != null) {
            entries["where"] = where.toJsonObject()
        }
        val hasSort = !sort.isNullOrEmpty()
        val hasOrderBy = !orderBy.isNullOrEmpty()
        if (hasSort || hasOrderBy) {
            val size = (sort?.size ?: 0) + (orderBy?.size ?: 0)
            val sortEntries = ArrayList<JsonElement>(size)
            if (sort != null) {
                for (i in 0 until sort.size) {
                    sortEntries.add(sort[i].toJsonObject())
                }
            }
            if (orderBy != null) {
                for (i in 0 until orderBy.size) {
                    sortEntries.add(orderBy[i].toJsonObject())
                }
            }
            entries["sort"] = JsonArray(sortEntries)
        }
        if (!include.isNullOrEmpty()) {
            val arr = ArrayList<JsonElement>(include.size)
            for (i in 0 until include.size) {
                arr.add(include[i].toJsonObject())
            }
            entries["include"] = JsonArray(arr)
        }
        val hasSelect = !select.isNullOrEmpty()
        val hasComputed = !computed.isNullOrEmpty()
        if (hasSelect || hasComputed) {
            val size = (select?.size ?: 0) + (computed?.size ?: 0)
            val selectEntries = ArrayList<JsonElement>(size)
            if (select != null) {
                for (i in 0 until select.size) {
                    selectEntries.add(JsonPrimitive(select[i]))
                }
            }
            if (computed != null) {
                for (i in 0 until computed.size) {
                    selectEntries.add(computed[i].toJsonObject())
                }
            }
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

    internal fun writeJson(sb: StringBuilder) {
        sb.append('{')
        var first = true
        if (where != null) {
            first = false
            sb.append("\"where\":")
            where.writeCanonicalJson(sb)
        }
        val hasSort = !sort.isNullOrEmpty()
        val hasOrderBy = !orderBy.isNullOrEmpty()
        if (hasSort || hasOrderBy) {
            if (!first) {
                sb.append(',')
            }
            first = false
            sb.append("\"sort\":[")
            var wrote = false
            if (sort != null) {
                var i = 0
                val size = sort.size
                while (i < size) {
                    if (wrote) {
                        sb.append(',')
                    }
                    sort[i].writeCanonicalJson(sb)
                    wrote = true
                    i++
                }
            }
            if (orderBy != null) {
                var i = 0
                val size = orderBy.size
                while (i < size) {
                    if (wrote) {
                        sb.append(',')
                    }
                    when (val item = orderBy[i]) {
                        is QuerySort.ByField -> item.spec.writeCanonicalJson(sb)
                        is QuerySort.ByExpression -> appendCanonicalJson(sb, item.sort.toJsonObject())
                    }
                    wrote = true
                    i++
                }
            }
            sb.append(']')
        }
        if (!include.isNullOrEmpty()) {
            if (!first) {
                sb.append(',')
            }
            first = false
            sb.append("\"include\":[")
            var i = 0
            val size = include.size
            while (i < size) {
                if (i > 0) {
                    sb.append(',')
                }
                include[i].writeCanonicalJson(sb)
                i++
            }
            sb.append(']')
        }
        val hasSelect = !select.isNullOrEmpty()
        val hasComputed = !computed.isNullOrEmpty()
        if (hasSelect || hasComputed) {
            if (!first) {
                sb.append(',')
            }
            first = false
            sb.append("\"select\":[")
            var wrote = false
            if (select != null) {
                var i = 0
                val size = select.size
                while (i < size) {
                    if (wrote) {
                        sb.append(',')
                    }
                    appendJsonString(sb, select[i])
                    wrote = true
                    i++
                }
            }
            if (computed != null) {
                var i = 0
                val size = computed.size
                while (i < size) {
                    if (wrote) {
                        sb.append(',')
                    }
                    appendCanonicalJson(sb, computed[i].toJsonObject())
                    wrote = true
                    i++
                }
            }
            sb.append(']')
        }
        if (limit != null) {
            if (!first) {
                sb.append(',')
            }
            first = false
            sb.append("\"limit\":")
            sb.append(limit)
        }
        if (offset != null) {
            if (!first) {
                sb.append(',')
            }
            first = false
            sb.append("\"offset\":")
            sb.append(offset)
        }
        if (!cursor.isNullOrEmpty()) {
            if (!first) {
                sb.append(',')
            }
            first = false
            sb.append("\"cursor\":")
            appendJsonString(sb, cursor)
        }
        if (includeTotal != null) {
            if (!first) {
                sb.append(',')
            }
            sb.append("\"includeTotal\":")
            sb.append(if (includeTotal) "true" else "false")
        }
        sb.append('}')
    }

    internal fun toJsonString(): String {
        val sb = StringBuilder(128)
        writeJson(sb)
        return sb.toString()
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

class QueryBuilder<T> private constructor(
    private val execute: suspend (QueryRequest, RequestOptions?) -> QueryResponse<T>,
    private val live: (QueryRequest, WatchOptions?) -> Flow<LiveSnapshot<T>>,
    private val collection: CollectionHandle<T>?,
    private val whereChain: WhereChain?,
    private val sortChain: ChainNode<QuerySort>?,
    private val includeChain: ChainNode<IncludeSpec>?,
    private val selectedFields: List<String>?,
    private val limitValue: Int?,
    private val offsetValue: Int?,
    private val cursorValue: String?,
    private val includeTotalValue: Boolean?,
    private val computedChain: ChainNode<ComputedField>?,
    private val allFieldSorts: Boolean,
) {
    internal constructor(
        execute: suspend (QueryRequest, RequestOptions?) -> QueryResponse<T>,
        live: (QueryRequest, WatchOptions?) -> Flow<LiveSnapshot<T>>,
        collection: CollectionHandle<T>? = null,
    ) : this(
        execute = execute,
        live = live,
        collection = collection,
        whereChain = null,
        sortChain = null,
        includeChain = null,
        selectedFields = null,
        limitValue = null,
        offsetValue = null,
        cursorValue = null,
        includeTotalValue = null,
        computedChain = null,
        allFieldSorts = true,
    )

    fun where(filter: FilterNode): QueryBuilder<T> = pushWhereNode(FilterOperator.AND, filter)

    fun and(filter: FilterNode): QueryBuilder<T> = pushWhereNode(FilterOperator.AND, filter)

    fun or(filter: FilterNode): QueryBuilder<T> = pushWhereNode(FilterOperator.OR, filter)

    fun not(filter: FilterNode): QueryBuilder<T> = pushWhereNode(FilterOperator.AND, Filter.not(filter))

    fun whereEq(field: String, value: JsonElement): QueryBuilder<T> = pushLeaf(FilterOperator.EQ, field, value)

    fun whereEq(field: String, value: String?): QueryBuilder<T> = pushLeaf(FilterOperator.EQ, field, value)

    fun whereEq(field: String, value: Number): QueryBuilder<T> = pushLeaf(FilterOperator.EQ, field, value)

    fun whereEq(field: String, value: Boolean): QueryBuilder<T> = pushLeaf(FilterOperator.EQ, field, value)

    fun whereNeq(field: String, value: JsonElement): QueryBuilder<T> = pushLeaf(FilterOperator.NEQ, field, value)

    fun whereNeq(field: String, value: String?): QueryBuilder<T> = pushLeaf(FilterOperator.NEQ, field, value)

    fun whereNeq(field: String, value: Number): QueryBuilder<T> = pushLeaf(FilterOperator.NEQ, field, value)

    fun whereNeq(field: String, value: Boolean): QueryBuilder<T> = pushLeaf(FilterOperator.NEQ, field, value)

    fun whereGt(field: String, value: JsonElement): QueryBuilder<T> = pushLeaf(FilterOperator.GT, field, value)

    fun whereGt(field: String, value: String): QueryBuilder<T> = pushLeaf(FilterOperator.GT, field, value)

    fun whereGt(field: String, value: Number): QueryBuilder<T> = pushLeaf(FilterOperator.GT, field, value)

    fun whereGte(field: String, value: JsonElement): QueryBuilder<T> = pushLeaf(FilterOperator.GTE, field, value)

    fun whereGte(field: String, value: String): QueryBuilder<T> = pushLeaf(FilterOperator.GTE, field, value)

    fun whereGte(field: String, value: Number): QueryBuilder<T> = pushLeaf(FilterOperator.GTE, field, value)

    fun whereLt(field: String, value: JsonElement): QueryBuilder<T> = pushLeaf(FilterOperator.LT, field, value)

    fun whereLt(field: String, value: String): QueryBuilder<T> = pushLeaf(FilterOperator.LT, field, value)

    fun whereLt(field: String, value: Number): QueryBuilder<T> = pushLeaf(FilterOperator.LT, field, value)

    fun whereLte(field: String, value: JsonElement): QueryBuilder<T> = pushLeaf(FilterOperator.LTE, field, value)

    fun whereLte(field: String, value: String): QueryBuilder<T> = pushLeaf(FilterOperator.LTE, field, value)

    fun whereLte(field: String, value: Number): QueryBuilder<T> = pushLeaf(FilterOperator.LTE, field, value)

    fun whereIn(field: String, values: List<JsonElement>): QueryBuilder<T> = where(Filter.inList(field, values))

    @JvmName("whereInStrings")
    fun whereIn(field: String, values: List<String>): QueryBuilder<T> = where(Filter.inList(field, values))

    fun whereNotIn(field: String, values: List<JsonElement>): QueryBuilder<T> = where(Filter.notIn(field, values))

    @JvmName("whereNotInStrings")
    fun whereNotIn(field: String, values: List<String>): QueryBuilder<T> = where(Filter.notIn(field, values))

    fun whereContains(field: String, value: String): QueryBuilder<T> = pushLeaf(FilterOperator.CONTAINS, field, value)

    fun whereIContains(field: String, value: String): QueryBuilder<T> = pushLeaf(FilterOperator.I_CONTAINS, field, value)

    fun whereStartsWith(field: String, value: String): QueryBuilder<T> = pushLeaf(FilterOperator.STARTS_WITH, field, value)

    fun whereEndsWith(field: String, value: String): QueryBuilder<T> = pushLeaf(FilterOperator.ENDS_WITH, field, value)

    fun whereArrayContains(field: String, value: JsonElement): QueryBuilder<T> = pushLeaf(FilterOperator.ARRAY_CONTAINS, field, value)

    fun whereArrayContains(field: String, value: String): QueryBuilder<T> = pushLeaf(FilterOperator.ARRAY_CONTAINS, field, value)

    fun whereIsNull(field: String): QueryBuilder<T> = pushLeaf(FilterOperator.IS_NULL, field, NO_VALUE)

    fun whereIsNotNull(field: String): QueryBuilder<T> = pushLeaf(FilterOperator.IS_NULL, field, false)

    fun whereExists(field: String, present: Boolean = true): QueryBuilder<T> = pushLeaf(FilterOperator.EXISTS, field, present)

    fun whereRelation(relation: String, where: FilterNode? = null): QueryBuilder<T> =
        this.where(Filter.relation(relation, where))

    fun sort(field: String, direction: SortDirection = SortDirection.ASC): QueryBuilder<T> =
        copyState(
            sortChain = ChainNode(
                QuerySort.ByField(SortSpec(field, direction)),
                sortChain,
                (sortChain?.size ?: 0) + 1,
            ),
            allFieldSorts = allFieldSorts,
        )

    fun sort(expr: ExpressionNode, direction: SortDirection = SortDirection.ASC): QueryBuilder<T> =
        copyState(
            sortChain = ChainNode(
                QuerySort.ByExpression(ExpressionSort(expr, direction)),
                sortChain,
                (sortChain?.size ?: 0) + 1,
            ),
            allFieldSorts = false,
        )

    fun compute(alias: String, expr: ExpressionNode): QueryBuilder<T> =
        copyState(
            computedChain = ChainNode(
                ComputedField(alias, expr),
                computedChain,
                (computedChain?.size ?: 0) + 1,
            ),
        )

    fun include(
        relation: String,
        alias: String? = null,
        where: FilterNode? = null,
        sort: List<SortSpec>? = null,
        limit: Int? = null,
        include: List<IncludeSpec>? = null,
    ): QueryBuilder<T> = includeSpec(IncludeSpec(relation, alias, where, sort, limit, include))

    fun includeSpec(spec: IncludeSpec): QueryBuilder<T> =
        copyState(
            includeChain = ChainNode(spec, includeChain, (includeChain?.size ?: 0) + 1),
        )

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
        val whereNode = whereChain?.toFilterNode()
        val sortList: List<SortSpec>?
        val orderByList: List<QuerySort>?
        if (sortChain == null) {
            sortList = null
            orderByList = null
        } else if (allFieldSorts) {
            val specs = ArrayList<SortSpec>(sortChain.size)
            var cursor: ChainNode<QuerySort>? = sortChain
            while (cursor != null) {
                specs.add((cursor.value as QuerySort.ByField).spec)
                cursor = cursor.prev
            }
            specs.reverse()
            sortList = specs
            orderByList = null
        } else {
            sortList = null
            orderByList = sortChain.toList()
        }
        return QueryRequest(
            where = whereNode,
            sort = sortList,
            include = includeChain?.toList(),
            select = selectedFields,
            limit = limitValue,
            offset = offsetValue,
            cursor = cursorValue,
            includeTotal = includeTotalValue,
            computed = computedChain?.toList(),
            orderBy = orderByList,
        )
    }

    internal fun tryBuildGetQueryString(): String? {
        if (computedChain != null || (sortChain != null && !allFieldSorts)) {
            return null
        }
        if (includeChain != null) {
            var c: ChainNode<IncludeSpec>? = includeChain
            while (c != null) {
                val spec = c.value
                if (spec.alias != null ||
                    spec.where != null ||
                    !spec.sort.isNullOrEmpty() ||
                    spec.limit != null ||
                    !spec.include.isNullOrEmpty() ||
                    !isSimpleToken(spec.relation)
                ) {
                    return null
                }
                c = c.prev
            }
        }
        if (sortChain != null) {
            var c: ChainNode<QuerySort>? = sortChain
            while (c != null) {
                val field = (c.value as QuerySort.ByField).spec.field
                if (!isSimpleToken(field) || field[0] == '-' || field[0] == '+') {
                    return null
                }
                c = c.prev
            }
        }
        if (!selectedFields.isNullOrEmpty()) {
            var i = 0
            val size = selectedFields.size
            while (i < size) {
                if (!isSimpleToken(selectedFields[i])) {
                    return null
                }
                i++
            }
        }
        val sb = StringBuilder(256)
        if (!cursorValue.isNullOrEmpty()) {
            appendQueryParam(sb, "cursor", cursorValue)
        }
        if (includeChain != null) {
            sb.append(if (sb.isEmpty()) '?' else '&')
            sb.append("include=")
            writeIncludeChainQuery(includeChain, sb)
        }
        if (includeTotalValue == false) {
            appendRawParam(sb, "includeTotal", "false")
        }
        if (limitValue != null && limitValue != DEFAULT_QUERY_LIMIT) {
            sb.append(if (sb.isEmpty()) '?' else '&')
            sb.append("limit=")
            sb.append(limitValue)
        }
        if (offsetValue != null && offsetValue != 0) {
            sb.append(if (sb.isEmpty()) '?' else '&')
            sb.append("offset=")
            sb.append(offsetValue)
        }
        if (!selectedFields.isNullOrEmpty()) {
            sb.append(if (sb.isEmpty()) '?' else '&')
            sb.append("select=")
            var i = 0
            val size = selectedFields.size
            while (i < size) {
                if (i > 0) {
                    sb.append("%2C")
                }
                appendPercentEncoded(sb, selectedFields[i])
                i++
            }
        }
        if (sortChain != null) {
            sb.append(if (sb.isEmpty()) '?' else '&')
            sb.append("sort=")
            writeSortChainQuery(sortChain, sb)
        }
        if (whereChain != null) {
            val whereSb = StringBuilder(128)
            whereChain.writeCanonicalJson(whereSb)
            sb.append(if (sb.isEmpty()) '?' else '&')
            sb.append("where=")
            appendPercentEncoded(sb, whereSb as CharSequence)
        }
        if (sb.isNotEmpty() && sb.length - 1 > MAX_GET_QUERY_LENGTH) {
            return null
        }
        return sb.toString()
    }

    suspend fun run(options: RequestOptions? = null): QueryResponse<T> {
        val handle = collection
        if (handle != null) {
            val encoded = tryBuildGetQueryString()
            if (encoded != null) {
                return handle.runGetQuery(encoded, options)
            }
        }
        return execute(toRequest(), options)
    }

    fun watch(options: WatchOptions? = null): Flow<LiveSnapshot<T>> = live(toRequest(), options)

    suspend fun first(options: RequestOptions? = null): StoredDocument<T>? {
        val response = copyState(limitValue = 1, includeTotalValue = false).run(options)
        return response.items.firstOrNull()
    }

    private fun pushWhereNode(combineOp: FilterOperator, filter: FilterNode): QueryBuilder<T> {
        val prev = whereChain
        val runLen = if (prev != null && prev.combineOp == combineOp) prev.runLength + 1 else if (prev != null) 2 else 1
        return copyState(whereChain = WhereChain(combineOp, null, null, null, filter, prev, runLen))
    }

    private fun pushLeaf(leafOp: FilterOperator, field: String, rawValue: Any?): QueryBuilder<T> {
        val prev = whereChain
        val runLen = if (prev != null && prev.combineOp == FilterOperator.AND) prev.runLength + 1 else if (prev != null) 2 else 1
        return copyState(whereChain = WhereChain(FilterOperator.AND, field, leafOp, rawValue, null, prev, runLen))
    }

    private fun writeIncludeChainQuery(node: ChainNode<IncludeSpec>, sb: StringBuilder) {
        val p = node.prev
        if (p != null) {
            writeIncludeChainQuery(p, sb)
            sb.append("%2C")
        }
        appendPercentEncoded(sb, node.value.relation)
    }

    private fun writeSortChainQuery(node: ChainNode<QuerySort>, sb: StringBuilder) {
        val p = node.prev
        if (p != null) {
            writeSortChainQuery(p, sb)
            sb.append("%2C")
        }
        val spec = (node.value as QuerySort.ByField).spec
        if (spec.direction == SortDirection.DESC) {
            sb.append('-')
        }
        appendPercentEncoded(sb, spec.field)
    }

    private fun copyState(
        whereChain: WhereChain? = this.whereChain,
        sortChain: ChainNode<QuerySort>? = this.sortChain,
        includeChain: ChainNode<IncludeSpec>? = this.includeChain,
        selectedFields: List<String>? = this.selectedFields,
        limitValue: Int? = this.limitValue,
        offsetValue: Int? = this.offsetValue,
        cursorValue: String? = this.cursorValue,
        setCursor: Boolean = false,
        includeTotalValue: Boolean? = this.includeTotalValue,
        computedChain: ChainNode<ComputedField>? = this.computedChain,
        allFieldSorts: Boolean = this.allFieldSorts,
    ): QueryBuilder<T> = QueryBuilder(
        execute = execute,
        live = live,
        collection = collection,
        whereChain = whereChain,
        sortChain = sortChain,
        includeChain = includeChain,
        selectedFields = selectedFields,
        limitValue = limitValue,
        offsetValue = offsetValue,
        cursorValue = if (setCursor) cursorValue else this.cursorValue,
        includeTotalValue = includeTotalValue,
        computedChain = computedChain,
        allFieldSorts = allFieldSorts,
    )
}
