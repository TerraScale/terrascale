package tech.terrascale.sdk

import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.put
import kotlin.test.Test
import kotlin.test.assertEquals
import kotlin.test.assertNull

private const val HEADER = "x-terrascale-bookmark"

class BookmarkTest {
    private val document = buildJsonObject { put("n", 1) }
    private val writesAnswerBookmark = { request: StubRequest ->
        StubResponse.document("a", if (request.method == "PUT") "n1:5:100" else null)
    }

    @Test
    fun `the bookmark of a write is sent with the next read`() = withServer(writesAnswerBookmark) { server ->
        TerraScaleClient(url = server.url, token = "t").use { client ->
            client.things().upsert("a", document)
            assertEquals("n1:5:100", client.bookmark)
            client.things().get("a")
            assertEquals(listOf(null, "n1:5:100"), server.sent(HEADER))
        }
    }

    @Test
    fun `the bookmark of one database is not sent to another`() = withServer(writesAnswerBookmark) { server ->
        TerraScaleClient(url = server.url, token = "t").use { client ->
            client.things().upsert("a", document)
            client.things("other").get("a")
            assertNull(server.requests[1].headers[HEADER])
        }
    }

    @Test
    fun `an older bookmark does not replace a newer one`() = withServer({ request ->
        StubResponse.document("a", if (request.path.endsWith("/late")) "n1:4:90" else "n1:5:100")
    }) { server ->
        TerraScaleClient(url = server.url, token = "t").use { client ->
            client.things().upsert("a", document)
            client.things().upsert("late", document)
            assertEquals("n1:5:100", client.bookmark)
            client.things().get("a")
            assertEquals("n1:5:100", server.requests[2].headers[HEADER])
        }
    }

    @Test
    fun `a restored bookmark is sent until it is cleared`() = withServer({ StubResponse.document("a") }) { server ->
        TerraScaleClient(url = server.url, token = "t", bookmark = "n1:5:100").use { client ->
            assertEquals("n1:5:100", client.bookmark)
            client.things().get("a")
            client.setBookmark("n2:6:200")
            client.things().get("a")
            client.setBookmark(null)
            assertNull(client.bookmark)
            client.things().get("a")
            assertEquals(listOf("n1:5:100", "n2:6:200", null), server.sent(HEADER))
        }
    }

    @Test
    fun `another token starts without a bookmark`() = withServer({ StubResponse.document("a") }) { server ->
        TerraScaleClient(url = server.url, token = "t", bookmark = "n1:5:100").use { client ->
            assertNull(client.withToken("other").bookmark)
            client.setToken("other")
            assertNull(client.bookmark)
            client.things().get("a")
            assertNull(server.requests[0].headers[HEADER])
            assertEquals("Bearer other", server.requests[0].headers["authorization"])
        }
    }

    @Test
    fun `forwarding can be turned off and a given header wins`() = withServer({ StubResponse.document("a") }) { server ->
        TerraScaleClient(url = server.url, token = "t", bookmark = "n1:5:100", forwardBookmarks = false).use { it.things().get("a") }
        TerraScaleClient(url = server.url, token = "t", bookmark = "n1:5:100").use { client ->
            val own = RequestOptions(headers = mapOf("X-TerraScale-Bookmark" to "n9:1:1"))
            client.things().get("a", GetDocumentOptions(request = own))
        }
        assertEquals(listOf(null, "n9:1:1"), server.sent(HEADER))
    }
}
