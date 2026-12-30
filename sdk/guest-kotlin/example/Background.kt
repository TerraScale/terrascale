import kotlinx.serialization.json.*
import terrascale.*

private fun record(kind: String, value: String): EventResult {
    dbInsert(collection = "notes", data = buildJsonObject {
        put("kind", kind)
        put("value", value)
    })
    return EventResult(ok = true)
}

fun main() = app {
    post("/enqueue") {
        val marker = JsonPrimitive(it.body.decodeToString())
        queuesSend(queue = "inbox", payload = marker)
        jobsSchedule(export = "on_job", payload = marker, delaySeconds = 1.0)
        text("scheduled")
    }
    onQueueMessage { event, _ -> record("queue", event.payload.jsonPrimitive.content) }
    onJob { event, _ -> record("job", event.payload.jsonPrimitive.content) }
    onCron { event, _ -> record("cron", event.name) }
    get("/deliveries") {
        text(dbQuery(collection = "notes").items.joinToString("\n") {
            it.data.getValue("kind").jsonPrimitive.content + ":" + it.data.getValue("value").jsonPrimitive.content
        })
    }
}
