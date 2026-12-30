package terrascale

import kotlinx.serialization.*
import kotlinx.serialization.json.*

internal val wire = Json { ignoreUnknownKeys = true; explicitNulls = false }
internal external fun tsCall(name: String, meta: String, body: ByteArray): dynamic
internal external fun tsOutput(meta: String, body: ByteArray)
internal external fun tsRegister(name: String, handler: (String, dynamic) -> Int)
private external fun encodeURIComponent(value: String): String

data class Binary<T>(val meta: T, val body: ByteArray)
data class Output(val meta: JsonElement, val body: ByteArray = byteArrayOf())
class HostError(val code: String, message: String, val retryable: Boolean) : Exception(message)
private fun bytes(value: dynamic): ByteArray = js("new Int8Array(value.buffer, value.byteOffset, value.byteLength)")

fun call(name: String, op: String, fields: JsonObject, body: ByteArray = byteArrayOf()): Output {
    val meta = JsonObject(fields + ("op" to JsonPrimitive(op)))
    val answer = tsCall(name, meta.toString(), body)
    val reply = wire.parseToJsonElement(answer[0] as String).jsonObject
    reply["error"]?.jsonObject?.let {
        throw HostError(it.getValue("code").jsonPrimitive.content, it.getValue("message").jsonPrimitive.content,
            it["retryable"]?.jsonPrimitive?.booleanOrNull == true)
    }
    return Output(reply["result"] ?: JsonNull, bytes(answer[1]))
}

fun signInUrl(page: String = "/") = "/_auth/login?page=" + encodeURIComponent(page)
fun signOutUrl(page: String = "/") = "/_auth/logout?page=" + encodeURIComponent(page)
fun autoUpdateScript(request: Request, idle: Int? = null, every: Int? = null, nonce: String? = null) = buildString {
    val mount = escapeHtml(request.input.mount.trimEnd('/'))
    append("<script defer src=\"$mount/_ts/u.js\"")
    if (idle != null) append(" data-idle=\"$idle\"")
    if (every != null) append(" data-every=\"$every\"")
    if (nonce != null) append(" nonce=\"${escapeHtml(nonce)}\"")
    append("></script>")
}

fun escapeHtml(value: String) = value.replace("&", "&amp;").replace("<", "&lt;").replace(">", "&gt;")
    .replace("\"", "&quot;").replace("'", "&#39;")

data class Response(
    val body: ByteArray,
    val status: Int = 200,
    val headers: List<List<String>> = emptyList(),
    val cookies: List<HandleOutputCookiesItem> = emptyList(),
    val directive: JsonObject? = null
) {
    internal fun output() = Output(wire.encodeToJsonElement(HandleOutput(status, headers, cookies, directive)), body)
}

fun text(value: String, status: Int = 200) = Response(value.encodeToByteArray(), status, listOf(listOf("content-type", "text/plain; charset=utf-8")))
fun html(value: String) = Response(value.encodeToByteArray(), headers = listOf(listOf("content-type", "text/html; charset=utf-8")))
private class Unauthorized : Exception()
data class Request(val input: HandleInput, val body: ByteArray, val params: Map<String, String>) {
    val user get() = input.user
    val tenant get() = input.tenant
    fun requireUser() = user ?: throw Unauthorized()
    fun cookie(name: String) = input.cookies[name]?.jsonPrimitive?.content
    fun field(name: String) = input.fields[name]?.jsonPrimitive?.content
    fun asset(file: String) = input.mount.trimEnd('/') + "/" + file.trimStart('/')
    fun sharedAsset(bundle: String, file: String) = input.sharedAssets.get(bundle)?.jsonPrimitive?.content
        ?.takeIf { file.isNotBlank() && ".." !in file }?.let { it.trimEnd('/') + "/" + file.trimStart('/') }
}

class App {
    private val routes = mutableListOf<Triple<String, List<String>, (Request) -> Response>>()
    fun route(method: String, path: String, handler: (Request) -> Response) {
        routes.add(Triple(method, path.split('/'), handler))
    }
    fun get(path: String, handler: (Request) -> Response) = route("GET", path, handler)
    fun post(path: String, handler: (Request) -> Response) = route("POST", path, handler)
    fun register(name: String, handler: (JsonObject, ByteArray) -> Output) {
        tsRegister(name) { meta, body ->
            val result = handler(wire.parseToJsonElement(meta).jsonObject, bytes(body))
            tsOutput(result.meta.toString(), result.body)
            0
        }
    }
    internal fun start() {
        if (routes.isEmpty()) return
        register("handle") { meta, body ->
            val input = wire.decodeFromJsonElement<HandleInput>(meta)
            val parts = input.path.split('/')
            for ((method, pattern, handler) in routes) {
                if (method != input.method || pattern.size != parts.size) continue
                val params = mutableMapOf<String, String>()
                if (pattern.indices.all { i ->
                    val key = pattern[i]
                    if (key.startsWith(":")) { params[key.drop(1)] = parts[i]; true } else key == parts[i]
                }) {
                    return@register try { handler(Request(input, body, params)).output() }
                    catch (_: Unauthorized) { text("unauthorized", 401).output() }
                }
            }
            text("not found", 404).output()
        }
    }
}

fun app(configure: App.() -> Unit) = App().apply(configure).start()

fun serveBytes(handler: (ByteArray) -> ByteArray) {
    tsRegister("handle") { _, body ->
        tsOutput("""{"status":200}""", handler(bytes(body)))
        0
    }
}

private external fun decodeURIComponent(value: String): String
fun Request.form(name: String): String? {
    field(name)?.let { return it }
    if (input.headers.none { it.first().equals("content-type", true) && it.last().startsWith("application/x-www-form-urlencoded") }) return null
    fun decode(value: String) = decodeURIComponent(value.replace('+', ' '))
    for (pair in body.decodeToString().split('&')) {
        if (decode(pair.substringBefore('=')) == name) return decode(pair.substringAfter('=', ""))
    }
    return null
}
