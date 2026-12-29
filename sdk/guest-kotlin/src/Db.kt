package terrascale

import kotlinx.serialization.*
import kotlinx.serialization.json.*

@Serializable
data class DbInsertResult(
    val id: String,
    val createdAt: String,
    val updatedAt: String,
    val data: JsonObject
)

fun dbInsert(database: String? = null, collection: String, id: String? = null, data: JsonObject): DbInsertResult {
    val reply = call("ts_db", "insert", buildJsonObject {
        database?.let { put("database", wire.encodeToJsonElement(it)) }
        put("collection", wire.encodeToJsonElement(collection))
        id?.let { put("id", wire.encodeToJsonElement(it)) }
        put("data", wire.encodeToJsonElement(data))
    })
    return wire.decodeFromJsonElement(reply.meta)
}

fun dbGet(database: String? = null, collection: String, id: String, select: List<String>? = null, include: List<JsonElement>? = null): DbInsertResult? {
    val reply = call("ts_db", "get", buildJsonObject {
        database?.let { put("database", wire.encodeToJsonElement(it)) }
        put("collection", wire.encodeToJsonElement(collection))
        put("id", wire.encodeToJsonElement(id))
        select?.let { put("select", wire.encodeToJsonElement(it)) }
        include?.let { put("include", wire.encodeToJsonElement(it)) }
    })
    return wire.decodeFromJsonElement(reply.meta)
}

fun dbGetMany(database: String? = null, collection: String, ids: List<String>, select: List<String>? = null, include: List<JsonElement>? = null): List<DbInsertResult?> {
    val reply = call("ts_db", "getMany", buildJsonObject {
        database?.let { put("database", wire.encodeToJsonElement(it)) }
        put("collection", wire.encodeToJsonElement(collection))
        put("ids", wire.encodeToJsonElement(ids))
        select?.let { put("select", wire.encodeToJsonElement(it)) }
        include?.let { put("include", wire.encodeToJsonElement(it)) }
    })
    return wire.decodeFromJsonElement(reply.meta)
}

@Serializable
data class DbQuerySortItem(
    val field: String,
    val direction: String? = null
)

@Serializable
data class DbQueryResult(
    val items: List<DbInsertResult>,
    val total: Int? = null,
    val limit: Int,
    val offset: Int,
    val nextCursor: String? = null
)

fun dbQuery(database: String? = null, collection: String, select: List<String>? = null, include: List<JsonElement>? = null, where: JsonObject? = null, sort: List<DbQuerySortItem>? = null, limit: Int? = null, offset: Int? = null, cursor: String? = null, total: Boolean? = null, includeTotal: Boolean? = null): DbQueryResult {
    val reply = call("ts_db", "query", buildJsonObject {
        database?.let { put("database", wire.encodeToJsonElement(it)) }
        put("collection", wire.encodeToJsonElement(collection))
        select?.let { put("select", wire.encodeToJsonElement(it)) }
        include?.let { put("include", wire.encodeToJsonElement(it)) }
        where?.let { put("where", wire.encodeToJsonElement(it)) }
        sort?.let { put("sort", wire.encodeToJsonElement(it)) }
        limit?.let { put("limit", wire.encodeToJsonElement(it)) }
        offset?.let { put("offset", wire.encodeToJsonElement(it)) }
        cursor?.let { put("cursor", wire.encodeToJsonElement(it)) }
        total?.let { put("total", wire.encodeToJsonElement(it)) }
        includeTotal?.let { put("includeTotal", wire.encodeToJsonElement(it)) }
    })
    return wire.decodeFromJsonElement(reply.meta)
}

fun dbSearch(database: String? = null, collection: String, query: String, select: List<String>? = null, include: List<JsonElement>? = null, where: JsonObject? = null, limit: Int? = null, offset: Int? = null, includeTotal: Boolean? = null): DbQueryResult {
    val reply = call("ts_db", "search", buildJsonObject {
        database?.let { put("database", wire.encodeToJsonElement(it)) }
        put("collection", wire.encodeToJsonElement(collection))
        put("query", wire.encodeToJsonElement(query))
        select?.let { put("select", wire.encodeToJsonElement(it)) }
        include?.let { put("include", wire.encodeToJsonElement(it)) }
        where?.let { put("where", wire.encodeToJsonElement(it)) }
        limit?.let { put("limit", wire.encodeToJsonElement(it)) }
        offset?.let { put("offset", wire.encodeToJsonElement(it)) }
        includeTotal?.let { put("includeTotal", wire.encodeToJsonElement(it)) }
    })
    return wire.decodeFromJsonElement(reply.meta)
}

@Serializable
data class DbAggregateMetricsItem(
    val function: String,
    val field: String? = null,
    val expr: JsonObject? = null,
    val `as`: String
)

@Serializable
data class DbAggregateResult(
    val rows: List<JsonObject>,
    val plan: JsonObject? = null,
    val nextCursor: String? = null
)

fun dbAggregate(database: String? = null, collection: String, where: JsonObject? = null, groupBy: List<JsonElement>? = null, metrics: List<DbAggregateMetricsItem>? = null, explain: Boolean? = null, numbers: String? = null, having: JsonObject? = null, sort: List<DbQuerySortItem>? = null, limit: Int? = null, cursor: String? = null): DbAggregateResult {
    val reply = call("ts_db", "aggregate", buildJsonObject {
        database?.let { put("database", wire.encodeToJsonElement(it)) }
        put("collection", wire.encodeToJsonElement(collection))
        where?.let { put("where", wire.encodeToJsonElement(it)) }
        groupBy?.let { put("groupBy", wire.encodeToJsonElement(it)) }
        metrics?.let { put("metrics", wire.encodeToJsonElement(it)) }
        explain?.let { put("explain", wire.encodeToJsonElement(it)) }
        numbers?.let { put("numbers", wire.encodeToJsonElement(it)) }
        having?.let { put("having", wire.encodeToJsonElement(it)) }
        sort?.let { put("sort", wire.encodeToJsonElement(it)) }
        limit?.let { put("limit", wire.encodeToJsonElement(it)) }
        cursor?.let { put("cursor", wire.encodeToJsonElement(it)) }
    })
    return wire.decodeFromJsonElement(reply.meta)
}

@Serializable
data class DbVectorSearchResultItemsItem(
    val id: String,
    val score: Double
)

@Serializable
data class DbVectorSearchResult(
    val items: List<DbVectorSearchResultItemsItem>
)

fun dbVectorSearch(database: String? = null, collection: String, field: String, vector: List<Double>, where: JsonObject? = null, limit: Int? = null): DbVectorSearchResult {
    val reply = call("ts_db", "vectorSearch", buildJsonObject {
        database?.let { put("database", wire.encodeToJsonElement(it)) }
        put("collection", wire.encodeToJsonElement(collection))
        put("field", wire.encodeToJsonElement(field))
        put("vector", wire.encodeToJsonElement(vector))
        where?.let { put("where", wire.encodeToJsonElement(it)) }
        limit?.let { put("limit", wire.encodeToJsonElement(it)) }
    })
    return wire.decodeFromJsonElement(reply.meta)
}

fun dbUpdate(database: String? = null, collection: String, id: String, data: JsonObject, replace: Boolean? = null, expectedUpdatedAt: String? = null): DbInsertResult {
    val reply = call("ts_db", "update", buildJsonObject {
        database?.let { put("database", wire.encodeToJsonElement(it)) }
        put("collection", wire.encodeToJsonElement(collection))
        put("id", wire.encodeToJsonElement(id))
        put("data", wire.encodeToJsonElement(data))
        replace?.let { put("replace", wire.encodeToJsonElement(it)) }
        expectedUpdatedAt?.let { put("expectedUpdatedAt", wire.encodeToJsonElement(it)) }
    })
    return wire.decodeFromJsonElement(reply.meta)
}

fun dbUpsert(database: String? = null, collection: String, id: String, data: JsonObject, expectedUpdatedAt: String? = null): DbInsertResult {
    val reply = call("ts_db", "upsert", buildJsonObject {
        database?.let { put("database", wire.encodeToJsonElement(it)) }
        put("collection", wire.encodeToJsonElement(collection))
        put("id", wire.encodeToJsonElement(id))
        put("data", wire.encodeToJsonElement(data))
        expectedUpdatedAt?.let { put("expectedUpdatedAt", wire.encodeToJsonElement(it)) }
    })
    return wire.decodeFromJsonElement(reply.meta)
}

@Serializable
data class DbDeleteResult(
    val deleted: Boolean
)

fun dbDelete(database: String? = null, collection: String, id: String, expectedUpdatedAt: String? = null): DbDeleteResult {
    val reply = call("ts_db", "delete", buildJsonObject {
        database?.let { put("database", wire.encodeToJsonElement(it)) }
        put("collection", wire.encodeToJsonElement(collection))
        put("id", wire.encodeToJsonElement(id))
        expectedUpdatedAt?.let { put("expectedUpdatedAt", wire.encodeToJsonElement(it)) }
    })
    return wire.decodeFromJsonElement(reply.meta)
}

@Serializable
data class DbBulkInsertResult(
    val count: Int,
    val ids: List<String>
)

fun dbBulkInsert(database: String? = null, collection: String, items: List<JsonObject>): DbBulkInsertResult {
    val reply = call("ts_db", "bulkInsert", buildJsonObject {
        database?.let { put("database", wire.encodeToJsonElement(it)) }
        put("collection", wire.encodeToJsonElement(collection))
        put("items", wire.encodeToJsonElement(items))
    })
    return wire.decodeFromJsonElement(reply.meta)
}

@Serializable
data class DbBulkUpdateResult(
    val count: Int
)

fun dbBulkUpdate(database: String? = null, collection: String, where: JsonObject, data: JsonObject): DbBulkUpdateResult {
    val reply = call("ts_db", "bulkUpdate", buildJsonObject {
        database?.let { put("database", wire.encodeToJsonElement(it)) }
        put("collection", wire.encodeToJsonElement(collection))
        put("where", wire.encodeToJsonElement(where))
        put("data", wire.encodeToJsonElement(data))
    })
    return wire.decodeFromJsonElement(reply.meta)
}

fun dbBulkDelete(database: String? = null, collection: String, where: JsonObject): DbBulkUpdateResult {
    val reply = call("ts_db", "bulkDelete", buildJsonObject {
        database?.let { put("database", wire.encodeToJsonElement(it)) }
        put("collection", wire.encodeToJsonElement(collection))
        put("where", wire.encodeToJsonElement(where))
    })
    return wire.decodeFromJsonElement(reply.meta)
}

@Serializable
data class DbTransactionOperationsItem(
    val op: String,
    val collection: String,
    val id: String? = null,
    val data: JsonObject? = null,
    val expectedUpdatedAt: String? = null,
    val ifUpdatedAt: String? = null,
    val ifExists: Boolean? = null
)

@Serializable
data class DbTransactionResultResultsItem(
    val op: String,
    val collection: String,
    val id: String,
    val missing: Boolean? = null,
    val updatedAt: String? = null,
    val document: DbInsertResult? = null
)

@Serializable
data class DbTransactionResult(
    val results: List<DbTransactionResultResultsItem>
)

fun dbTransaction(database: String? = null, operations: List<DbTransactionOperationsItem>, returnDocuments: Boolean? = null): DbTransactionResult {
    val reply = call("ts_db", "transaction", buildJsonObject {
        database?.let { put("database", wire.encodeToJsonElement(it)) }
        put("operations", wire.encodeToJsonElement(operations))
        returnDocuments?.let { put("returnDocuments", wire.encodeToJsonElement(it)) }
    })
    return wire.decodeFromJsonElement(reply.meta)
}

@Serializable
data class DbTenantResult(
    val tenantId: String,
    val externalId: String,
    val database: String
)

fun dbTenant(database: String? = null, externalId: String? = null): DbTenantResult {
    val reply = call("ts_db", "tenant", buildJsonObject {
        database?.let { put("database", wire.encodeToJsonElement(it)) }
        externalId?.let { put("externalId", wire.encodeToJsonElement(it)) }
    })
    return wire.decodeFromJsonElement(reply.meta)
}
