package tech.terrascale.sdk

import kotlinx.coroutines.async
import kotlinx.coroutines.delay
import kotlinx.coroutines.runBlocking
import kotlinx.serialization.Serializable
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import kotlinx.serialization.json.put
import java.util.concurrent.atomic.AtomicInteger
import kotlin.test.Test
import kotlin.test.assertEquals
import kotlin.test.assertFalse
import kotlin.test.assertNull
import kotlin.test.assertTrue

@Serializable
private data class JobPayload(val task: String, val n: Int = 0)

class QueueTest {
    @Test
    fun sendWithoutDeduplicationIdIsRepeatedOnlyWhenNothingWasStored() {
        for ((code, want) in listOf("queue_moving" to 2, "queue_owner_unavailable" to 1)) {
            val calls = java.util.concurrent.atomic.AtomicInteger()
            withServer({
                if (calls.incrementAndGet() == 1) StubResponse.failure(503, code, mapOf("Retry-After" to "0"))
                else StubResponse(body = """{"id":"m1","duplicate":false}""")
            }) { server ->
                TerraScaleClient(url = server.url, token = "t", maxAttempts = 3).use { client ->
                    val sent = runCatching { client.db("main").typedQueue<JobPayload>("jobs").send(JobPayload("email", 1)) }
                    assertEquals(want == 2, sent.isSuccess)
                }
            }
            assertEquals(want, calls.get())
        }
    }

    @Test
    fun sendOmitsAbsentFieldsAndPlacesBodyFirst() = withServer({ req ->
        when {
            req.method == "POST" && req.path == "/databases/main/queues/jobs/send" ->
                StubResponse(body = """{"id":"m1","duplicate":false}""")
            else -> StubResponse(status = 404, body = """{"code":"not_found","message":"nope"}""")
        }
    }) { server ->
        val client = TerraScaleClient(url = server.url, token = "t")
        val q = client.db("main").typedQueue<JobPayload>("jobs")
        val sent = q.send(JobPayload("email", 1))
        assertEquals("m1", sent.id)
        assertFalse(sent.duplicate)
        val raw = server.requests[0].body
        assertTrue(raw.startsWith("{\"body\":"), "expected body first, got: $raw")
        assertFalse(raw.contains("delayMs"))
        assertFalse(raw.contains("deliverAt"))
        assertFalse(raw.contains("deduplicationId"))
        assertFalse(raw.contains("group"))
        assertEquals(setOf("body"), server.requests[0].json.keys)
    }

    @Test
    fun allQueueOperationsHitExpectedRoutesAndOmitNulls() = withServer({ req ->
        when {
            req.method == "GET" && req.path == "/databases/main/queues?limit=10" ->
                StubResponse(body = """{"queues":[{"name":"jobs","ready":1,"delayed":0,"inFlight":0,"dead":0,"expiredLeases":0,"maxAttempts":5,"visibilitySeconds":30,"enqueued":1,"acknowledged":0}]}""")
            req.method == "GET" && req.path == "/databases/main/queues/jobs" ->
                StubResponse(body = """{"name":"jobs","ready":1,"delayed":0,"inFlight":0,"dead":0,"expiredLeases":0,"maxAttempts":5,"visibilitySeconds":30,"enqueued":1,"acknowledged":0}""")
            req.method == "POST" && req.path == "/databases/main/queues/jobs/batch" ->
                StubResponse(body = """{"messages":[{"id":"m1","duplicate":false},{"id":"m2","duplicate":true}]}""")
            req.method == "POST" && req.path == "/databases/main/queues/jobs/receive" ->
                StubResponse(body = """{"messages":[{"id":"m1","body":{"task":"a","n":2},"attempt":1,"enqueuedAt":"2026-01-01T00:00:00Z","lease":"l1","expiresAt":"2026-01-01T00:00:30Z"}]}""")
            req.method == "POST" && req.path == "/databases/main/queues/jobs/ack" ->
                StubResponse(body = """{"id":"m1"}""")
            req.method == "POST" && req.path == "/databases/main/queues/jobs/ack/batch" ->
                StubResponse(body = """{"acknowledged":1,"lost":["m2"]}""")
            req.method == "POST" && req.path == "/databases/main/queues/jobs/extend" ->
                StubResponse(body = """{"id":"m1","expiresAt":"2026-01-01T00:01:00Z"}""")
            req.method == "POST" && req.path == "/databases/main/queues/jobs/retry" ->
                StubResponse(body = """{"id":"m1","expiresAt":"2026-01-01T00:00:10Z"}""")
            req.method == "PATCH" && req.path == "/databases/main/queues/jobs" ->
                StubResponse(body = """{"name":"jobs","ready":1,"delayed":0,"inFlight":0,"dead":0,"expiredLeases":0,"maxAttempts":7,"visibilitySeconds":45,"enqueued":1,"acknowledged":0}""")
            req.method == "GET" && req.path == "/databases/main/queues/jobs/messages?state=dead&limit=5&cursor=c1" ->
                StubResponse(body = """{"messages":[{"id":"m1","body":{"task":"a","n":2},"state":"dead","attempt":5,"enqueuedAt":"2026-01-01T00:00:00Z","lastError":"boom"}],"nextCursor":"c2"}""")
            req.method == "GET" && req.path == "/databases/main/queues/jobs/messages/m1" ->
                StubResponse(body = """{"id":"m1","body":{"task":"a","n":2},"state":"ready","attempt":0,"enqueuedAt":"2026-01-01T00:00:00Z"}""")
            req.method == "POST" && req.path == "/databases/main/queues/jobs/replay" ->
                StubResponse(body = """{"replayed":1,"notFound":[]}""")
            req.method == "POST" && req.path == "/databases/main/queues/jobs/purge" ->
                StubResponse(body = """{"purged":3}""")
            req.method == "DELETE" && req.path == "/databases/main/queues/jobs?force=true" ->
                StubResponse(body = """{"name":"jobs","deleted":true,"deletedMessages":4}""")
            else -> StubResponse(status = 404, body = """{"code":"not_found","message":"${req.method} ${req.path}"}""")
        }
    }) { server ->
        val client = TerraScaleClient(url = server.url, token = "t")
        val db = client.db("main")
        val q = db.typedQueue<JobPayload>("jobs")

        assertEquals(1, db.listQueues(QueueListOptions(limit = 10)).queues.size)
        assertEquals("jobs", q.get().name)
        val batch = q.sendBatch(listOf(QueueBatchMessage(JobPayload("a", 1)), QueueBatchMessage(JobPayload("b", 2), deduplicationId = "d2", group = "g1")))
        assertEquals(2, batch.size)
        assertTrue(batch[1].duplicate)

        val msgs = q.receive(QueueReceiveOptions(limit = 5, waitMs = 1000, visibilitySeconds = 30))
        assertEquals(1, msgs.size)
        assertEquals("a", msgs[0].body.task)
        assertEquals("m1", msgs[0].ack().id)
        val acked = q.ackBatch(listOf(msgs[0].ref, QueueLeaseRef("m2", "l2")))
        assertEquals(1, acked.acknowledged)
        assertEquals(listOf("m2"), acked.lost)
        assertEquals("2026-01-01T00:01:00Z", msgs[0].extend(QueueExtendOptions(visibilitySeconds = 60)).expiresAt)
        assertEquals("m1", msgs[0].retry(QueueRetryOptions(delayMs = 1000, error = "boom")).id)

        val configured = q.configure(QueueConfiguration(maxAttempts = 7))
        assertEquals(7, configured.maxAttempts)
        val patchBody = server.requests.last().json
        assertEquals(setOf("maxAttempts"), patchBody.keys)

        val browsed = q.listMessages(QueueBrowseOptions(state = QueueMessageState.DEAD, limit = 5, cursor = "c1"))
        assertEquals("c2", browsed.nextCursor)
        assertEquals(QueueMessageState.DEAD, browsed.messages[0].state)
        assertEquals("m1", q.getMessage("m1").id)
        assertEquals(1L, q.replay(QueueReplayRequest.Single("m1")).replayed)
        assertEquals(1L, q.replay(QueueReplayRequest.Batch(listOf("m1"))).replayed)
        assertEquals(1L, q.replay(QueueReplayRequest.All).replayed)
        assertEquals(3L, q.purge(QueuePurgeState.DEAD).purged)
        assertTrue(q.delete(QueueDeleteOptions(force = true)).deleted)
    }

    @Test
    fun consumeBatchesAcksRetriesErrorsAndDrainsOnCancel() = runBlocking {
        val receiveCalls = AtomicInteger(0)
        val ackedIds = mutableListOf<String>()
        val retried = mutableListOf<JsonObject>()
        StubServer { req ->
            when {
                req.path.endsWith("/receive") -> {
                    val call = receiveCalls.incrementAndGet()
                    when (call) {
                        1 -> StubResponse(body = """{"messages":[{"id":"ok1","body":{"n":1},"attempt":1,"enqueuedAt":"2026-01-01T00:00:00Z","lease":"l1","expiresAt":"2099-01-01T00:00:00Z"},{"id":"bad1","body":{"n":2},"attempt":1,"enqueuedAt":"2026-01-01T00:00:00Z","lease":"l2","expiresAt":"2099-01-01T00:00:00Z"}]}""")
                        else -> StubResponse(body = """{"messages":[]}""", delayMs = 30)
                    }
                }
                req.path.endsWith("/ack/batch") -> {
                    synchronized(ackedIds) {
                        for (item in req.json["messages"]!!.jsonArray) {
                            ackedIds.add(item.jsonObject["id"]!!.jsonPrimitive.content)
                        }
                    }
                    StubResponse(body = """{"acknowledged":${req.json["messages"]!!.jsonArray.size},"lost":[]}""")
                }
                req.path.endsWith("/retry") -> {
                    synchronized(retried) { retried.add(req.json) }
                    StubResponse(body = """{"id":"bad1"}""")
                }
                else -> StubResponse(status = 404, body = """{"code":"not_found","message":"nope"}""")
            }
        }.use { server ->
            val client = TerraScaleClient(url = server.url, token = "t")
            val q = client.db("main").queue("jobs")
            val started = kotlinx.coroutines.CompletableDeferred<Unit>()
            val job = async {
                q.consume(
                    QueueConsumeOptions(
                        concurrency = 2,
                        waitMs = 50,
                        autoExtend = false,
                        fixedRetryDelayMs = 10,
                    ),
                ) { msg ->
                    if (msg.id == "bad1") {
                        error("handler exploded")
                    }
                    started.complete(Unit)
                    delay(20)
                    QueueDecision.Ack
                }
            }
            started.await()
            job.cancel()
            val summary = try {
                job.await()
            } catch (_: kotlinx.coroutines.CancellationException) {
                null
            }
            assertEquals(listOf("ok1"), ackedIds)
            assertEquals(1, retried.size)
            assertEquals("bad1", retried[0]["id"]?.jsonPrimitive?.content)
            assertEquals("handler exploded", retried[0]["error"]?.jsonPrimitive?.content)
            if (summary != null) {
                assertEquals(2L, summary.received)
                assertEquals(1L, summary.acknowledged)
                assertEquals(1L, summary.retried)
                assertEquals(1L, summary.failed)
            }
            assertNull(server.requests.firstOrNull { it.path.endsWith("/ack") })
        }
    }

    @Test
    fun validationRejectsBadNamesAndMutuallyExclusiveDelay() = withServer({ StubResponse() }) { server ->
        val client = TerraScaleClient(url = server.url, token = "t")
        val db = client.db("main")
        val nameErr = sdkError { db.queue("bad name") }
        assertEquals("invalid_name", nameErr.code)
        val q = db.queue("jobs")
        val bothErr = sdkError {
            q.send(
                buildJsonObject { put("x", 1) },
                QueueSendOptions(delayMs = 100, deliverAt = "2026-01-01T00:00:00Z"),
            )
        }
        assertEquals("validation_error", bothErr.code)
        assertTrue(server.requests.isEmpty())
    }
}
