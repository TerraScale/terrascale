package terrascale

import kotlinx.serialization.*
import kotlinx.serialization.json.*

@Serializable
data class RealtimePublishResult(
    val delivered: String
)

fun realtimePublish(room: String, event: String, data: JsonElement? = null, body: ByteArray = byteArrayOf()): RealtimePublishResult {
    val reply = call("ts_realtime", "publish", buildJsonObject {
        put("room", wire.encodeToJsonElement(room))
        put("event", wire.encodeToJsonElement(event))
        data?.let { put("data", wire.encodeToJsonElement(it)) }
    }, body)
    return wire.decodeFromJsonElement(reply.meta)
}

@Serializable
data class RealtimePurgeCacheResult(
    val delivered: String,
    val purged: Int
)

fun realtimePurgeCache(tags: List<String>? = null, paths: List<String>? = null): RealtimePurgeCacheResult {
    val reply = call("ts_realtime", "purgeCache", buildJsonObject {
        tags?.let { put("tags", wire.encodeToJsonElement(it)) }
        paths?.let { put("paths", wire.encodeToJsonElement(it)) }
    })
    return wire.decodeFromJsonElement(reply.meta)
}
