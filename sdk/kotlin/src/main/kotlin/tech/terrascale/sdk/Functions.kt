package tech.terrascale.sdk

import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonNull

internal suspend fun callFunctionRequest(
    transport: TerraScaleTransport,
    projectId: String?,
    function: String,
    handler: String,
    args: JsonElement?,
    environment: String?,
    idempotencyKey: String?,
    options: RequestOptions?,
): JsonElement {
    val path = buildScopedPath(projectId, "functions", function, "handlers", handler, "call")
    val query = if (!environment.isNullOrEmpty()) listOf("environment" to environment) else emptyList()
    val mergedHeaders = buildMap<String, String> {
        if (options?.headers != null) putAll(options.headers)
        if (!idempotencyKey.isNullOrEmpty()) put("Idempotency-Key", idempotencyKey)
    }
    val mergedOptions = if (options == null && mergedHeaders.isEmpty()) {
        null
    } else {
        RequestOptions(
            headers = mergedHeaders,
            timeoutMs = options?.timeoutMs,
            maxAttempts = options?.maxAttempts,
        )
    }
    return transport.sendJson(
        method = "POST",
        path = path,
        query = query,
        bodyText = transport.json.encodeToString(JsonElement.serializer(), args ?: JsonNull),
        options = mergedOptions,
        deserializer = JsonElement.serializer(),
    )
}
