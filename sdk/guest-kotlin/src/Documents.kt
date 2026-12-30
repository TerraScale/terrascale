package terrascale

import kotlinx.serialization.*
import kotlinx.serialization.json.*

data class Document<T>(val id: String, val createdAt: String, val updatedAt: String, val data: T)
data class Page<T>(val items: List<Document<T>>, val nextCursor: String?, val total: Int?)

class Filter private constructor(val json: JsonObject) {
    infix fun and(other: Filter) = combine("and", other)
    infix fun or(other: Filter) = combine("or", other)
    private fun combine(op: String, other: Filter) = Filter(buildJsonObject {
        put("op", op)
        put("children", JsonArray(listOf(json, other.json)))
    })
    companion object {
        fun compare(field: String, op: String, value: JsonElement) = Filter(buildJsonObject {
            put("field", field)
            put("op", op)
            put("value", value)
        })
        inline fun <reified T> eq(field: String, value: T) = compare(field, "eq", Json.encodeToJsonElement(value))
        inline fun <reified T> gt(field: String, value: T) = compare(field, "gt", Json.encodeToJsonElement(value))
        inline fun <reified T> lt(field: String, value: T) = compare(field, "lt", Json.encodeToJsonElement(value))
    }
}

class Collection<T>(private val name: String, private val codec: KSerializer<T>, private val database: String) {
    private fun DbInsertResult.document() = Document(id, createdAt, updatedAt, wire.decodeFromJsonElement(codec, data))
    private fun encode(value: T) = wire.encodeToJsonElement(codec, value).jsonObject
    fun get(id: String) = dbGet(database, name, id)?.document()
    fun getMany(ids: List<String>) = dbGetMany(database, name, ids).map { it?.document() }
    fun insert(value: T, id: String? = null) = dbInsert(database, name, id, encode(value)).document()
    fun upsert(id: String, value: T, expectedUpdatedAt: String? = null) =
        dbUpsert(database, name, id, encode(value), expectedUpdatedAt).document()
    fun update(id: String, patch: JsonObject, expectedUpdatedAt: String? = null) =
        dbUpdate(database, name, id, patch, expectedUpdatedAt = expectedUpdatedAt).document()
    fun delete(id: String, expectedUpdatedAt: String? = null) = dbDelete(database, name, id, expectedUpdatedAt).deleted
    fun query(where: Filter? = null, limit: Int? = null, cursor: String? = null) =
        dbQuery(database, name, where = where?.json, limit = limit, cursor = cursor).let { result ->
            Page(result.items.map { it.document() }, result.nextCursor, result.total)
        }
}

inline fun <reified T> collection(name: String, database: String = "main") = Collection(name, serializer<T>(), database)
