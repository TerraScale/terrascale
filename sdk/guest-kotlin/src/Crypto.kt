package terrascale

import kotlinx.serialization.*
import kotlinx.serialization.json.*

@Serializable
data class CryptoSignXmlResult(
    val certificateNotAfter: String
)

fun cryptoSignXml(certificate: String, referenceId: String, algorithm: String, body: ByteArray = byteArrayOf()): Binary<CryptoSignXmlResult> {
    val reply = call("ts_crypto", "signXml", buildJsonObject {
        put("certificate", wire.encodeToJsonElement(certificate))
        put("referenceId", wire.encodeToJsonElement(referenceId))
        put("algorithm", wire.encodeToJsonElement(algorithm))
    }, body)
    return Binary(wire.decodeFromJsonElement<CryptoSignXmlResult>(reply.meta), reply.body)
}

fun cryptoSign(key: String, algorithm: String, body: ByteArray = byteArrayOf()): Binary<JsonObject> {
    val reply = call("ts_crypto", "sign", buildJsonObject {
        put("key", wire.encodeToJsonElement(key))
        put("algorithm", wire.encodeToJsonElement(algorithm))
    }, body)
    return Binary(wire.decodeFromJsonElement<JsonObject>(reply.meta), reply.body)
}

@Serializable
data class CryptoVerifyResult(
    val valid: Boolean
)

fun cryptoVerify(key: String, algorithm: String, signature: String, body: ByteArray = byteArrayOf()): CryptoVerifyResult {
    val reply = call("ts_crypto", "verify", buildJsonObject {
        put("key", wire.encodeToJsonElement(key))
        put("algorithm", wire.encodeToJsonElement(algorithm))
        put("signature", wire.encodeToJsonElement(signature))
    }, body)
    return wire.decodeFromJsonElement(reply.meta)
}

@Serializable
data class CryptoCertificateResult(
    val subject: String,
    val issuer: String,
    val serialNumber: String,
    val notBefore: String,
    val notAfter: String
)

fun cryptoCertificate(certificate: String): CryptoCertificateResult {
    val reply = call("ts_crypto", "certificate", buildJsonObject {
        put("certificate", wire.encodeToJsonElement(certificate))
    })
    return wire.decodeFromJsonElement(reply.meta)
}

fun cryptoHash(algorithm: String, body: ByteArray = byteArrayOf()): Binary<JsonObject> {
    val reply = call("ts_crypto", "hash", buildJsonObject {
        put("algorithm", wire.encodeToJsonElement(algorithm))
    }, body)
    return Binary(wire.decodeFromJsonElement<JsonObject>(reply.meta), reply.body)
}

fun cryptoHmac(secret: String, algorithm: String, body: ByteArray = byteArrayOf()): Binary<JsonObject> {
    val reply = call("ts_crypto", "hmac", buildJsonObject {
        put("secret", wire.encodeToJsonElement(secret))
        put("algorithm", wire.encodeToJsonElement(algorithm))
    }, body)
    return Binary(wire.decodeFromJsonElement<JsonObject>(reply.meta), reply.body)
}

fun cryptoRandom(bytes: Int): Binary<JsonObject> {
    val reply = call("ts_crypto", "random", buildJsonObject {
        put("bytes", wire.encodeToJsonElement(bytes))
    })
    return Binary(wire.decodeFromJsonElement<JsonObject>(reply.meta), reply.body)
}
