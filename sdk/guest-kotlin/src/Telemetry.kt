package terrascale

import kotlinx.serialization.*
import kotlinx.serialization.json.*

@Serializable
data class TelemetryCaptureErrorResult(
    val id: String
)

fun telemetryCaptureError(message: String, type: String, level: String? = null, stack: String? = null, fingerprint: List<String>? = null, tags: JsonObject? = null, extra: JsonObject? = null): TelemetryCaptureErrorResult {
    val reply = call("ts_telemetry", "captureError", buildJsonObject {
        put("message", wire.encodeToJsonElement(message))
        put("type", wire.encodeToJsonElement(type))
        level?.let { put("level", wire.encodeToJsonElement(it)) }
        stack?.let { put("stack", wire.encodeToJsonElement(it)) }
        fingerprint?.let { put("fingerprint", wire.encodeToJsonElement(it)) }
        tags?.let { put("tags", wire.encodeToJsonElement(it)) }
        extra?.let { put("extra", wire.encodeToJsonElement(it)) }
    })
    return wire.decodeFromJsonElement(reply.meta)
}

fun telemetryEvent(name: String, properties: JsonObject? = null): JsonObject {
    val reply = call("ts_telemetry", "event", buildJsonObject {
        put("name", wire.encodeToJsonElement(name))
        properties?.let { put("properties", wire.encodeToJsonElement(it)) }
    })
    return wire.decodeFromJsonElement(reply.meta)
}

fun telemetryMetric(name: String, kind: String, value: Double, tags: JsonObject? = null): JsonObject {
    val reply = call("ts_telemetry", "metric", buildJsonObject {
        put("name", wire.encodeToJsonElement(name))
        put("kind", wire.encodeToJsonElement(kind))
        put("value", wire.encodeToJsonElement(value))
        tags?.let { put("tags", wire.encodeToJsonElement(it)) }
    })
    return wire.decodeFromJsonElement(reply.meta)
}

@Serializable
data class TelemetrySpanResult(
    val accepted: Boolean
)

fun telemetrySpan(name: String, startAgoUs: Int, durationUs: Int, parent: String? = null, attributes: JsonObject? = null): TelemetrySpanResult {
    val reply = call("ts_telemetry", "span", buildJsonObject {
        put("name", wire.encodeToJsonElement(name))
        put("startAgoUs", wire.encodeToJsonElement(startAgoUs))
        put("durationUs", wire.encodeToJsonElement(durationUs))
        parent?.let { put("parent", wire.encodeToJsonElement(it)) }
        attributes?.let { put("attributes", wire.encodeToJsonElement(it)) }
    })
    return wire.decodeFromJsonElement(reply.meta)
}
