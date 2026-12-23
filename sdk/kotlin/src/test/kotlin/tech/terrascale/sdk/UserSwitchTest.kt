package tech.terrascale.sdk

import kotlinx.coroutines.async
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.delay
import java.util.Base64
import kotlin.test.Test
import kotlin.test.assertEquals
import kotlin.test.assertNull
import kotlin.test.assertTrue

class UserSwitchTest {
    private val expires = System.currentTimeMillis() / 1000L + 3_600L

    private fun readToken(user: String): String {
        val claims = """{"p":"project-$user","s":"read","exp":$expires}"""
        return "v0.${Base64.getUrlEncoder().withoutPadding().encodeToString(claims.encodeToByteArray())}.$user"
    }

    private fun userOf(request: StubRequest): String? = request.headers["authorization"]?.takeLast(1)

    private fun answer(request: StubRequest, delayMs: Long = 0): StubResponse {
        val user = userOf(request) ?: return StubResponse.failure(401, "unauthorized")
        val document = StubResponse.document(user)
        return StubResponse(200, mapOf(READ_TOKEN_HEADER to readToken(user)), document.body, delayMs)
    }

    @Test
    fun `reads of one user share a read token`() = withServer(::answer) { server ->
        TerraScaleClient(url = server.url, tokenProvider = { "user-a" }).use { client ->
            repeat(3) { client.things().get("x") }
            assertEquals(listOf(false, true, true), server.sent("authorization").map { it!!.startsWith("Bearer v0.") })
        }
    }

    @Test
    fun `a provider that returns another user stops the read token of the first`() = withServer(::answer) { server ->
        var token: String? = "user-a"
        TerraScaleClient(url = server.url, tokenProvider = { token }).use { client ->
            repeat(2) { assertEquals("a", client.things().get("x").id) }
            token = "user-b"
            repeat(2) { assertEquals("b", client.things().get("x").id) }
            assertEquals("Bearer user-b", server.requests[2].headers["authorization"])
            token = null
            assertTrue(sdkError { client.things().get("x") }.isUnauthorized)
            assertNull(server.requests[4].headers["authorization"])
        }
    }

    @Test
    fun `a late answer to the first user leaves nothing for the second`() = withServer({ request ->
        answer(request, if (userOf(request) == "a") 1_000 else 0)
    }) { server ->
        var token = "user-a"
        TerraScaleClient(url = server.url, tokenProvider = { token }).use { client ->
            coroutineScope {
                val late = async { client.things().get("x") }
                delay(500)
                token = "user-b"
                assertEquals("b", client.things().get("x").id)
                assertEquals("a", late.await().id)
            }
            repeat(2) { assertEquals("b", client.things().get("x").id) }
        }
    }

    @Test
    fun `setToken and withToken do not keep the read token`() = withServer(::answer) { server ->
        TerraScaleClient(url = server.url, token = "user-a").use { client ->
            repeat(2) { assertEquals("a", client.things().get("x").id) }
            assertEquals("b", client.withToken("user-b").things().get("x").id)
            client.setToken("user-b")
            repeat(2) { assertEquals("b", client.things().get("x").id) }
            client.setToken(null)
            assertTrue(sdkError { client.things().get("x") }.isUnauthorized)
        }
    }
}
