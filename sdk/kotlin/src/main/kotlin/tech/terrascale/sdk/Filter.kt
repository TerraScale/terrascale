package tech.terrascale.sdk

import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonNull
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive

enum class FilterOperator(val wireValue: String) {
    EQ("Eq"),
    NEQ("Neq"),
    GT("Gt"),
    GTE("Gte"),
    LT("Lt"),
    LTE("Lte"),
    IN("In"),
    NOT_IN("NotIn"),
    CONTAINS("Contains"),
    I_CONTAINS("IContains"),
    STARTS_WITH("StartsWith"),
    ENDS_WITH("EndsWith"),
    ARRAY_CONTAINS("ArrayContains"),
    IS_NULL("IsNull"),
    EXISTS("Exists"),
    AND("And"),
    OR("Or"),
    NOT("Not"),
    RELATION("Relation"),
}

data class FilterNode(
    val op: FilterOperator,
    val field: String? = null,
    val value: JsonElement? = null,
    val children: List<FilterNode>? = null,
    val relationName: String? = null,
    val relationFilter: FilterNode? = null,
    val fields: List<String>? = null,
    val args: List<ExpressionNode>? = null,
) {
    fun toJsonObject(): JsonObject {
        val entries = LinkedHashMap<String, JsonElement>(8)
        entries["op"] = JsonPrimitive(op.wireValue)
        if (field != null) {
            entries["field"] = JsonPrimitive(field)
        }
        if (fields != null) {
            entries["fields"] = JsonArray(fields.map(::JsonPrimitive))
        }
        if (value != null) {
            entries["value"] = value
        }
        if (children != null) {
            val arr = ArrayList<JsonElement>(children.size)
            for (i in 0 until children.size) {
                arr.add(children[i].toJsonObject())
            }
            entries["children"] = JsonArray(arr)
        }
        if (relationName != null) {
            entries["relationName"] = JsonPrimitive(relationName)
        }
        if (relationFilter != null) {
            entries["relationFilter"] = relationFilter.toJsonObject()
        }
        if (args != null) {
            val arr = ArrayList<JsonElement>(args.size)
            for (i in 0 until args.size) {
                arr.add(args[i].toJsonObject())
            }
            entries["args"] = JsonArray(arr)
        }
        return JsonObject(entries)
    }

    internal fun writeCanonicalJson(sb: StringBuilder) {
        sb.append('{')
        var first = true
        if (args != null) {
            first = false
            sb.append("\"args\":[")
            var i = 0
            val size = args.size
            while (i < size) {
                if (i > 0) {
                    sb.append(',')
                }
                appendCanonicalJson(sb, args[i].toJsonObject())
                i++
            }
            sb.append(']')
        }
        if (children != null) {
            if (!first) {
                sb.append(',')
            }
            first = false
            sb.append("\"children\":[")
            var i = 0
            val size = children.size
            while (i < size) {
                if (i > 0) {
                    sb.append(',')
                }
                children[i].writeCanonicalJson(sb)
                i++
            }
            sb.append(']')
        }
        if (field != null) {
            if (!first) {
                sb.append(',')
            }
            first = false
            sb.append("\"field\":")
            appendJsonString(sb, field)
        }
        if (fields != null) {
            if (!first) {
                sb.append(',')
            }
            first = false
            sb.append("\"fields\":[")
            var i = 0
            val size = fields.size
            while (i < size) {
                if (i > 0) {
                    sb.append(',')
                }
                appendJsonString(sb, fields[i])
                i++
            }
            sb.append(']')
        }
        if (!first) {
            sb.append(',')
        }
        sb.append("\"op\":\"")
        sb.append(op.wireValue)
        sb.append('"')
        if (relationFilter != null) {
            sb.append(",\"relationFilter\":")
            relationFilter.writeCanonicalJson(sb)
        }
        if (relationName != null) {
            sb.append(",\"relationName\":")
            appendJsonString(sb, relationName)
        }
        if (value != null) {
            sb.append(",\"value\":")
            appendCanonicalJson(sb, value)
        }
        sb.append('}')
    }
}

object Filter {
    fun eq(field: String, value: JsonElement): FilterNode =
        FilterNode(op = FilterOperator.EQ, field = field, value = value)

    fun eq(field: String, value: String?): FilterNode =
        eq(field, value?.let(::JsonPrimitive) ?: JsonNull)

    fun eq(field: String, value: Number): FilterNode =
        eq(field, JsonPrimitive(value))

    fun eq(field: String, value: Boolean): FilterNode =
        eq(field, JsonPrimitive(value))

    fun neq(field: String, value: JsonElement): FilterNode =
        FilterNode(op = FilterOperator.NEQ, field = field, value = value)

    fun neq(field: String, value: String?): FilterNode =
        neq(field, value?.let(::JsonPrimitive) ?: JsonNull)

    fun neq(field: String, value: Number): FilterNode =
        neq(field, JsonPrimitive(value))

    fun neq(field: String, value: Boolean): FilterNode =
        neq(field, JsonPrimitive(value))

    fun gt(field: String, value: JsonElement): FilterNode =
        FilterNode(op = FilterOperator.GT, field = field, value = value)

    fun gt(field: String, value: String): FilterNode = gt(field, JsonPrimitive(value))

    fun gt(field: String, value: Number): FilterNode = gt(field, JsonPrimitive(value))

    fun gte(field: String, value: JsonElement): FilterNode =
        FilterNode(op = FilterOperator.GTE, field = field, value = value)

    fun gte(field: String, value: String): FilterNode = gte(field, JsonPrimitive(value))

    fun gte(field: String, value: Number): FilterNode = gte(field, JsonPrimitive(value))

    fun lt(field: String, value: JsonElement): FilterNode =
        FilterNode(op = FilterOperator.LT, field = field, value = value)

    fun lt(field: String, value: String): FilterNode = lt(field, JsonPrimitive(value))

    fun lt(field: String, value: Number): FilterNode = lt(field, JsonPrimitive(value))

    fun lte(field: String, value: JsonElement): FilterNode =
        FilterNode(op = FilterOperator.LTE, field = field, value = value)

    fun lte(field: String, value: String): FilterNode = lte(field, JsonPrimitive(value))

    fun lte(field: String, value: Number): FilterNode = lte(field, JsonPrimitive(value))

    fun inList(field: String, values: List<JsonElement>): FilterNode =
        FilterNode(op = FilterOperator.IN, field = field, value = JsonArray(values))

    @JvmName("inStrings")
    fun inList(field: String, values: List<String>): FilterNode =
        inList(field, values.map(::JsonPrimitive))

    fun notIn(field: String, values: List<JsonElement>): FilterNode =
        FilterNode(op = FilterOperator.NOT_IN, field = field, value = JsonArray(values))

    fun inGroups(fields: List<String>, groups: List<List<JsonElement>>): FilterNode =
        groupsNode(FilterOperator.IN, fields, groups)

    fun notInGroups(fields: List<String>, groups: List<List<JsonElement>>): FilterNode =
        groupsNode(FilterOperator.NOT_IN, fields, groups)

    private fun groupsNode(op: FilterOperator, fields: List<String>, groups: List<List<JsonElement>>): FilterNode {
        require(fields.isNotEmpty()) { "At least one field is required." }
        require(groups.all { it.size == fields.size }) { "Each group needs one value per field." }
        return FilterNode(op = op, value = JsonArray(groups.map(::JsonArray)), fields = fields.toList())
    }

    @JvmName("notInStrings")
    fun notIn(field: String, values: List<String>): FilterNode =
        notIn(field, values.map(::JsonPrimitive))

    fun contains(field: String, value: String): FilterNode =
        FilterNode(op = FilterOperator.CONTAINS, field = field, value = JsonPrimitive(value))

    fun iContains(field: String, value: String): FilterNode =
        FilterNode(op = FilterOperator.I_CONTAINS, field = field, value = JsonPrimitive(value))

    fun startsWith(field: String, value: String): FilterNode =
        FilterNode(op = FilterOperator.STARTS_WITH, field = field, value = JsonPrimitive(value))

    fun endsWith(field: String, value: String): FilterNode =
        FilterNode(op = FilterOperator.ENDS_WITH, field = field, value = JsonPrimitive(value))

    fun arrayContains(field: String, value: JsonElement): FilterNode =
        FilterNode(op = FilterOperator.ARRAY_CONTAINS, field = field, value = value)

    fun arrayContains(field: String, value: String): FilterNode =
        arrayContains(field, JsonPrimitive(value))

    fun isNull(field: String): FilterNode =
        FilterNode(op = FilterOperator.IS_NULL, field = field)

    fun isNotNull(field: String): FilterNode =
        FilterNode(op = FilterOperator.IS_NULL, field = field, value = JsonPrimitive(false))

    fun exists(field: String, present: Boolean = true): FilterNode =
        FilterNode(op = FilterOperator.EXISTS, field = field, value = JsonPrimitive(present))

    fun and(vararg nodes: FilterNode): FilterNode =
        FilterNode(op = FilterOperator.AND, children = nodes.toList())

    fun and(nodes: List<FilterNode>): FilterNode =
        FilterNode(op = FilterOperator.AND, children = nodes.toList())

    fun or(vararg nodes: FilterNode): FilterNode =
        FilterNode(op = FilterOperator.OR, children = nodes.toList())

    fun or(nodes: List<FilterNode>): FilterNode =
        FilterNode(op = FilterOperator.OR, children = nodes.toList())

    fun not(node: FilterNode): FilterNode =
        FilterNode(op = FilterOperator.NOT, children = listOf(node))

    fun relation(name: String, where: FilterNode? = null): FilterNode =
        FilterNode(op = FilterOperator.RELATION, relationName = name, relationFilter = where)

    fun expression(op: FilterOperator, args: List<ExpressionNode>): FilterNode =
        FilterNode(op = op, args = args.toList())

    fun expression(op: FilterOperator, vararg args: ExpressionNode): FilterNode =
        expression(op, args.toList())

    fun compare(op: FilterOperator, left: ExpressionNode, right: ExpressionNode): FilterNode =
        expression(op, left, right)

    fun compareFields(op: FilterOperator, left: String, right: String): FilterNode =
        compare(op, Expression.field(left), Expression.field(right))

    fun between(field: String, low: JsonElement, high: JsonElement): FilterNode =
        between(Expression.field(field), Expression.value(low), Expression.value(high))

    fun between(field: String, low: Number, high: Number): FilterNode =
        between(field, JsonPrimitive(low), JsonPrimitive(high))

    fun between(field: String, low: String, high: String): FilterNode =
        between(field, JsonPrimitive(low), JsonPrimitive(high))

    fun between(subject: ExpressionNode, low: ExpressionNode, high: ExpressionNode): FilterNode =
        expression(FilterOperator.AND, Expression.call("Between", subject, low, high))

    fun isEmpty(field: String): FilterNode = isEmpty(Expression.field(field))

    fun isEmpty(subject: ExpressionNode): FilterNode =
        expression(FilterOperator.AND, Expression.call("IsEmpty", subject))

    fun isJsonNull(field: String): FilterNode = typeIs(field, "null")

    fun isMissing(field: String): FilterNode = typeIs(field, "missing")

    private fun typeIs(field: String, type: String): FilterNode =
        compare(FilterOperator.EQ, Expression.typeOf(Expression.field(field)), Expression.value(type))
}

internal fun combineFilters(op: FilterOperator, left: FilterNode?, right: FilterNode): FilterNode {
    if (left == null) {
        return right
    }
    if (left.op == op && left.children != null) {
        val merged = ArrayList<FilterNode>(left.children.size + 1)
        merged.addAll(left.children)
        merged.add(right)
        return FilterNode(op = op, children = merged)
    }
    return FilterNode(op = op, children = listOf(left, right))
}
