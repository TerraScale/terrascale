package tech.terrascale.sdk

import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonNull
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive

enum class ExpressionType(val wireValue: String) {
    TEXT("Text"),
    WHOLE("Whole"),
    REAL("Real"),
    BOOL("Bool"),
    DATE_TIME("DateTime"),
}

enum class DateUnit(val wireValue: String) {
    SECOND("second"),
    MINUTE("minute"),
    HOUR("hour"),
    DAY("day"),
    WEEK("week"),
    MONTH("month"),
    YEAR("year"),
}

class ExpressionNode internal constructor(private val json: JsonObject) {
    fun toJsonObject(): JsonObject = json

    override fun equals(other: Any?): Boolean = other is ExpressionNode && other.json == json

    override fun hashCode(): Int = json.hashCode()

    override fun toString(): String = json.toString()
}

object Expression {
    fun field(path: String): ExpressionNode =
        ExpressionNode(JsonObject(mapOf("field" to JsonPrimitive(path))))

    fun value(value: JsonElement, type: ExpressionType? = null): ExpressionNode {
        val entries = LinkedHashMap<String, JsonElement>()
        entries["value"] = value
        if (type != null) {
            entries["type"] = JsonPrimitive(type.wireValue)
        }
        return ExpressionNode(JsonObject(entries))
    }

    fun value(value: String?, type: ExpressionType? = null): ExpressionNode =
        value(value?.let(::JsonPrimitive) ?: JsonNull, type)

    fun value(value: Number): ExpressionNode = value(JsonPrimitive(value))

    fun value(value: Boolean): ExpressionNode = value(JsonPrimitive(value))

    fun dateTime(iso: String): ExpressionNode = value(JsonPrimitive(iso), ExpressionType.DATE_TIME)

    fun list(values: List<JsonElement>): ExpressionNode = value(JsonArray(values))

    @JvmName("listOfStrings")
    fun list(values: List<String>): ExpressionNode = list(values.map(::JsonPrimitive))

    fun condition(filter: FilterNode): ExpressionNode = ExpressionNode(filter.toJsonObject())

    fun call(op: String, args: List<ExpressionNode>): ExpressionNode =
        ExpressionNode(
            JsonObject(
                mapOf(
                    "op" to JsonPrimitive(op),
                    "args" to JsonArray(args.map { it.toJsonObject() }),
                ),
            ),
        )

    fun call(op: String, vararg args: ExpressionNode): ExpressionNode = call(op, args.toList())

    fun add(vararg args: ExpressionNode): ExpressionNode = call("Add", args.toList())

    fun sub(left: ExpressionNode, right: ExpressionNode): ExpressionNode = call("Sub", left, right)

    fun mul(vararg args: ExpressionNode): ExpressionNode = call("Mul", args.toList())

    fun div(left: ExpressionNode, right: ExpressionNode): ExpressionNode = call("Div", left, right)

    fun intDiv(left: ExpressionNode, right: ExpressionNode): ExpressionNode = call("IntDiv", left, right)

    fun mod(left: ExpressionNode, right: ExpressionNode): ExpressionNode = call("Mod", left, right)

    fun neg(arg: ExpressionNode): ExpressionNode = call("Neg", arg)

    fun abs(arg: ExpressionNode): ExpressionNode = call("Abs", arg)

    fun round(arg: ExpressionNode, digits: Int? = null): ExpressionNode =
        if (digits == null) call("Round", arg) else call("Round", arg, value(digits))

    fun floor(arg: ExpressionNode): ExpressionNode = call("Floor", arg)

    fun ceil(arg: ExpressionNode): ExpressionNode = call("Ceil", arg)

    fun least(vararg args: ExpressionNode): ExpressionNode = call("Least", args.toList())

    fun greatest(vararg args: ExpressionNode): ExpressionNode = call("Greatest", args.toList())

    fun ifElse(condition: ExpressionNode, then: ExpressionNode, otherwise: ExpressionNode): ExpressionNode =
        call("If", condition, then, otherwise)

    fun ifElse(condition: FilterNode, then: ExpressionNode, otherwise: ExpressionNode): ExpressionNode =
        ifElse(Expression.condition(condition), then, otherwise)

    fun coalesce(vararg args: ExpressionNode): ExpressionNode = call("Coalesce", args.toList())

    fun concat(vararg args: ExpressionNode): ExpressionNode = call("Concat", args.toList())

    fun length(arg: ExpressionNode): ExpressionNode = call("Length", arg)

    fun substring(text: ExpressionNode, start: ExpressionNode, length: ExpressionNode? = null): ExpressionNode =
        if (length == null) call("Substring", text, start) else call("Substring", text, start, length)

    fun substring(text: ExpressionNode, start: Int, length: Int? = null): ExpressionNode =
        substring(text, value(start), length?.let { value(it) })

    fun trim(arg: ExpressionNode): ExpressionNode = call("Trim", arg)

    fun year(dateTime: ExpressionNode, zone: String? = null): ExpressionNode = part("Year", dateTime, zone)

    fun month(dateTime: ExpressionNode, zone: String? = null): ExpressionNode = part("Month", dateTime, zone)

    fun day(dateTime: ExpressionNode, zone: String? = null): ExpressionNode = part("Day", dateTime, zone)

    fun hour(dateTime: ExpressionNode, zone: String? = null): ExpressionNode = part("Hour", dateTime, zone)

    fun minute(dateTime: ExpressionNode, zone: String? = null): ExpressionNode = part("Minute", dateTime, zone)

    fun weekday(dateTime: ExpressionNode, zone: String? = null): ExpressionNode = part("Weekday", dateTime, zone)

    fun dateTrunc(dateTime: ExpressionNode, unit: DateUnit, zone: String? = null): ExpressionNode =
        if (zone == null) {
            call("DateTrunc", dateTime, value(unit.wireValue))
        } else {
            call("DateTrunc", dateTime, value(unit.wireValue), value(zone))
        }

    fun dateAdd(dateTime: ExpressionNode, amount: ExpressionNode, unit: DateUnit): ExpressionNode =
        call("DateAdd", dateTime, amount, value(unit.wireValue))

    fun dateAdd(dateTime: ExpressionNode, amount: Long, unit: DateUnit): ExpressionNode =
        dateAdd(dateTime, value(amount), unit)

    fun dateDiff(from: ExpressionNode, to: ExpressionNode, unit: DateUnit): ExpressionNode =
        call("DateDiff", from, to, value(unit.wireValue))

    fun now(): ExpressionNode = call("Now", emptyList())

    fun size(arg: ExpressionNode): ExpressionNode = call("Size", arg)

    fun typeOf(arg: ExpressionNode): ExpressionNode = call("TypeOf", arg)

    private fun part(op: String, dateTime: ExpressionNode, zone: String?): ExpressionNode =
        if (zone == null) call(op, dateTime) else call(op, dateTime, value(zone))
}

data class ComputedField(
    val alias: String,
    val expr: ExpressionNode,
) {
    fun toJsonObject(): JsonObject = JsonObject(
        mapOf(
            "as" to JsonPrimitive(alias),
            "expr" to expr.toJsonObject(),
        ),
    )
}

data class ExpressionSort(
    val expr: ExpressionNode,
    val direction: SortDirection = SortDirection.ASC,
) {
    fun toJsonObject(): JsonObject = JsonObject(
        mapOf(
            "expr" to expr.toJsonObject(),
            "direction" to JsonPrimitive(direction.wireValue),
        ),
    )
}

sealed interface QuerySort {
    fun toJsonObject(): JsonObject

    data class ByField(val spec: SortSpec) : QuerySort {
        override fun toJsonObject(): JsonObject = spec.toJsonObject()
    }

    data class ByExpression(val sort: ExpressionSort) : QuerySort {
        override fun toJsonObject(): JsonObject = sort.toJsonObject()
    }
}
