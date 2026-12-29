package tech.terrascale.sdk

import kotlinx.serialization.KSerializer
import kotlinx.serialization.Serializable
import kotlinx.serialization.descriptors.PrimitiveKind
import kotlinx.serialization.descriptors.PrimitiveSerialDescriptor
import kotlinx.serialization.descriptors.SerialDescriptor
import kotlinx.serialization.encoding.Decoder
import kotlinx.serialization.encoding.Encoder
import kotlinx.serialization.json.JsonDecoder
import kotlinx.serialization.json.JsonEncoder
import kotlinx.serialization.json.JsonNull
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive

enum class AggregateFunction(val wireValue: String) {
    COUNT("Count"),
    SUM("Sum"),
    AVG("Avg"),
    MIN("Min"),
    MAX("Max"),
}

enum class AggregateNumbers(val wireValue: String) {
    JSON("Json"),
    TEXT("Text"),
}

data class AggregateMetric(
    val alias: String,
    val function: AggregateFunction,
    val field: String? = null,
)

data class AggregateOptions(
    val where: FilterNode? = null,
    val groupBy: List<String>? = null,
    val metrics: List<AggregateMetric>? = null,
    val explain: Boolean = false,
    val numbers: AggregateNumbers? = null,
    val request: RequestOptions? = null,
)

@Serializable
data class QueryPlan(
    val access: String,
    val index: String? = null,
    val covering: Boolean = false,
    val sorted: Boolean = false,
    val warning: String? = null,
    val summary: String = "",
)

@Serializable
data class AggregateResponse(
    val rows: List<JsonObject>,
    @Serializable(with = AnswerNumbersSerializer::class)
    val numbers: AggregateNumbers? = null,
    val plan: QueryPlan? = null,
)

internal object AnswerNumbersSerializer : KSerializer<AggregateNumbers?> {
    override val descriptor: SerialDescriptor =
        PrimitiveSerialDescriptor("tech.terrascale.sdk.AggregateNumbers", PrimitiveKind.STRING)

    override fun deserialize(decoder: Decoder): AggregateNumbers? {
        val element = (decoder as? JsonDecoder)?.decodeJsonElement() as? JsonPrimitive ?: return null
        if (!element.isString) {
            return null
        }
        return AggregateNumbers.entries.firstOrNull { it.wireValue == element.content }
    }

    override fun serialize(encoder: Encoder, value: AggregateNumbers?) {
        val json = encoder as? JsonEncoder
        if (json != null) {
            json.encodeJsonElement(value?.let { JsonPrimitive(it.wireValue) } ?: JsonNull)
        } else {
            encoder.encodeString((value ?: AggregateNumbers.JSON).wireValue)
        }
    }
}

private const val AGGREGATE_NUMBERS_IGNORED =
    "The server ignored numbers: Text, so whole results could be rounded. Every server must run a version that supports it."
private const val AGGREGATE_EXPLAIN_IGNORED = "The server ignored explain: true. Every server must run a version that supports it."

internal fun checkAggregateAnswer(options: AggregateOptions?, answer: AggregateResponse): AggregateResponse {
    if (options?.numbers == AggregateNumbers.TEXT && answer.numbers != AggregateNumbers.TEXT) {
        throw aggregateOptionIgnored(AGGREGATE_NUMBERS_IGNORED)
    }
    if (options?.explain == true && answer.plan == null) {
        throw aggregateOptionIgnored(AGGREGATE_EXPLAIN_IGNORED)
    }
    return answer
}

private fun aggregateOptionIgnored(message: String): TerraScaleError = TerraScaleError(
    kind = TerraScaleErrorKind.PARSE,
    code = "aggregate_option_ignored",
    message = message,
)

internal fun buildAggregateBodyText(options: AggregateOptions?): String {
    if (options == null) {
        return "{}"
    }
    val sb = StringBuilder(96)
    sb.append('{')
    var first = true
    if (options.where != null) {
        first = false
        sb.append("\"where\":")
        options.where.writeCanonicalJson(sb)
    }
    if (options.groupBy != null) {
        if (!first) {
            sb.append(',')
        }
        first = false
        sb.append("\"groupBy\":[")
        var i = 0
        val size = options.groupBy.size
        while (i < size) {
            if (i > 0) {
                sb.append(',')
            }
            appendJsonString(sb, options.groupBy[i])
            i++
        }
        sb.append(']')
    }
    if (options.metrics != null) {
        if (!first) {
            sb.append(',')
        }
        first = false
        sb.append("\"metrics\":[")
        var i = 0
        val size = options.metrics.size
        while (i < size) {
            if (i > 0) {
                sb.append(',')
            }
            val metric = options.metrics[i]
            sb.append("{\"as\":")
            appendJsonString(sb, metric.alias)
            sb.append(",\"function\":\"")
            sb.append(metric.function.wireValue)
            sb.append('"')
            if (metric.field != null) {
                sb.append(",\"field\":")
                appendJsonString(sb, metric.field)
            }
            sb.append('}')
            i++
        }
        sb.append(']')
    }
    if (options.explain) {
        if (!first) {
            sb.append(',')
        }
        first = false
        sb.append("\"explain\":true")
    }
    if (options.numbers != null) {
        if (!first) {
            sb.append(',')
        }
        sb.append("\"numbers\":\"")
        sb.append(options.numbers.wireValue)
        sb.append('"')
    }
    sb.append('}')
    return sb.toString()
}

internal fun buildAggregateBody(options: AggregateOptions?): JsonObject {
    val entries = LinkedHashMap<String, JsonElement>()
    if (options == null) {
        return JsonObject(entries)
    }
    if (options.where != null) {
        entries["where"] = options.where.toJsonObject()
    }
    if (options.groupBy != null) {
        entries["groupBy"] = JsonArray(options.groupBy.map(::JsonPrimitive))
    }
    if (options.metrics != null) {
        entries["metrics"] = JsonArray(options.metrics.map(::metricJson))
    }
    if (options.explain) {
        entries["explain"] = JsonPrimitive(true)
    }
    if (options.numbers != null) {
        entries["numbers"] = JsonPrimitive(options.numbers.wireValue)
    }
    return JsonObject(entries)
}

private fun metricJson(metric: AggregateMetric): JsonObject {
    val entries = LinkedHashMap<String, JsonElement>()
    entries["as"] = JsonPrimitive(metric.alias)
    entries["function"] = JsonPrimitive(metric.function.wireValue)
    if (metric.field != null) {
        entries["field"] = JsonPrimitive(metric.field)
    }
    return JsonObject(entries)
}
