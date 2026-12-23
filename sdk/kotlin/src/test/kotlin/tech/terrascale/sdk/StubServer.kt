package tech.terrascale.sdk

import com.sun.net.httpserver.HttpServer
import kotlinx.coroutines.runBlocking
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.jsonObject
import java.net.InetAddress
import java.net.InetSocketAddress
import java.util.concurrent.CopyOnWriteArrayList
import java.util.concurrent.ExecutorService
import java.util.concurrent.Executors

class StubRequest(val method: String, val path: String, val headers: Map<String, String>, val body: String) {
    val json: JsonObject get() = Json.parseToJsonElement(body).jsonObject
}

class StubResponse(
    val status: Int = 200,
    val headers: Map<String, String> = emptyMap(),
    val body: String = "{}",
    val delayMs: Long = 0,
) {
    companion object {
        fun document(id: String, bookmark: String? = null): StubResponse = StubResponse(
            headers = if (bookmark == null) emptyMap() else mapOf("X-TerraScale-Bookmark" to bookmark),
            body = """{"id":"$id","createdAt":"2026-01-01T00:00:00Z","updatedAt":"2026-01-01T00:00:00Z","data":{"n":1}}""",
        )

        fun failure(status: Int, code: String, headers: Map<String, String> = emptyMap()): StubResponse =
            StubResponse(status, headers, """{"code":"$code","message":"stub $code"}""")
    }
}

class StubServer(private val handler: (StubRequest) -> StubResponse) : AutoCloseable {
    private val threads: ExecutorService = Executors.newCachedThreadPool()
    private val server: HttpServer = HttpServer.create(InetSocketAddress(InetAddress.getLoopbackAddress(), 0), 0)
    val requests = CopyOnWriteArrayList<StubRequest>()
    val url: String = "http://127.0.0.1:${server.address.port}"

    init {
        server.executor = threads
        server.createContext("/") { exchange ->
            exchange.use {
                val request = StubRequest(
                    method = exchange.requestMethod,
                    path = exchange.requestURI.toString(),
                    headers = exchange.requestHeaders.entries.associate { it.key.lowercase() to it.value.joinToString(",") },
                    body = exchange.requestBody.readBytes().decodeToString(),
                )
                requests.add(request)
                val response = handler(request)
                if (response.delayMs > 0) {
                    Thread.sleep(response.delayMs)
                }
                exchange.responseHeaders.set("Content-Type", "application/json")
                response.headers.forEach { (name, value) -> exchange.responseHeaders.set(name, value) }
                val body = response.body.encodeToByteArray()
                exchange.sendResponseHeaders(response.status, body.size.toLong())
                exchange.responseBody.write(body)
            }
        }
        server.start()
    }

    fun sent(header: String): List<String?> = requests.map { it.headers[header] }

    override fun close() {
        server.stop(0)
        threads.shutdownNow()
    }
}

fun withServer(handler: (StubRequest) -> StubResponse, block: suspend (StubServer) -> Unit) {
    StubServer(handler).use { server -> runBlocking { block(server) } }
}

fun TerraScaleClient.things(database: String = "main"): CollectionHandle<JsonObject> = db(database).collection("things")

suspend fun sdkError(call: suspend () -> Unit): TerraScaleError {
    try {
        call()
    } catch (error: TerraScaleError) {
        return error
    }
    throw AssertionError("The call succeeded, but an error was expected.")
}
