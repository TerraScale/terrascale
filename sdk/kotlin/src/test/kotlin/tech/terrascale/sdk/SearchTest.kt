package tech.terrascale.sdk

import kotlin.test.Test
import kotlin.test.assertEquals
import kotlin.test.assertNull
import kotlin.test.assertTrue

class SearchTest {
    private val documents =
        """{"items":[{"id":"a","createdAt":"t","updatedAt":"t","data":{"n":1},"score":2.5},{"id":"b","createdAt":"t","updatedAt":"t","data":{}}],"total":2,"limit":20,"offset":0}"""

    @Test
    fun `a search uses the canonical GET, or a POST for a vector`() = withServer({ StubResponse(body = documents) }) { server ->
        TerraScaleClient(url = server.url, token = "t").use { client ->
            val things = client.things()
            val answer = things.search(
                "casa nova",
                SearchOptions(
                    where = Filter.eq("n", 1),
                    include = listOf(IncludeSpec("owner")),
                    select = listOf("n", "m"),
                    limit = 5,
                    offset = 2,
                    includeTotal = false,
                    match = SearchMatch.ANY,
                    languages = listOf(SearchLanguage.PT, SearchLanguage.EN),
                    scores = true,
                ),
            )
            assertEquals(2.5, answer.items[0].score)
            assertNull(answer.items[1].score)
            val path = "/databases/main/collections/things/search"
            assertEquals("GET", server.requests[0].method)
            assertEquals(
                "$path?include=owner&includeTotal=false&languages=pt%2Cen&limit=5&match=any&offset=2&q=casa%20nova&scores=true&select=n%2Cm&where=%7B%22field%22%3A%22n%22%2C%22op%22%3A%22Eq%22%2C%22value%22%3A1%7D",
                server.requests[0].path,
            )
            things.search("casa", SearchOptions(limit = 20, offset = 0, includeTotal = true, match = SearchMatch.ALL, scores = false))
            assertEquals("$path?q=casa", server.requests[1].path)
            things.search(
                "casa",
                SearchOptions(
                    match = SearchMatch.ANY,
                    languages = listOf(SearchLanguage.PT),
                    scores = true,
                    vector = SearchVector("embedding", listOf(1.0, 0.5)),
                ),
            )
            assertEquals("POST" to path, server.requests[2].method to server.requests[2].path)
            assertEquals(
                """{"query":"casa","match":"any","languages":["pt"],"scores":true,"vector":{"field":"embedding","vector":[1.0,0.5]}}""",
                server.requests[2].body,
            )
        }
    }

    @Test
    fun `searchIds returns ids with scores and accepts up to 1000`() = withServer({
        StubResponse(body = """{"items":[{"id":"a","score":1.25}],"total":1,"limit":1000,"offset":0}""")
    }) { server ->
        TerraScaleClient(url = server.url, token = "t").use { client ->
            val answer = client.things().searchIds("casa", SearchOptions(limit = 1000))
            assertEquals(SearchHits(listOf(SearchHit("a", 1.25)), 1, 1000, 0), answer)
            assertEquals("/databases/main/collections/things/search?idsOnly=true&limit=1000&q=casa", server.requests.single().path)
        }
    }

    @Test
    fun `a wrong search is refused before it is sent`() = withServer({ StubResponse() }) { server ->
        TerraScaleClient(url = server.url, token = "t").use { client ->
            val things = client.things()
            val refused = listOf(
                sdkError { things.search(" ") },
                sdkError { things.search("a", SearchOptions(limit = 201)) },
                sdkError { things.search("a", SearchOptions(offset = -1)) },
                sdkError { things.search("a", SearchOptions(vector = SearchVector("v", listOf(Double.NaN)))) },
                sdkError { things.searchIds("a", SearchOptions(limit = 1001)) },
                sdkError { things.searchIds("a", SearchOptions(select = listOf("n"))) },
                sdkError { things.searchIds("a", SearchOptions(include = listOf(IncludeSpec("owner")))) },
            )
            assertEquals(setOf("validation_error"), refused.map { it.code }.toSet())
            assertTrue(server.requests.isEmpty())
        }
    }
}
