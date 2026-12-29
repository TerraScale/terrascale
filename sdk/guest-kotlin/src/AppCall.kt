package terrascale

import kotlinx.serialization.*
import kotlinx.serialization.json.*

@Serializable
data class AppCallCallResult(
    val result: JsonElement
)

fun appCallCall(app: String, export: String, payload: JsonElement? = null, body: ByteArray = byteArrayOf()): Binary<AppCallCallResult> {
    val reply = call("ts_app_call", "call", buildJsonObject {
        put("app", wire.encodeToJsonElement(app))
        put("export", wire.encodeToJsonElement(export))
        payload?.let { put("payload", wire.encodeToJsonElement(it)) }
    }, body)
    return Binary(wire.decodeFromJsonElement<AppCallCallResult>(reply.meta), reply.body)
}

@Serializable
data class AppCallRegistryResultAppsItem(
    val app: String,
    val mount: String,
    val version: String,
    val menu: List<JsonObject>,
    val permissions: List<JsonObject>,
    val tools: List<JsonObject>,
    val untrusted: Boolean
)

@Serializable
data class AppCallRegistryResult(
    val apps: List<AppCallRegistryResultAppsItem>,
    val untrusted: Boolean,
    val permissionsNote: String,
    val trustNote: String
)

fun appCallRegistry(): AppCallRegistryResult {
    val reply = call("ts_app_call", "registry", buildJsonObject {

    })
    return wire.decodeFromJsonElement(reply.meta)
}
