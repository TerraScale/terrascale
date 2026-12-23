package tech.terrascale.sdk

import kotlinx.coroutines.runBlocking
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import java.io.InputStream
import java.net.InetAddress
import java.net.ServerSocket
import java.net.Socket
import java.net.SocketException
import java.util.concurrent.CopyOnWriteArrayList
import java.util.concurrent.Executors
import kotlin.test.Test
import kotlin.test.assertEquals
import kotlin.test.assertNotNull

class WriteArrivalTest {
    private enum class Fault { UNAVAILABLE_RETRY_NOW, REQUEST_TIMEOUT, CONNECTION_LOST }

    private class FaultServer(private val fault: Fault) : AutoCloseable {
        private val listener = ServerSocket(0, 50, InetAddress.getByName("127.0.0.1"))
        private val threads = Executors.newCachedThreadPool()
        private val connections = CopyOnWriteArrayList<Socket>()
        val writes = CopyOnWriteArrayList<String>()
        val url = "http://127.0.0.1:${listener.localPort}"

        init {
            threads.execute {
                try {
                    while (true) {
                        val connection = listener.accept()
                        connections.add(connection)
                        threads.execute { serve(connection) }
                    }
                } catch (_: SocketException) {
                }
            }
        }

        private fun serve(connection: Socket) {
            try {
                connection.use {
                    while (true) {
                        val method = readRequest(it.getInputStream()) ?: return
                        if (method == "GET") {
                            answer(it, "200 OK", "", DOCUMENT)
                            continue
                        }
                        writes.add(method)
                        when (fault) {
                            Fault.UNAVAILABLE_RETRY_NOW -> answer(it, "503 Service Unavailable", "Retry-After: 0\r\n", FAILURE)
                            Fault.REQUEST_TIMEOUT -> answer(it, "408 Request Timeout", "", FAILURE)
                            Fault.CONNECTION_LOST -> return
                        }
                    }
                }
            } catch (_: SocketException) {
            }
        }

        private fun readRequest(input: InputStream): String? {
            val head = StringBuilder()
            while (!head.endsWith("\r\n\r\n")) {
                val next = input.read()
                if (next < 0) {
                    return null
                }
                head.append(next.toChar())
            }
            val length = head.lines().firstOrNull { it.startsWith("Content-Length:", ignoreCase = true) }
                ?.substringAfter(':')?.trim()?.toInt() ?: 0
            input.readNBytes(length)
            return head.substring(0, head.indexOf(" "))
        }

        private fun answer(connection: Socket, status: String, headers: String, body: String) {
            val text = "HTTP/1.1 $status\r\nContent-Type: application/json\r\nContent-Length: ${body.length}\r\n$headers\r\n$body"
            connection.getOutputStream().write(text.toByteArray())
        }

        override fun close() {
            listener.close()
            connections.forEach { it.close() }
            threads.shutdownNow()
        }
    }

    @Test
    fun aFailedWriteArrivesOnce() = runBlocking {
        val data = JsonObject(mapOf("n" to JsonPrimitive(1)))
        val condition = WriteConditionOptions(expectedUpdatedAt = "2026-01-01T00:00:00Z")
        val writes = mapOf<String, suspend (CollectionHandle<JsonObject>) -> Unit>(
            "insert" to { it.insert(data) },
            "update" to { it.update("a", data) },
            "conditional upsert" to { it.upsert("a", data, condition) },
            "conditional delete" to { it.delete("a", condition) },
        )
        for (fault in Fault.entries) {
            for ((name, write) in writes) {
                FaultServer(fault).use { server ->
                    TerraScaleClient(url = server.url, token = "test").use { client ->
                        val things = client.db("main").collection("things")
                        things.get("a")
                        val error = runCatching { write(things) }.exceptionOrNull()
                        assertNotNull(error as? TerraScaleError, "$name, $fault")
                        assertEquals(1, server.writes.size, "$name, $fault")
                        if (fault != Fault.REQUEST_TIMEOUT) {
                            assertEquals(true, error.outcomeUnknown, "$name, $fault")
                        }
                    }
                }
            }
        }
    }

    private companion object {
        const val DOCUMENT = """{"id":"a","createdAt":"2026-01-01T00:00:00Z","updatedAt":"2026-01-01T00:00:00Z","data":{"n":1}}"""
        const val FAILURE = """{"code":"unavailable","message":"stub"}"""
    }
}
