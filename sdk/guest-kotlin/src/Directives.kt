package terrascale

import kotlinx.serialization.json.*
import kotlin.time.TimeSource

fun Response.cachePublic(seconds: Int, tags: List<String> = emptyList()): Response {
    require(seconds >= 0)
    val extra = mutableListOf(listOf("Cache-Control", "public, s-maxage=$seconds"))
    if (tags.isNotEmpty()) extra.add(listOf("X-TS-Cache-Tags", tags.joinToString(",")))
    return copy(headers = headers + extra)
}

fun live(room: String, render: String = "render", state: JsonObject? = null, html: String? = null) =
    Response(byteArrayOf(), directive = buildJsonObject {
        put("kind", "live")
        put("room", room)
        put("render", render)
        state?.let { put("state", it) }
        html?.let { put("html", it) }
    })

fun socket(vararg rooms: String) = Response(byteArrayOf(), directive = buildJsonObject {
    put("kind", "socket")
    put("room", JsonArray(rooms.map { JsonPrimitive(it) }))
})

fun proxy(url: String, body: ByteArray, secretHeaders: Map<String, String> = emptyMap(), transform: String? = null) =
    Response(body, directive = buildJsonObject {
        put("kind", "proxy")
        put("url", url)
        put("method", "POST")
        put("secretHeaders", JsonArray(secretHeaders.map { (k, v) -> JsonArray(listOf(JsonPrimitive(k), JsonPrimitive(v))) }))
        transform?.let { put("transform", it) }
    })

fun elementsEvent(html: String, selector: String? = null) = buildJsonObject {
    put("type", "elements")
    put("html", html)
    selector?.let { put("selector", it) }
}

fun signalsEvent(signals: JsonObject) = buildJsonObject {
    put("type", "signals")
    put("signals", signals)
}

fun <T> span(name: String, block: () -> T): T {
    val start = TimeSource.Monotonic.markNow()
    var failed = true
    try {
        return block().also { failed = false }
    } finally {
        try {
            val us = start.elapsedNow().inWholeMicroseconds
            if (us in 0..1800000000L) {
                val attributes = if (failed) buildJsonObject { put("error", "true") } else null
                telemetrySpan(name, us.toInt(), us.toInt(), attributes = attributes)
            }
        } catch (_: Throwable) {
        }
    }
}

fun localized(english: String, portuguese: String) = buildJsonObject {
    put("en", english)
    put("pt-BR", portuguese)
}
