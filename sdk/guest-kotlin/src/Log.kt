package terrascale

import kotlinx.serialization.*
import kotlinx.serialization.json.*

@Serializable
data class LogWriteResult(
    val accepted: Boolean,
    val truncated: Boolean
)

fun logWrite(level: String, message: String, fields: JsonObject? = null): LogWriteResult {
    val reply = call("ts_log", "write", buildJsonObject {
        put("level", wire.encodeToJsonElement(level))
        put("message", wire.encodeToJsonElement(message))
        fields?.let { put("fields", wire.encodeToJsonElement(it)) }
    })
    return wire.decodeFromJsonElement(reply.meta)
}
