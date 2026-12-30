package tech.terrascale.sdk

import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.jsonObject
import kotlin.test.Test
import kotlin.test.assertEquals
import kotlin.test.assertNull
import kotlin.test.assertTrue

class TransactionTest {
    private val version = "2026-12-30T11:00:00.1234567Z"

    @Test
    fun `a check and the conditions go out as they are and the results are read`() = withServer({
        StubResponse(
            body = """{"results":[{"op":"Check","collection":"rules","id":"tax","document":null},{"op":"Update","collection":"orders","id":"o1","updatedAt":"$version"},{"op":"Delete","collection":"orders","id":"o2","missing":true}]}""",
        )
    }) { server ->
        TerraScaleClient(url = server.url, token = "t").use { client ->
            val answer = client.db("main").transaction(
                listOf(
                    TransactionOperation.check("rules", "tax", version),
                    TransactionOperation(
                        TransactionOpKind.UPDATE,
                        "orders",
                        "o1",
                        JsonObject(mapOf("n" to JsonPrimitive(1))),
                        ifUpdatedAt = version,
                    ),
                    TransactionOperation(TransactionOpKind.DELETE, "orders", "o2", ifExists = true),
                ),
                returnDocuments = false,
            )
            assertEquals("/databases/main/transactions", server.requests.single().path)
            assertEquals(
                """{"operations":[{"op":"Check","collection":"rules","id":"tax","ifUpdatedAt":"$version"},{"op":"Update","collection":"orders","id":"o1","data":{"n":1},"ifUpdatedAt":"$version"},{"op":"Delete","collection":"orders","id":"o2","ifExists":true}],"returnDocuments":false}""",
                server.requests.single().body,
            )
            assertEquals(TransactionResultItem("Check", "rules", "tax"), answer.results[0])
            assertEquals(version, answer.results[1].updatedAt)
            assertNull(answer.results[1].document)
            assertTrue(answer.results[2].missing)
        }
    }

    @Test
    fun `a changed document names the operation that failed`() = withServer({
        StubResponse(
            status = 412,
            body = """{"code":"precondition_failed","message":"m","operation":{"index":1,"collection":"rules","id":"tax"}}""",
        )
    }) { server ->
        TerraScaleClient(url = server.url, token = "t").use { client ->
            val error = sdkError { client.db("main").transaction(listOf(TransactionOperation.check("rules", "tax", version))) }
            assertTrue(error.isPreconditionFailed)
            assertEquals(ErrorOperation(1, "rules", "tax"), error.operation)
        }
    }

    @Test
    fun `documents keep their text and numbers, and a value that is no number is refused`() = withServer({
        StubResponse.document("a")
    }) { server ->
        TerraScaleClient(url = server.url, token = "t").use { client ->
            val body = """{"text":"é \"q\" \\ \n \u0001 😀","exact":12345678901234567890.123456789,"list":[1,null,true,{"a":[]}]}"""
            client.things().insert(Json.parseToJsonElement(body).jsonObject)
            assertEquals(body, server.requests.single().body)
            val broken = JsonObject(mapOf("n" to JsonPrimitive(Double.NaN)))
            val refused = listOf(
                sdkError { client.things().insert(broken) },
                sdkError { client.db("main").transaction(listOf(TransactionOperation(TransactionOpKind.CREATE, "a", data = broken))) },
            )
            assertEquals(setOf("invalid_document"), refused.map { it.code }.toSet())
            assertEquals(1, server.requests.size)
        }
    }

    @Test
    fun `a check without an id or a version is refused before it is sent`() = withServer({ StubResponse() }) { server ->
        val refused = listOf(
            sdkError { TransactionOperation.check("rules", "", version) },
            sdkError { TransactionOperation.check("rules", "tax", "") },
            sdkError { TransactionOperation(TransactionOpKind.CHECK, "rules", "tax") },
        )
        assertEquals(setOf(TerraScaleErrorKind.INVALID to "validation_error"), refused.map { it.kind to it.code }.toSet())
        assertTrue(server.requests.isEmpty())
    }
}
