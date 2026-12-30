package tech.terrascale.sdk

import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonNull
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import java.util.Arrays

internal const val DEFAULT_QUERY_LIMIT: Int = 50
internal const val UNREPRESENTABLE: String = "\u0000"
internal val NO_VALUE = Any()

internal class ChainNode<E>(
    val value: E,
    val prev: ChainNode<E>?,
    val size: Int,
) {
    fun toList(): List<E> {
        val result = ArrayList<E>(size)
        var cursor: ChainNode<E>? = this
        while (cursor != null) {
            result.add(cursor.value)
            cursor = cursor.prev
        }
        result.reverse()
        return result
    }
}

internal class WhereChain(
    val combineOp: FilterOperator,
    val field: String?,
    val leafOp: FilterOperator?,
    val rawValue: Any?,
    val node: FilterNode?,
    val prev: WhereChain?,
    val runLength: Int,
) {
    fun toFilterNode(): FilterNode {
        if (prev == null) {
            return leafToNode()
        }
        val items = ArrayList<FilterNode>(runLength)
        var cursor: WhereChain? = this
        var base: WhereChain? = null
        while (cursor != null) {
            items.add(cursor.leafToNode())
            val p = cursor.prev
            if (p == null) {
                break
            }
            if (p.prev == null || p.combineOp != combineOp) {
                base = p
                break
            }
            cursor = p
        }
        if (base != null) {
            val baseNode = base.toFilterNode()
            items.reverse()
            if (baseNode.op == combineOp && baseNode.children != null) {
                val merged = ArrayList<FilterNode>(baseNode.children.size + items.size)
                merged.addAll(baseNode.children)
                merged.addAll(items)
                return FilterNode(op = combineOp, children = merged)
            }
            val merged = ArrayList<FilterNode>(items.size + 1)
            merged.add(baseNode)
            merged.addAll(items)
            return FilterNode(op = combineOp, children = merged)
        }
        items.reverse()
        return FilterNode(op = combineOp, children = items)
    }

    private fun leafToNode(): FilterNode {
        if (node != null) {
            return node
        }
        val valueElement = if (rawValue === NO_VALUE) null else rawToJsonElement(rawValue)
        return FilterNode(op = leafOp!!, field = field, value = valueElement)
    }

    fun writeCanonicalJson(sb: StringBuilder) {
        if (prev == null) {
            writeLeafCanonicalJson(sb)
            return
        }
        sb.append("{\"children\":[")
        writeRunItems(this, combineOp, sb)
        sb.append("],\"op\":\"")
        sb.append(combineOp.wireValue)
        sb.append("\"}")
    }

    private fun writeRunItems(current: WhereChain, op: FilterOperator, sb: StringBuilder): Boolean {
        val p = current.prev
        val wrote = if (p == null) {
            false
        } else if (p.prev == null || p.combineOp != op) {
            if (p.prev == null && p.node != null && p.node.op == op && p.node.children != null) {
                val kids = p.node.children
                val kSize = kids.size
                var k = 0
                while (k < kSize) {
                    if (k > 0) {
                        sb.append(',')
                    }
                    kids[k].writeCanonicalJson(sb)
                    k++
                }
                kSize > 0
            } else {
                p.writeCanonicalJson(sb)
                true
            }
        } else {
            writeRunItems(p, op, sb)
        }
        if (wrote) {
            sb.append(',')
        }
        current.writeLeafCanonicalJson(sb)
        return true
    }

    private fun writeLeafCanonicalJson(sb: StringBuilder) {
        if (node != null) {
            node.writeCanonicalJson(sb)
            return
        }
        sb.append("{\"field\":")
        appendJsonString(sb, field!!)
        sb.append(",\"op\":\"")
        sb.append(leafOp!!.wireValue)
        sb.append('"')
        if (rawValue !== NO_VALUE) {
            sb.append(",\"value\":")
            appendRawJsonValue(sb, rawValue)
        }
        sb.append('}')
    }
}

internal fun rawToJsonElement(value: Any?): JsonElement = when (value) {
    null -> JsonNull
    is JsonElement -> value
    is String -> JsonPrimitive(value)
    is Number -> JsonPrimitive(value)
    is Boolean -> JsonPrimitive(value)
    else -> JsonPrimitive(value.toString())
}

internal fun appendRawJsonValue(sb: StringBuilder, value: Any?) {
    when (value) {
        null -> sb.append("null")
        is String -> appendJsonString(sb, value)
        is Int -> sb.append(value)
        is Long -> sb.append(value)
        is Boolean -> sb.append(if (value) "true" else "false")
        is Double -> sb.append(value)
        is Float -> sb.append(value)
        is Number -> sb.append(value.toString())
        is JsonElement -> appendCanonicalJson(sb, value)
        else -> appendJsonString(sb, value.toString())
    }
}

internal fun tryBuildQueryGetString(request: QueryRequest): String? {
    if (!request.computed.isNullOrEmpty() || !request.orderBy.isNullOrEmpty()) {
        return null
    }
    val includes = request.include
    if (!includes.isNullOrEmpty()) {
        var i = 0
        val size = includes.size
        while (i < size) {
            val spec = includes[i]
            if (spec.alias != null ||
                spec.where != null ||
                !spec.sort.isNullOrEmpty() ||
                spec.limit != null ||
                !spec.include.isNullOrEmpty() ||
                !isSimpleToken(spec.relation)
            ) {
                return null
            }
            i++
        }
    }
    val sorts = request.sort
    if (!sorts.isNullOrEmpty()) {
        var i = 0
        val size = sorts.size
        while (i < size) {
            val field = sorts[i].field
            if (!isSimpleToken(field) || field[0] == '-' || field[0] == '+') {
                return null
            }
            i++
        }
    }
    val select = request.select
    if (!select.isNullOrEmpty()) {
        var i = 0
        val size = select.size
        while (i < size) {
            if (!isSimpleToken(select[i])) {
                return null
            }
            i++
        }
    }
    val sb = StringBuilder(256)
    if (!request.cursor.isNullOrEmpty()) {
        appendQueryParam(sb, "cursor", request.cursor)
    }
    if (!includes.isNullOrEmpty()) {
        sb.append(if (sb.isEmpty()) '?' else '&')
        sb.append("include=")
        var i = 0
        val size = includes.size
        while (i < size) {
            if (i > 0) {
                sb.append("%2C")
            }
            appendPercentEncoded(sb, includes[i].relation)
            i++
        }
    }
    if (request.includeTotal == false) {
        appendRawParam(sb, "includeTotal", "false")
    }
    if (request.limit != null && request.limit != DEFAULT_QUERY_LIMIT) {
        sb.append(if (sb.isEmpty()) '?' else '&')
        sb.append("limit=")
        sb.append(request.limit)
    }
    if (request.offset != null && request.offset != 0) {
        sb.append(if (sb.isEmpty()) '?' else '&')
        sb.append("offset=")
        sb.append(request.offset)
    }
    if (!select.isNullOrEmpty()) {
        sb.append(if (sb.isEmpty()) '?' else '&')
        sb.append("select=")
        var i = 0
        val size = select.size
        while (i < size) {
            if (i > 0) {
                sb.append("%2C")
            }
            appendPercentEncoded(sb, select[i])
            i++
        }
    }
    if (!sorts.isNullOrEmpty()) {
        sb.append(if (sb.isEmpty()) '?' else '&')
        sb.append("sort=")
        var i = 0
        val size = sorts.size
        while (i < size) {
            if (i > 0) {
                sb.append("%2C")
            }
            val spec = sorts[i]
            if (spec.direction == SortDirection.DESC) {
                sb.append('-')
            }
            appendPercentEncoded(sb, spec.field)
            i++
        }
    }
    val where = request.where
    if (where != null) {
        val whereSb = StringBuilder(128)
        where.writeCanonicalJson(whereSb)
        sb.append(if (sb.isEmpty()) '?' else '&')
        sb.append("where=")
        appendPercentEncoded(sb, whereSb as CharSequence)
    }
    if (sb.isNotEmpty() && sb.length - 1 > MAX_GET_QUERY_LENGTH) {
        return null
    }
    return sb.toString()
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
    val whereJson = request.where?.let {
        val sb = StringBuilder(96)
        it.writeCanonicalJson(sb)
        sb.toString()
    }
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

internal fun appendQueryParam(sb: StringBuilder, key: String, value: String) {
    sb.append(if (sb.isEmpty()) '?' else '&')
    sb.append(key)
    sb.append('=')
    appendPercentEncoded(sb, value)
}

internal fun appendRawParam(sb: StringBuilder, key: String, value: String) {
    sb.append(if (sb.isEmpty()) '?' else '&')
    sb.append(key)
    sb.append('=')
    sb.append(value)
}

internal fun isSimpleToken(value: String): Boolean {
    val len = value.length
    if (len == 0 || value[0].isWhitespace() || value[len - 1].isWhitespace()) {
        return false
    }
    var i = 0
    while (i < len) {
        if (value[i] == ',') {
            return false
        }
        i++
    }
    return true
}

internal fun encodeSimpleIncludes(includes: List<IncludeSpec>?): String? {
    if (includes.isNullOrEmpty()) {
        return null
    }
    val sb = StringBuilder(includes.size * 12)
    var i = 0
    val size = includes.size
    while (i < size) {
        val spec = includes[i]
        if (spec.alias != null ||
            spec.where != null ||
            !spec.sort.isNullOrEmpty() ||
            spec.limit != null ||
            !spec.include.isNullOrEmpty() ||
            !isSimpleToken(spec.relation)
        ) {
            return UNREPRESENTABLE
        }
        if (i > 0) {
            sb.append(',')
        }
        sb.append(spec.relation)
        i++
    }
    return sb.toString()
}

private fun encodeSimpleSorts(sorts: List<SortSpec>?): String? {
    if (sorts.isNullOrEmpty()) {
        return null
    }
    val sb = StringBuilder(sorts.size * 12)
    var i = 0
    val size = sorts.size
    while (i < size) {
        val spec = sorts[i]
        if (!isSimpleToken(spec.field) || spec.field[0] == '-' || spec.field[0] == '+') {
            return UNREPRESENTABLE
        }
        if (i > 0) {
            sb.append(',')
        }
        if (spec.direction == SortDirection.DESC) {
            sb.append('-')
        }
        sb.append(spec.field)
        i++
    }
    return sb.toString()
}

internal fun encodeSimpleSelect(select: List<String>?): String? {
    if (select.isNullOrEmpty()) {
        return null
    }
    val sb = StringBuilder(select.size * 10)
    var i = 0
    val size = select.size
    while (i < size) {
        val field = select[i]
        if (!isSimpleToken(field)) {
            return UNREPRESENTABLE
        }
        if (i > 0) {
            sb.append(',')
        }
        sb.append(field)
        i++
    }
    return sb.toString()
}

internal fun canonicalJsonEncode(element: JsonElement): String {
    val sb = StringBuilder(64)
    appendCanonicalJson(sb, element)
    return sb.toString()
}

internal fun appendCanonicalJson(sb: StringBuilder, element: JsonElement) {
    when (element) {
        is JsonNull -> sb.append("null")
        is JsonPrimitive -> {
            if (element.isString) {
                appendJsonString(sb, element.content)
            } else {
                sb.append(element.content)
            }
        }
        is JsonArray -> {
            sb.append('[')
            var i = 0
            val size = element.size
            while (i < size) {
                if (i > 0) {
                    sb.append(',')
                }
                appendCanonicalJson(sb, element[i])
                i++
            }
            sb.append(']')
        }
        is JsonObject -> {
            val size = element.size
            if (size == 0) {
                sb.append("{}")
                return
            }
            if (size == 1) {
                val entry = element.entries.first()
                sb.append('{')
                appendJsonString(sb, entry.key)
                sb.append(':')
                appendCanonicalJson(sb, entry.value)
                sb.append('}')
                return
            }
            val keys = element.keys.toTypedArray()
            Arrays.sort(keys)
            sb.append('{')
            var i = 0
            while (i < size) {
                if (i > 0) {
                    sb.append(',')
                }
                val key = keys[i]
                appendJsonString(sb, key)
                sb.append(':')
                appendCanonicalJson(sb, element.getValue(key))
                i++
            }
            sb.append('}')
        }
    }
}

internal fun jsonObjectText(value: JsonObject): String {
    val sb = StringBuilder(value.size * 24 + 16)
    appendJsonElement(sb, value)
    return sb.toString()
}

internal fun appendJsonElement(sb: StringBuilder, element: JsonElement) {
    when (element) {
        is JsonNull -> sb.append("null")
        is JsonPrimitive -> appendJsonPrimitive(sb, element)
        is JsonArray -> {
            sb.append('[')
            for (i in element.indices) {
                if (i > 0) {
                    sb.append(',')
                }
                appendJsonElement(sb, element[i])
            }
            sb.append(']')
        }
        is JsonObject -> {
            sb.append('{')
            var first = true
            for ((key, value) in element) {
                if (!first) {
                    sb.append(',')
                }
                first = false
                appendJsonString(sb, key)
                sb.append(':')
                appendJsonElement(sb, value)
            }
            sb.append('}')
        }
    }
}

private fun appendJsonPrimitive(sb: StringBuilder, element: JsonPrimitive) {
    val content = element.content
    if (element.isString) {
        appendJsonString(sb, content)
        return
    }
    if (content == "NaN" || content == "Infinity" || content == "-Infinity") {
        throw TerraScaleError(
            kind = TerraScaleErrorKind.INVALID,
            code = "invalid_document",
            message = "Failed to encode the document: $content is not a JSON number.",
        )
    }
    sb.append(content)
}
