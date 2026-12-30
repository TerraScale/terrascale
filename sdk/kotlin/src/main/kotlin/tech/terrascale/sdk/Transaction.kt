package tech.terrascale.sdk

import java.nio.charset.StandardCharsets

internal fun transactionBodyText(operations: List<TransactionOperation>, returnDocuments: Boolean): String {
    val sb = StringBuilder(operations.size * 160 + 64)
    sb.append("{\"operations\":[")
    for (i in operations.indices) {
        if (i > 0) {
            sb.append(',')
        }
        val op = operations[i]
        sb.append("{\"op\":\"").append(op.op.wireValue).append("\",\"collection\":")
        appendJsonString(sb, op.collection)
        if (op.id != null) {
            sb.append(",\"id\":")
            appendJsonString(sb, op.id)
        }
        if (op.data != null) {
            sb.append(",\"data\":")
            appendJsonElement(sb, op.data)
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
    return sb.append("],\"returnDocuments\":").append(returnDocuments).append('}').toString()
}

internal suspend fun runTransaction(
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
    return transport.sendJsonBytes(
        method = "POST",
        path = buildScopedPath(projectId, "databases", database, "transactions"),
        bodyBytes = transactionBodyText(operations, returnDocuments).toByteArray(StandardCharsets.UTF_8),
        idempotent = false,
        options = options,
        deserializer = TransactionResponse.serializer(),
    )
}
