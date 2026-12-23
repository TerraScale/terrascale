package tech.terrascale.sdk

import kotlinx.coroutines.async
import kotlinx.coroutines.awaitAll
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.delay
import java.util.concurrent.CopyOnWriteArrayList
import kotlin.test.Test
import kotlin.test.assertEquals
import kotlin.test.assertTrue

class TokenProviderTest {
    private val calls = CopyOnWriteArrayList<Boolean>()

    @Test
    fun `a refused token is refreshed once`() = withServer({ request ->
        if (request.headers["authorization"] == "Bearer new") StubResponse.document("a") else StubResponse.failure(401, "unauthorized")
    }) { server ->
        val provider = TokenProvider { request ->
            calls.add(request.refresh)
            if (request.refresh) "new" else "old"
        }
        TerraScaleClient(url = server.url, tokenProvider = provider).use { client ->
            assertEquals("a", client.things().get("a").id)
            assertEquals(listOf<String?>("Bearer old", "Bearer new"), server.sent("authorization"))
            assertEquals(listOf(false, true), calls.toList())
        }
    }

    @Test
    fun `a token that stays refused ends the call`() = withServer({ StubResponse.failure(401, "unauthorized") }) { server ->
        TerraScaleClient(url = server.url, tokenProvider = { if (it.refresh) "new" else "old" }).use { client ->
            assertTrue(sdkError { client.things().get("a") }.isUnauthorized)
            assertEquals(2, server.requests.size)
        }
    }

    @Test
    fun `calls at the same time share one token request`() = withServer({ StubResponse.document("a") }) { server ->
        val provider = TokenProvider { request ->
            calls.add(request.refresh)
            delay(1_000)
            "shared"
        }
        TerraScaleClient(url = server.url, tokenProvider = provider).use { client ->
            coroutineScope { List(5) { async { client.things().get("a") } }.awaitAll() }
            assertEquals(listOf(false), calls.toList())
            assertEquals(5, server.requests.size)
        }
    }

    @Test
    fun `a failing provider is reported as a missing token`() = withServer({ StubResponse.document("a") }) { server ->
        TerraScaleClient(url = server.url, tokenProvider = { throw IllegalStateException("offline") }, maxAttempts = 1).use { client ->
            assertEquals("token_unavailable", sdkError { client.things().get("a") }.code)
            assertEquals(0, server.requests.size)
        }
    }
}
