package terrascale

import kotlinx.serialization.*
import kotlinx.serialization.json.*

@Serializable
data class SecretsGetResult(
    val value: String
)

fun secretsGet(name: String): SecretsGetResult {
    val reply = call("ts_secrets", "get", buildJsonObject {
        put("name", wire.encodeToJsonElement(name))
    })
    return wire.decodeFromJsonElement(reply.meta)
}
