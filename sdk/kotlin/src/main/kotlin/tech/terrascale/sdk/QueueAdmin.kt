package tech.terrascale.sdk

import kotlinx.serialization.json.JsonElement
import java.nio.charset.StandardCharsets

internal suspend fun listQueuesRequest(
    transport: TerraScaleTransport,
    projectId: String?,
    database: String,
    options: QueueListOptions?,
): QueueListResponse {
    requireIntInRange("limit", options?.limit, 1, MAX_QUEUE_RECEIVE)
    val query = ArrayList<Pair<String, String>>(2)
    if (options?.limit != null) {
        query.add("limit" to options.limit.toString())
    }
    if (!options?.cursor.isNullOrEmpty()) {
        query.add("cursor" to options!!.cursor!!)
    }
    val path = buildScopedPath(projectId, "databases", database, "queues")
    return transport.sendJson(
        method = "GET",
        path = path,
        query = query,
        options = options?.request,
        deserializer = QueueListResponse.serializer(),
    )
}

internal suspend fun listProjectQueuesRequest(
    transport: TerraScaleTransport,
    projectId: String?,
    options: ProjectQueueListOptions?,
): ProjectQueuesResponse {
    requireIntInRange("limit", options?.limit, 1, MAX_QUEUE_RECEIVE)
    val query = ArrayList<Pair<String, String>>(5)
    if (options?.limit != null) {
        query.add("limit" to options.limit.toString())
    }
    if (!options?.cursor.isNullOrEmpty()) {
        query.add("cursor" to options!!.cursor!!)
    }
    if (!options?.database.isNullOrEmpty()) {
        query.add("database" to options!!.database!!)
    }
    if (!options?.search.isNullOrEmpty()) {
        query.add("search" to options!!.search!!)
    }
    if (options?.sort != null) {
        query.add("sort" to options.sort.wireValue)
    }
    val path = buildScopedPath(projectId, "queues")
    return transport.sendJson(
        method = "GET",
        path = path,
        query = query,
        options = options?.request,
        deserializer = ProjectQueuesResponse.serializer(),
    )
}

internal suspend fun getProjectQueueMetricsRequest(
    transport: TerraScaleTransport,
    projectId: String?,
    range: String,
    database: String?,
    options: RequestOptions?,
): ProjectQueueMetricsResponse {
    if (range.isBlank()) {
        throw queueInvalid("range must not be empty.")
    }
    val query = ArrayList<Pair<String, String>>(2)
    query.add("range" to range)
    if (!database.isNullOrEmpty()) {
        query.add("database" to database)
    }
    val path = buildScopedPath(projectId, "queue-metrics")
    return transport.sendJson(
        method = "GET",
        path = path,
        query = query,
        options = options,
        deserializer = ProjectQueueMetricsResponse.serializer(),
    )
}

internal suspend fun executeTransactionRequest(
    transport: TerraScaleTransport,
    projectId: String?,
    database: String,
    operations: List<TransactionOperation>,
    returnDocuments: Boolean,
    options: RequestOptions?,
): TransactionResponse {
    if (operations.isEmpty()) {
        throw queueInvalid("Transaction operations must not be empty.")
    }
    val sb = StringBuilder(operations.size * 80 + 32)
    sb.append("{\"operations\":[")
    for (i in operations.indices) {
        if (i > 0) sb.append(',')
        val op = operations[i]
        sb.append("{\"op\":")
        appendJsonString(sb, op.op.wireValue)
        sb.append(",\"collection\":")
        appendJsonString(sb, op.collection)
        if (op.id != null) {
            sb.append(",\"id\":")
            appendJsonString(sb, op.id)
        }
        if (op.data != null) {
            sb.append(",\"data\":")
            sb.append(transport.json.encodeToString(JsonElement.serializer(), op.data))
        }
        if (op.ifExists) {
            sb.append(",\"ifExists\":true")
        }
        if (op.ifUpdatedAt != null) {
            sb.append(",\"ifUpdatedAt\":")
            appendJsonString(sb, op.ifUpdatedAt)
        }
        sb.append('}')
    }
    sb.append("],\"returnDocuments\":").append(returnDocuments).append('}')
    val path = buildScopedPath(projectId, "databases", database, "transactions")
    return transport.sendJsonBytes(
        method = "POST",
        path = path,
        bodyBytes = sb.toString().toByteArray(StandardCharsets.UTF_8),
        idempotent = false,
        options = options,
        deserializer = TransactionResponse.serializer(),
    )
}
