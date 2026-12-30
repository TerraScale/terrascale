package tech.terrascale.sdk

import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.put
import kotlin.test.Test
import kotlin.test.assertContains
import kotlin.test.assertEquals
import kotlin.test.assertFalse
import kotlin.test.assertTrue

class ErrorTest {
    private val document = buildJsonObject { put("n", 1) }

    @Test
    fun `an HTTP error keeps its code, message and request id`() = withServer({
        StubResponse.failure(404, "document_not_found", mapOf("X-Request-Id" to "r1", "X-TerraScale-Region" to "fra"))
    }) { server ->
        TerraScaleClient(url = server.url, token = "t").use { client ->
            val error = sdkError { client.things().get("a") }
            assertEquals(TerraScaleErrorKind.HTTP, error.kind)
            assertEquals(404, error.status)
            assertEquals("document_not_found", error.code)
            assertEquals("stub document_not_found", error.message)
            assertEquals("r1", error.requestId)
            assertEquals("fra", error.region)
            assertTrue(error.isNotFound)
            assertFalse(error.isRetryable)
            assertEquals(1, server.requests.size)
        }
    }

    @Test
    fun `a read is repeated when the server is unavailable`() = withServer({ StubResponse.failure(503, "busy") }) { server ->
        TerraScaleClient(url = server.url, token = "t", maxAttempts = 3).use { client ->
            val error = sdkError { client.things().get("a") }
            assertEquals("busy", error.code)
            assertTrue(error.isRetryable)
            assertEquals(3, server.requests.size)
        }
    }

    @Test
    fun `an insert is repeated only when nothing was written`() {
        for ((code, want) in listOf("strong_owner_unavailable" to 3, "strong_outcome_unknown" to 1)) {
            withServer({ StubResponse.failure(503, code, mapOf("Retry-After" to "0")) }) { server ->
                TerraScaleClient(url = server.url, token = "t", maxAttempts = 3).use { client ->
                    val error = sdkError { client.things().insert(document) }
                    assertEquals(want == 1, error.outcomeUnknown)
                    assertEquals(want, server.requests.size)
                }
            }
        }
    }

    @Test
    fun `an insert without an answer is not repeated`() = withServer({
        StubResponse.failure(502, "bad_gateway", mapOf("Retry-After" to "0"))
    }) { server ->
        TerraScaleClient(url = server.url, token = "t", maxAttempts = 3).use { client ->
            val error = sdkError { client.things().insert(document) }
            assertTrue(error.outcomeUnknown)
            assertFalse(error.isRetryable)
            assertEquals(1, server.requests.size)
        }
    }

    @Test
    fun `a long Retry-After ends the call`() = withServer({
        StubResponse.failure(429, "rate_limited", mapOf("Retry-After" to "60"))
    }) { server ->
        TerraScaleClient(url = server.url, token = "t", maxAttempts = 3).use { client ->
            val error = sdkError { client.things().get("a") }
            assertTrue(error.isRateLimited)
            assertEquals(60, error.retryAfterSeconds)
            assertEquals(1, server.requests.size)
        }
    }

    @Test
    fun `a changed document fails the condition`() = withServer({ StubResponse.failure(412, "precondition_failed") }) { server ->
        TerraScaleClient(url = server.url, token = "t").use { client ->
            val condition = WriteConditionOptions(expectedUpdatedAt = "2026-01-01T00:00:00Z")
            val error = sdkError { client.things().upsert("a", document, condition) }
            assertTrue(error.isPreconditionFailed)
            assertContains(server.requests[0].path, "expectedUpdatedAt=")
        }
    }

    @Test
    fun `a page from a proxy and a broken answer are reported`() = withServer({ request ->
        if (request.path.endsWith("/html")) {
            StubResponse(500, mapOf("Content-Type" to "text/html"), "<html><title>Oops</title></html>")
        } else {
            StubResponse(body = "not json")
        }
    }) { server ->
        TerraScaleClient(url = server.url, token = "t").use { client ->
            val page = sdkError { client.things().get("html") }
            assertEquals("server_error", page.code)
            assertContains(page.message, "Oops")
            assertEquals(TerraScaleErrorKind.PARSE, sdkError { client.things().get("broken") }.kind)
        }
    }

    @Test
    fun `a slow server and a closed port are reported`() = withServer({ StubResponse(delayMs = 3_000) }) { server ->
        TerraScaleClient(url = server.url, token = "t", timeoutMs = 500, maxAttempts = 1).use { client ->
            assertEquals(TerraScaleErrorKind.TIMEOUT, sdkError { client.things().get("a") }.kind)
        }
        val gone = StubServer { StubResponse() }
        gone.close()
        TerraScaleClient(url = gone.url, token = "t", maxAttempts = 1).use { client ->
            assertEquals(TerraScaleErrorKind.NETWORK, sdkError { client.things().get("a") }.kind)
        }
    }

    @Test
    fun `an empty token is not sent`() = withServer({ StubResponse.document("a") }) { server ->
        TerraScaleClient(url = server.url, token = "t").use { client ->
            assertEquals("empty_token", sdkError { client.withToken("").things().get("a") }.code)
            assertEquals(0, server.requests.size)
        }
    }
}
