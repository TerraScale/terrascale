package tech.terrascale.sdk

import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import kotlinx.serialization.json.put
import kotlinx.serialization.json.putJsonObject
import kotlin.test.Test
import kotlin.test.assertEquals
import kotlin.test.assertFailsWith
import kotlin.test.assertTrue

private const val STATS =
    """{"name":"mail","ready":0,"delayed":0,"inFlight":0,"dead":0,"expiredLeases":0,"maxAttempts":5,"visibilitySeconds":30,"enqueued":0,"acknowledged":0,"paused":true,"deduplicationSeconds":60,"contentDeduplication":true,"maxInFlight":10,"rateLimit":{"messages":5,"seconds":2},"topics":[{"topic":"orders","filter":{"country":"BR"}}]}"""

class TopicTest {
    @Test
    fun topicsAndQueueSettingsUseTheExpectedRequests() = withServer({ req ->
        when ("${req.method} ${req.path}") {
            "GET /databases/main/topics" -> StubResponse(body = """{"topics":[{"topic":"orders","queues":[{"queue":"mail"}]}]}""")
            "GET /databases/main/topics/orders" -> StubResponse(body = """{"topic":"orders","queues":[{"queue":"mail","filter":{"country":"BR"}}]}""")
            "POST /databases/main/topics/orders/publish" -> StubResponse(body = """{"queues":[{"queue":"mail","id":"m1","duplicate":false}]}""")
            "POST /databases/main/topics/orders/batch" -> StubResponse(body = """{"messages":[{"queues":[]},{"queues":[{"queue":"mail","id":"m2","duplicate":true}]}]}""")
            "PUT /databases/main/topics/orders/queues/mail", "DELETE /databases/main/topics/orders/queues/mail", "PATCH /databases/main/queues/mail" ->
                StubResponse(body = STATS)
            "DELETE /databases/main/queues/mail/messages/m1" -> StubResponse(body = """{"id":"m1"}""")
            "POST /databases/main/queues/mail/receive" -> StubResponse(body = """{"messages":[],"acknowledged":1,"lost":["m9"]}""")
            "POST /databases/main/queues/mail/send" -> StubResponse(body = """{"id":"m3","duplicate":true,"replaced":"m2"}""")
            "POST /databases/main/transactions" -> StubResponse(body = """{"results":[]}""")
            else -> StubResponse(status = 404, body = """{"code":"not_found","message":"${req.method} ${req.path}"}""")
        }
    }) { server ->
        val db = TerraScaleClient(url = server.url, token = "t").db("main")
        val topic = db.topic("orders")
        val body = buildJsonObject { put("country", "BR") }
        assertEquals("mail", db.listTopics()[0].queues[0].queue)
        assertEquals("BR", topic.get().queues[0].filter!!["country"]!!.jsonPrimitive.content)

        val published = topic.publish(body, QueueSendOptions(priority = 9, expiresInMs = 60_000))
        assertEquals("m1", published.queues[0].id)
        assertEquals(setOf("body", "priority", "expiresInMs"), server.requests.last().json.keys)
        assertTrue(topic.publishBatch(listOf(QueueBatchMessage(body), QueueBatchMessage(body, deduplicationId = "a")))[1].queues[0].duplicate)
        assertEquals(2, server.requests.last().json["messages"]!!.jsonArray.size)

        val stats = topic.subscribe("mail", buildJsonObject { putJsonObject("total") { put("gte", 100) } })
        assertEquals("100", server.requests.last().json["filter"]!!.jsonObject["total"]!!.jsonObject["gte"]!!.jsonPrimitive.content)
        assertEquals("orders", stats.topics!![0].topic)
        assertEquals(QueueRateLimit(5, 2), stats.rateLimit)
        topic.unsubscribe("mail")

        val queue = db.queue("mail", autoBatch = false)
        assertTrue(queue.pause().paused)
        assertEquals("""{"paused":true}""", server.requests.last().body)
        queue.configure(QueueConfiguration(deduplicationSeconds = 60, contentDeduplication = true, maxInFlight = 10, rateLimit = QueueRateLimit(5, 2)))
        assertEquals(
            """{"deduplicationSeconds":60,"contentDeduplication":true,"maxInFlight":10,"rateLimit":{"messages":5,"seconds":2}}""",
            server.requests.last().body,
        )
        assertEquals("m1", queue.cancel("m1").id)
        val exchange = queue.ackAndReceive(listOf(QueueLeaseRef("m1", "l1"), QueueLeaseRef("m9", "l9")), QueueReceiveOptions(limit = 250))
        assertEquals(1, exchange.acknowledged)
        assertEquals(listOf("m9"), exchange.lost)
        assertEquals("""{"limit":250,"ack":[{"id":"m1","lease":"l1"},{"id":"m9","lease":"l9"}]}""", server.requests.last().body)
        assertEquals("m2", queue.send(body, QueueSendOptions(deduplicationId = "a", replaceDuplicate = true)).replaced)
        assertEquals("replace", server.requests.last().json["onDuplicate"]!!.jsonPrimitive.content)
        assertFailsWith<TerraScaleError> { queue.send(body, QueueSendOptions(group = "g", priority = 1)) }

        db.transaction(listOf(TransactionOperation.publish("orders", JsonPrimitive(1), priority = 3)))
        val operation = server.requests.last().json["operations"]!!.jsonArray[0].jsonObject
        assertEquals("Publish", operation["op"]!!.jsonPrimitive.content)
        assertEquals("3", operation["data"]!!.jsonObject["priority"]!!.jsonPrimitive.content)
    }
}
