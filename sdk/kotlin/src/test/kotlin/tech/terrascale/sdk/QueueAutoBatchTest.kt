package tech.terrascale.sdk

import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.async
import kotlinx.coroutines.awaitAll
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import kotlinx.coroutines.runBlocking
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import kotlinx.serialization.json.put
import java.util.concurrent.atomic.AtomicInteger
import kotlin.test.Test
import kotlin.test.assertEquals
import kotlin.test.assertFailsWith
import kotlin.test.assertTrue

class QueueAutoBatchTest {
    @Test
    fun overlappingSendsCoalesceIntoBatchAndRespectAutoBatchOff() = runBlocking {
        val gate = CompletableDeferred<Unit>()
        val started = AtomicInteger(0)
        val batchCount = AtomicInteger(0)
        val sendCount = AtomicInteger(0)
        StubServer { req ->
            when {
                req.path.endsWith("/send") -> {
                    val sid = sendCount.incrementAndGet()
                    if (started.incrementAndGet() <= DEFAULT_QUEUE_BATCH_IN_FLIGHT) {
                        runBlocking { gate.await() }
                    }
                    StubResponse(body = """{"id":"s_$sid","duplicate":false}""")
                }
                req.path.endsWith("/batch") -> {
                    val bid = batchCount.incrementAndGet()
                    val n = req.json["messages"]!!.jsonArray.size
                    val items = (0 until n).joinToString(",") { """{"id":"b_${bid}_$it","duplicate":false}""" }
                    StubResponse(body = """{"messages":[$items]}""")
                }
                else -> StubResponse(status = 404, body = """{"code":"not_found","message":"nope"}""")
            }
        }.use { server ->
            TerraScaleClient(url = server.url, token = "t").use { client ->
                val q = client.db("main").queue("jobs")
                val results = coroutineScope {
                    val jobs = List(60) { i ->
                        async {
                            q.send(buildJsonObject { put("i", i) })
                        }
                    }
                    delay(150)
                    gate.complete(Unit)
                    jobs.awaitAll()
                }
                assertEquals(60, results.size)
                assertEquals(60, results.map { it.id }.toSet().size)
                assertEquals(DEFAULT_QUEUE_BATCH_IN_FLIGHT, sendCount.get())
                assertTrue(batchCount.get() >= 1, "expected at least 1 batch, got ${batchCount.get()}")
            }

            sendCount.set(0)
            batchCount.set(0)
            TerraScaleClient(url = server.url, token = "t", autoBatch = false).use { client ->
                val q = client.db("main").queue("jobs")
                coroutineScope {
                    List(10) { i -> async { q.send(buildJsonObject { put("i", i) }) } }.awaitAll()
                }
                assertEquals(10, sendCount.get())
                assertEquals(0, batchCount.get())
            }
        }
    }

    @Test
    fun batch400FallsBackToIndividualSendsSoOnlyBadMessageFails() = runBlocking {
        val gate = CompletableDeferred<Unit>()
        val firstSends = AtomicInteger(0)
        StubServer { req ->
            when {
                req.path.endsWith("/send") -> {
                    val body = req.json["body"]?.jsonObject
                    if (body?.get("bad")?.jsonPrimitive?.content == "true") {
                        return@StubServer StubResponse(status = 400, body = """{"code":"validation_error","message":"bad body"}""")
                    }
                    if (firstSends.incrementAndGet() <= DEFAULT_QUEUE_BATCH_IN_FLIGHT) {
                        runBlocking { gate.await() }
                    }
                    StubResponse(body = """{"id":"ok_${firstSends.get()}","duplicate":false}""")
                }
                req.path.endsWith("/batch") -> {
                    val msgs = req.json["messages"]!!.jsonArray
                    val hasBad = msgs.any { it.jsonObject["body"]?.jsonObject?.get("bad")?.jsonPrimitive?.content == "true" }
                    if (hasBad) {
                        StubResponse(status = 400, body = """{"code":"validation_error","message":"one bad"}""")
                    } else {
                        val items = msgs.indices.joinToString(",") { """{"id":"b_$it","duplicate":false}""" }
                        StubResponse(body = """{"messages":[$items]}""")
                    }
                }
                else -> StubResponse(status = 404, body = """{"code":"not_found","message":"nope"}""")
            }
        }.use { server ->
            TerraScaleClient(url = server.url, token = "t").use { client ->
                val q = client.db("main").queue("jobs")
                val outcomes = coroutineScope {
                    val jobs = List(48) { i ->
                        async {
                            try {
                                val res = q.send(buildJsonObject {
                                    put("i", i)
                                    if (i == 40) put("bad", true)
                                })
                                i to Result.success(res.id)
                            } catch (e: TerraScaleError) {
                                i to Result.failure(e)
                            }
                        }
                    }
                    delay(150)
                    gate.complete(Unit)
                    jobs.awaitAll()
                }
                val failed = outcomes.filter { it.second.isFailure }
                assertEquals(1, failed.size)
                assertEquals(40, failed[0].first)
                val err = failed[0].second.exceptionOrNull() as TerraScaleError
                assertEquals(400, err.status)
            }
        }
    }

    @Test
    fun dedupAndNonDedupAndCustomOptionsNeverShareBatches() = runBlocking {
        val gate = CompletableDeferred<Unit>()
        val inFlightSends = AtomicInteger(0)
        val mixedBatch = AtomicInteger(0)
        val customSeen = AtomicInteger(0)
        StubServer { req ->
            if (req.headers["x-custom"] == "1") {
                customSeen.incrementAndGet()
            }
            when {
                req.path.endsWith("/send") -> {
                    if (inFlightSends.incrementAndGet() <= DEFAULT_QUEUE_BATCH_IN_FLIGHT && req.headers["x-custom"] == null) {
                        runBlocking { gate.await() }
                    }
                    StubResponse(body = """{"id":"s_${inFlightSends.get()}","duplicate":false}""")
                }
                req.path.endsWith("/batch") -> {
                    val msgs = req.json["messages"]!!.jsonArray
                    val withDedup = msgs.count { it.jsonObject.containsKey("deduplicationId") }
                    if (withDedup > 0 && withDedup < msgs.size) {
                        mixedBatch.incrementAndGet()
                    }
                    val items = msgs.indices.joinToString(",") { """{"id":"b_$it","duplicate":false}""" }
                    StubResponse(body = """{"messages":[$items]}""")
                }
                else -> StubResponse(status = 404, body = """{"code":"not_found","message":"nope"}""")
            }
        }.use { server ->
            TerraScaleClient(url = server.url, token = "t").use { client ->
                val q = client.db("main").queue("jobs")
                coroutineScope {
                    val j1 = List(40) { i -> async { q.send(buildJsonObject { put("i", i) }) } }
                    val j2 = List(40) { i -> async { q.send(buildJsonObject { put("i", i) }, QueueSendOptions(deduplicationId = "d$i")) } }
                    val j3 = async { q.send(buildJsonObject { put("c", 1) }, QueueSendOptions(request = RequestOptions(headers = mapOf("x-custom" to "1")))) }
                    delay(150)
                    gate.complete(Unit)
                    j1.awaitAll()
                    j2.awaitAll()
                    j3.await()
                }
                assertEquals(0, mixedBatch.get())
                assertEquals(1, customSeen.get())
            }
        }
    }

    @Test
    fun ackBatchLostReturnsLeaseLost409AndCloseFailsWaitingCallers() = runBlocking {
        val gate = CompletableDeferred<Unit>()
        val started = AtomicInteger(0)
        StubServer { req ->
            when {
                req.path.endsWith("/ack") -> {
                    if (started.incrementAndGet() <= DEFAULT_QUEUE_BATCH_IN_FLIGHT) {
                        runBlocking { gate.await() }
                    }
                    val id = req.json["id"]!!.jsonPrimitive.content
                    if (id == "lost1") {
                        StubResponse(status = 409, body = """{"code":"lease_lost","message":"The message lease is no longer active."}""")
                    } else {
                        StubResponse(body = """{"id":"$id"}""")
                    }
                }
                req.path.endsWith("/ack/batch") -> {
                    val msgs = req.json["messages"]!!.jsonArray
                    val hasLost = msgs.any { it.jsonObject["id"]!!.jsonPrimitive.content == "lost1" }
                    val acked = msgs.size - if (hasLost) 1 else 0
                    val lostJson = if (hasLost) """["lost1"]""" else "[]"
                    StubResponse(body = """{"acknowledged":$acked,"lost":$lostJson}""")
                }
                else -> StubResponse(status = 404, body = """{"code":"not_found","message":"nope"}""")
            }
        }.use { server ->
            TerraScaleClient(url = server.url, token = "t").use { client ->
                val q = client.db("main").queue("jobs")
                val results = coroutineScope {
                    val jobs = List(48) { i ->
                        async {
                            val id = if (i == 40) "lost1" else "m$i"
                            try {
                                Result.success(q.ack(id, "l$i").id)
                            } catch (e: TerraScaleError) {
                                Result.failure(e)
                            }
                        }
                    }
                    delay(150)
                    gate.complete(Unit)
                    jobs.awaitAll()
                }
                val lost = results.filter { it.isFailure }
                assertEquals(1, lost.size)
                val err = lost[0].exceptionOrNull() as TerraScaleError
                assertEquals(409, err.status)
                assertEquals(QUEUE_CODE_LEASE_LOST, err.code)
            }

            val closeGate = CompletableDeferred<Unit>()
            val closeStarted = AtomicInteger(0)
            val closeServer = StubServer { _ ->
                if (closeStarted.incrementAndGet() <= DEFAULT_QUEUE_BATCH_IN_FLIGHT) {
                    runBlocking { closeGate.await() }
                }
                StubResponse(body = """{"id":"x","duplicate":false}""")
            }
            closeServer.use { srv ->
                val client = TerraScaleClient(url = srv.url, token = "t")
                val q = client.db("main").queue("jobs")
                val waiters = List(40) { i ->
                    async {
                        try {
                            q.send(buildJsonObject { put("i", i) })
                            "ok"
                        } catch (e: TerraScaleError) {
                            e.code
                        }
                    }
                }
                delay(150)
                client.close()
                closeGate.complete(Unit)
                val statuses = waiters.awaitAll()
                assertTrue(statuses.any { it == "aborted" }, "expected waiting calls to fail with aborted, got $statuses")
            }
        }
    }

    @Test
    fun cancelBeforeSendSkipsItemAndMetricsErrorsTransactionHitExpectedRoutes(): Unit = runBlocking {
        StubServer { req ->
            when {
                req.method == "GET" && req.path == "/databases/main/queues/jobs/metrics?range=1h" ->
                    StubResponse(body = """{"projectId":"p1","database":"main","queue":"jobs","range":"1h","totals":{},"previousTotals":{},"series":[]}""")
                req.method == "GET" && req.path == "/databases/main/queues/jobs/errors" ->
                    StubResponse(body = """{"projectId":"p1","database":"main","queue":"jobs","scanned":0,"truncated":false,"groups":[]}""")
                req.method == "GET" && req.path == "/projects/p1/queues?limit=10&sort=name" ->
                    StubResponse(body = """{"projectId":"p1","queues":[]}""")
                req.method == "GET" && req.path == "/projects/p1/queue-metrics?range=1h" ->
                    StubResponse(body = """{"projectId":"p1","range":"1h","totals":{},"previousTotals":{},"series":[],"topByVolume":[],"topByFailures":[],"topByWaitingTime":[]}""")
                req.method == "POST" && req.path == "/databases/main/transactions" ->
                    StubResponse(body = """{"results":[{"op":"Enqueue","collection":"jobs","id":"m9"}]}""")
                req.method == "POST" && req.path.endsWith("/send") ->
                    StubResponse(body = """{"id":"s1","duplicate":false}""")
                else -> StubResponse(status = 404, body = """{"code":"not_found","message":"${req.method} ${req.path}"}""")
            }
        }.use { server ->
            TerraScaleClient(url = server.url, token = "t").use { client ->
                val db = client.db("main")
                val q = db.queue("jobs")
                assertEquals("1h", q.metrics("1h").range)
                assertEquals(0, q.errors().scanned)
                assertEquals("p1", client.listProjectQueues("p1", ProjectQueueListOptions(limit = 10, sort = ProjectQueueSort.NAME)).projectId)
                assertEquals("1h", client.getProjectQueueMetrics("p1", "1h").range)
                val tx = db.transaction(listOf(TransactionOperation.enqueue("jobs", buildJsonObject { put("x", 1) })))
                assertEquals("m9", tx.results[0].id)
                val job = launch {
                    try {
                        q.send(buildJsonObject { put("cancel", true) })
                    } catch (_: CancellationException) {
                    }
                }
                job.cancel()
                job.join()
                assertFailsWith<TerraScaleError> {
                    q.send(JsonObject(emptyMap()), QueueSendOptions(deliverAt = "not-a-date"))
                }
            }
        }
    }
}
