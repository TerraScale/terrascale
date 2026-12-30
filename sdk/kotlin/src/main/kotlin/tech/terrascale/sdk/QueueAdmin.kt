package tech.terrascale.sdk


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
