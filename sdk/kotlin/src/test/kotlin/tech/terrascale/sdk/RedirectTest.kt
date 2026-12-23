package tech.terrascale.sdk

import com.sun.net.httpserver.HttpServer
import kotlinx.coroutines.runBlocking
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import okhttp3.OkHttpClient
import java.net.InetAddress
import java.net.InetSocketAddress
import java.util.concurrent.CopyOnWriteArrayList
import kotlin.test.Test
import kotlin.test.assertEquals

class RedirectTest {
    private val arrivals = CopyOnWriteArrayList<String>()

    private fun serve(status: Int, body: String, location: String? = null): HttpServer {
        val server = HttpServer.create(InetSocketAddress(InetAddress.getByName("127.0.0.1"), 0), 0)
        server.createContext("/") { exchange ->
            exchange.requestBody.readBytes()
            if (location == null) {
                arrivals.add("${exchange.requestMethod} ${exchange.requestHeaders.getFirst("Authorization")}")
            } else {
                exchange.responseHeaders.add("Location", location + exchange.requestURI)
            }
            exchange.responseHeaders.add("Content-Type", "application/json")
            exchange.sendResponseHeaders(status, if (body.isEmpty()) -1L else body.length.toLong())
            exchange.responseBody.use { it.write(body.toByteArray()) }
        }
        server.start()
        return server
    }

    @Test
    fun writesDoNotFollowRedirects() = runBlocking {
        val data = JsonObject(mapOf("n" to JsonPrimitive(1)))
        val writes = mapOf<String, suspend (CollectionHandle<JsonObject>) -> Unit>(
            "insert" to { it.insert(data) },
            "update" to { it.update("a", data) },
            "upsert" to { it.upsert("a", data) },
            "delete" to { it.delete("a") },
        )
        val landing = serve(200, DOCUMENT)
        val address = "http://localhost:${landing.address.port}"
        try {
            for (status in listOf(301, 302, 303, 307, 308)) {
                val source = serve(status, "", address)
                val url = "http://127.0.0.1:${source.address.port}"
                try {
                    for (httpClient in listOf(null, OkHttpTerraScaleClient(OkHttpClient()))) {
                        TerraScaleClient(url = url, token = "secret", httpClient = httpClient).use { client ->
                            val things = client.db("main").collection("things")
                            for ((name, write) in writes) {
                                val error = runCatching { write(things) }.exceptionOrNull() as? TerraScaleError
                                assertEquals("redirected", error?.code, "$status $name")
                                assertEquals("This address redirects to $address. Use that as the base URL.", error?.message)
                                assertEquals(listOf<Any?>(status, false, false), listOf(error?.status, error?.isRetryable, error?.outcomeUnknown))
                            }
                            assertEquals(emptyList(), arrivals.toList(), "$status")
                            assertEquals("a", things.get("a").id)
                            assertEquals(listOf("GET null"), arrivals.toList(), "$status")
                            arrivals.clear()
                        }
                    }
                } finally {
                    source.stop(0)
                }
            }
        } finally {
            landing.stop(0)
        }
    }

    private companion object {
        const val DOCUMENT =
            """{"id":"a","createdAt":"2026-01-01T00:00:00Z","updatedAt":"2026-01-01T00:00:00Z","data":{"n":1},"deleted":true}"""
    }
}
