package terrascale

import kotlinx.serialization.*
import kotlinx.serialization.json.*

@Serializable
data class AuthSessionResultUser(
    val id: String,
    val email: String? = null
)

@Serializable
data class AuthSessionResultTenant(
    val id: String,
    val externalId: String,
    val slug: String? = null
)

@Serializable
data class AuthSessionResult(
    val user: AuthSessionResultUser? = null,
    val tenant: AuthSessionResultTenant? = null
)

fun authSession(): AuthSessionResult {
    val reply = call("ts_auth", "session", buildJsonObject {

    })
    return wire.decodeFromJsonElement(reply.meta)
}

@Serializable
data class AuthFeatureResult(
    val enabled: Boolean
)

fun authFeature(key: String): AuthFeatureResult {
    val reply = call("ts_auth", "feature", buildJsonObject {
        put("key", wire.encodeToJsonElement(key))
    })
    return wire.decodeFromJsonElement(reply.meta)
}
