package terrascale

import kotlinx.serialization.*
import kotlinx.serialization.json.*

@Serializable
data class JobsScheduleResult(
    val id: String,
    val dueAt: String,
    val deduplicated: Boolean
)

fun jobsSchedule(export: String, payload: JsonElement? = null, runAt: JsonElement? = null, delaySeconds: Double? = null, maxAttempts: Int? = null, dedupeKey: String? = null): JobsScheduleResult {
    val reply = call("ts_jobs", "schedule", buildJsonObject {
        put("export", wire.encodeToJsonElement(export))
        payload?.let { put("payload", wire.encodeToJsonElement(it)) }
        runAt?.let { put("runAt", wire.encodeToJsonElement(it)) }
        delaySeconds?.let { put("delaySeconds", wire.encodeToJsonElement(it)) }
        maxAttempts?.let { put("maxAttempts", wire.encodeToJsonElement(it)) }
        dedupeKey?.let { put("dedupeKey", wire.encodeToJsonElement(it)) }
    })
    return wire.decodeFromJsonElement(reply.meta)
}

@Serializable
data class JobsCancelResult(
    val id: String,
    val cancelled: Boolean,
    val alreadyCancelled: Boolean
)

fun jobsCancel(id: String): JobsCancelResult {
    val reply = call("ts_jobs", "cancel", buildJsonObject {
        put("id", wire.encodeToJsonElement(id))
    })
    return wire.decodeFromJsonElement(reply.meta)
}

@Serializable
data class JobsGetResult(
    val id: String,
    val export: String,
    val payload: JsonElement,
    val dueAt: String,
    val state: String,
    val attempts: Int,
    val maxAttempts: Int,
    val createdAt: String,
    val updatedAt: String,
    val dedupeKey: String? = null,
    val lastError: String? = null,
    val finishedAt: String? = null
)

fun jobsGet(id: String): JobsGetResult {
    val reply = call("ts_jobs", "get", buildJsonObject {
        put("id", wire.encodeToJsonElement(id))
    })
    return wire.decodeFromJsonElement(reply.meta)
}
