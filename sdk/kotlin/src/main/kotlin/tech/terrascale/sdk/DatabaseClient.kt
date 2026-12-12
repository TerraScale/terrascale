package tech.terrascale.sdk

import kotlinx.serialization.KSerializer
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.serializer

class DatabaseClient internal constructor(
    private val transport: TerraScaleTransport,
    val projectId: String?,
    val name: String,
) {
    val projectInferred: Boolean
        get() = projectId.isNullOrEmpty()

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
}
