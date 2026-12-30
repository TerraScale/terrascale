package tech.terrascale.sdk

import kotlinx.serialization.KSerializer
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.serializer

class DatabaseClient internal constructor(
    private val transport: TerraScaleTransport,
    val projectId: String?,
    val name: String,
) {
    val projectInferred: Boolean
        get() = projectId.isNullOrEmpty()

    suspend fun runTransaction(
        operations: List<JsonObject>,
        returnDocuments: Boolean = true,
        options: RequestOptions? = null,
    ): JsonObject {
        val body = buildJsonObject {
            put("operations", JsonArray(operations))
            if (!returnDocuments) put("returnDocuments", JsonPrimitive(false))
        }
        return transport.sendJson(
            method = "POST",
            path = buildScopedPath(projectId, "databases", name, "transactions"),
            bodyText = body.toString(),
            idempotent = false,
            options = options,
            deserializer = JsonObject.serializer(),
        )
    }

    fun collection(collectionName: String): CollectionHandle<JsonObject> {
        return CollectionHandle(
            transport = transport,
            projectId = projectId,
            database = name,
            name = collectionName,
            serializer = JsonObject.serializer(),
        )
    }

    fun <T> collection(collectionName: String, serializer: KSerializer<T>): CollectionHandle<T> {
        return CollectionHandle(
            transport = transport,
            projectId = projectId,
            database = name,
            name = collectionName,
            serializer = serializer,
        )
    }

    inline fun <reified T> typedCollection(collectionName: String): CollectionHandle<T> {
        return collection(collectionName, serializer<T>())
    }

    fun queue(queueName: String, autoBatch: Boolean = true): QueueHandle<JsonObject> {
        return QueueHandle(
            transport = transport,
            projectId = projectId,
            database = name,
            name = queueName,
            serializer = JsonObject.serializer(),
            autoBatch = autoBatch,
        )
    }

    fun <T> queue(queueName: String, serializer: KSerializer<T>, autoBatch: Boolean = true): QueueHandle<T> {
        return QueueHandle(
            transport = transport,
            projectId = projectId,
            database = name,
            name = queueName,
            serializer = serializer,
            autoBatch = autoBatch,
        )
    }

    inline fun <reified T> typedQueue(queueName: String, autoBatch: Boolean = true): QueueHandle<T> {
        return queue(queueName, serializer<T>(), autoBatch)
    }

    fun topic(topicName: String): TopicHandle<JsonObject> = topic(topicName, JsonObject.serializer())

    fun <T> topic(topicName: String, serializer: KSerializer<T>): TopicHandle<T> {
        return TopicHandle(
            transport = transport,
            projectId = projectId,
            database = name,
            name = topicName,
            serializer = serializer,
        )
    }

    inline fun <reified T> typedTopic(topicName: String): TopicHandle<T> {
        return topic(topicName, serializer<T>())
    }

    suspend fun listTopics(options: RequestOptions? = null): List<QueueTopic> {
        return listTopicsRequest(transport, projectId, name, options)
    }

    suspend fun exportQueues(options: RequestOptions? = null): StreamingHttpResponse =
        transport.openStream(
            method = "GET",
            path = buildScopedPath(projectId, "databases", name, "export", "queues"),
            bodyText = null,
            options = options,
            idleTimeoutMs = options?.timeoutMs,
            accept = "application/x-ndjson",
        )

    suspend fun importQueues(ndjson: ByteArray, options: RequestOptions? = null): QueueImportResult =
        transport.sendJsonBytes(
            method = "POST",
            path = buildScopedPath(projectId, "databases", name, "queues", "import"),
            bodyBytes = ndjson,
            options = options,
            deserializer = QueueImportResult.serializer(),
        )

    suspend fun listQueues(options: QueueListOptions? = null): QueueListResponse {
        return listQueuesRequest(transport, projectId, name, options)
    }

    suspend fun connectChannels(options: ChannelSocketOptions = ChannelSocketOptions()): ChannelSocket {
        return ChannelSocket.connect(transport, projectId, name, options)
    }

    suspend fun transaction(
        operations: List<TransactionOperation>,
        returnDocuments: Boolean = true,
        options: RequestOptions? = null,
    ): TransactionResponse {
        return runTransaction(transport, projectId, name, operations, returnDocuments, options)
    }
}
