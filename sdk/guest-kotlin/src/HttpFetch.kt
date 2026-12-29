package terrascale

import kotlinx.serialization.*
import kotlinx.serialization.json.*

@Serializable
data class HttpFetchFetchResult(
    val status: Int,
    val headers: List<List<String>>
)

fun httpFetchFetch(url: String, method: String? = null, headers: List<List<String>>? = null, timeoutMs: Int? = null, clientCertificate: String? = null, secretHeaders: List<List<String>>? = null, body: ByteArray = byteArrayOf()): Binary<HttpFetchFetchResult> {
    val reply = call("ts_http_fetch", "fetch", buildJsonObject {
        put("url", wire.encodeToJsonElement(url))
        method?.let { put("method", wire.encodeToJsonElement(it)) }
        headers?.let { put("headers", wire.encodeToJsonElement(it)) }
        timeoutMs?.let { put("timeoutMs", wire.encodeToJsonElement(it)) }
        clientCertificate?.let { put("clientCertificate", wire.encodeToJsonElement(it)) }
        secretHeaders?.let { put("secretHeaders", wire.encodeToJsonElement(it)) }
    }, body)
    return Binary(wire.decodeFromJsonElement<HttpFetchFetchResult>(reply.meta), reply.body)
}
