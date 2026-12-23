package tech.terrascale.sdk

import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import kotlin.test.Test
import kotlin.test.assertEquals
import kotlin.test.assertNull
import kotlin.test.assertTrue

class AggregateTest {
    private val plan = """"plan":{"access":"indexSearch","index":"by_location","covering":true,"sorted":false,"warning":null,"summary":"s"}"""

    private val exact = AggregateOptions(
        where = Filter.inGroups(
            listOf("location", "variant"),
            listOf(
                listOf(JsonPrimitive("north"), JsonPrimitive("red")),
                listOf(JsonPrimitive("south"), JsonPrimitive("blue")),
            ),
        ),
        groupBy = listOf("location"),
        metrics = listOf(AggregateMetric("quantity", AggregateFunction.SUM, "quantity")),
        explain = true,
        numbers = AggregateNumbers.TEXT,
    )

    private fun aggregating(body: String, block: suspend (StubServer, CollectionHandle<JsonObject>) -> Unit) =
        withServer({ StubResponse(body = body) }) { server ->
            TerraScaleClient(url = server.url, token = "t").use { block(server, it.db("main").collection("sales")) }
        }

    @Test
    fun `count, sum and average of groups`() = aggregating(
        """{"rows":[{"region":"eu","n":2,"total":30,"mean":15.5},{"region":"us","n":3,"total":18,"mean":6}]}""",
    ) { server, sales ->
        val answer = sales.aggregate(
            AggregateOptions(
                where = Filter.gt("amount", 1),
                groupBy = listOf("region"),
                metrics = listOf(
                    AggregateMetric("n", AggregateFunction.COUNT),
                    AggregateMetric("total", AggregateFunction.SUM, "amount"),
                    AggregateMetric("mean", AggregateFunction.AVG, "amount"),
                ),
            ),
        )
        assertEquals(listOf("eu", "us").map(::JsonPrimitive), answer.rows.map { it["region"] })
        assertEquals(listOf(30, 18).map(::JsonPrimitive), answer.rows.map { it["total"] })
        assertEquals(JsonPrimitive(15.5), answer.rows[0]["mean"])
        assertNull(answer.plan)
        val request = server.requests[0]
        assertEquals("POST", request.method)
        assertEquals("/databases/main/collections/sales/aggregate", request.path)
        assertEquals(setOf("where", "groupBy", "metrics"), request.json.keys)
        assertEquals(JsonArray(listOf(JsonPrimitive("region"))), request.json["groupBy"])
        assertEquals(
            Json.parseToJsonElement(
                """[{"as":"n","function":"Count"},{"as":"total","function":"Sum","field":"amount"},{"as":"mean","function":"Avg","field":"amount"}]""",
            ),
            request.json["metrics"],
        )
    }

    @Test
    fun `an exact explained aggregate sends its groups and reads text and plan`() = withServer({
        StubResponse(body = """{"rows":[{"location":"north","quantity":"9007199254740995"}],"numbers":"Text",$plan}""")
    }) { server ->
        TerraScaleClient(url = server.url, token = "t").use { client ->
            val answer = client.things().aggregate(exact)
            assertEquals("9007199254740995", answer.rows.single()["quantity"]?.jsonPrimitive?.content)
            assertEquals(AggregateNumbers.TEXT, answer.numbers)
            assertEquals("by_location", answer.plan?.index)
            val sent = server.requests.single()
            assertEquals("/databases/main/collections/things/aggregate", sent.path)
            val filter = sent.json["where"]!!.jsonObject
            assertEquals("In", filter["op"]?.jsonPrimitive?.content)
            assertEquals(listOf("location", "variant"), filter["fields"]!!.jsonArray.map { it.jsonPrimitive.content })
            assertEquals("""[["north","red"],["south","blue"]]""", filter["value"].toString())
            assertEquals("true", sent.json["explain"]?.jsonPrimitive?.content)
            assertEquals("Text", sent.json["numbers"]?.jsonPrimitive?.content)
        }
    }

    @Test
    fun `an answer from a server that ignored the options is refused`() = withServer({
        StubResponse(body = """{"rows":[{"quantity":9007199254740996}]}""")
    }) { server ->
        TerraScaleClient(url = server.url, token = "t").use { client ->
            val numbers = sdkError { client.things().aggregate(AggregateOptions(numbers = AggregateNumbers.TEXT)) }
            assertEquals(TerraScaleErrorKind.PARSE, numbers.kind)
            assertEquals("aggregate_option_ignored", numbers.code)
            val explain = sdkError { client.things().aggregate(AggregateOptions(explain = true)) }
            assertEquals("aggregate_option_ignored", explain.code)
            val plain = client.things().aggregate()
            assertEquals(1, plain.rows.size)
            assertNull(plain.plan)
            assertTrue(server.requests[2].json.isEmpty())
        }
    }

    @Test
    fun `an unknown numbers value does not fail the answer`() = withServer({
        StubResponse(body = """{"rows":[{"n":1}],"numbers":"Decimal"}""")
    }) { server ->
        TerraScaleClient(url = server.url, token = "t").use { client ->
            val answer = client.things().aggregate()
            assertNull(answer.numbers)
            assertEquals(1, answer.rows.size)
            val refused = sdkError { client.things().aggregate(AggregateOptions(numbers = AggregateNumbers.TEXT)) }
            assertEquals("aggregate_option_ignored", refused.code)
        }
    }

    @Test
    fun `a refused aggregate keeps its code`() = withServer({ StubResponse.failure(400, "validation_error") }) { server ->
        TerraScaleClient(url = server.url, token = "t").use { client ->
            val withoutField = AggregateOptions(metrics = listOf(AggregateMetric("x", AggregateFunction.SUM)))
            val error = sdkError { client.things().aggregate(withoutField) }
            assertTrue(error.isValidation)
            assertEquals("validation_error", error.code)
        }
    }
}
