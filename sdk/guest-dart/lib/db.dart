part of 'terrascale.dart';

final class DbInsertResult {
  final String id;
  final String createdAt;
  final String updatedAt;
  final Json data;
  const DbInsertResult({required this.id, required this.createdAt, required this.updatedAt, required this.data});
  factory DbInsertResult.fromJson(Json data) => DbInsertResult(
    id: data["id"] as String,
    createdAt: data["createdAt"] as String,
    updatedAt: data["updatedAt"] as String,
    data: data["data"] as Json
  );
  Json toJson() => {"id": id, "createdAt": createdAt, "updatedAt": updatedAt, "data": data};
}

DbInsertResult dbInsert({String? database, required String collection, String? id, required Json data}) {
  final reply = hostCall("ts_db", "insert", {if (database != null) "database": database, "collection": collection, if (id != null) "id": id, "data": data});
  return DbInsertResult.fromJson(reply.meta as Json);
}

DbInsertResult? dbGet({String? database, required String collection, required String id, List<String>? select, List<Object?>? include}) {
  final reply = hostCall("ts_db", "get", {if (database != null) "database": database, "collection": collection, "id": id, if (select != null) "select": select, if (include != null) "include": include});
  return reply.meta == null ? null : DbInsertResult.fromJson(reply.meta as Json);
}

List<DbInsertResult?> dbGetMany({String? database, required String collection, required List<String> ids, List<String>? select, List<Object?>? include}) {
  final reply = hostCall("ts_db", "getMany", {if (database != null) "database": database, "collection": collection, "ids": ids, if (select != null) "select": select, if (include != null) "include": include});
  return (reply.meta as List).map((e) => e == null ? null : DbInsertResult.fromJson(e as Json)).toList();
}

final class DbQuerySortItem {
  final String field;
  final String? direction;
  const DbQuerySortItem({required this.field, this.direction});
  factory DbQuerySortItem.fromJson(Json data) => DbQuerySortItem(
    field: data["field"] as String,
    direction: data["direction"] == null ? null : data["direction"] as String
  );
  Json toJson() => {"field": field, if (direction != null) "direction": direction};
}

final class DbQueryResult {
  final List<DbInsertResult> items;
  final int? total;
  final int limit;
  final int offset;
  final String? nextCursor;
  const DbQueryResult({required this.items, this.total, required this.limit, required this.offset, this.nextCursor});
  factory DbQueryResult.fromJson(Json data) => DbQueryResult(
    items: (data["items"] as List).map((e) => DbInsertResult.fromJson(e as Json)).toList(),
    total: data["total"] == null ? null : data["total"] as int,
    limit: data["limit"] as int,
    offset: data["offset"] as int,
    nextCursor: data["nextCursor"] == null ? null : data["nextCursor"] as String
  );
  Json toJson() => {"items": items, if (total != null) "total": total, "limit": limit, "offset": offset, if (nextCursor != null) "nextCursor": nextCursor};
}

DbQueryResult dbQuery({String? database, required String collection, List<String>? select, List<Object?>? include, Json? where, List<DbQuerySortItem>? sort, int? limit, int? offset, String? cursor, bool? total, bool? includeTotal}) {
  final reply = hostCall("ts_db", "query", {if (database != null) "database": database, "collection": collection, if (select != null) "select": select, if (include != null) "include": include, if (where != null) "where": where, if (sort != null) "sort": sort, if (limit != null) "limit": limit, if (offset != null) "offset": offset, if (cursor != null) "cursor": cursor, if (total != null) "total": total, if (includeTotal != null) "includeTotal": includeTotal});
  return DbQueryResult.fromJson(reply.meta as Json);
}

DbQueryResult dbSearch({String? database, required String collection, required String query, List<String>? select, List<Object?>? include, Json? where, int? limit, int? offset, bool? includeTotal}) {
  final reply = hostCall("ts_db", "search", {if (database != null) "database": database, "collection": collection, "query": query, if (select != null) "select": select, if (include != null) "include": include, if (where != null) "where": where, if (limit != null) "limit": limit, if (offset != null) "offset": offset, if (includeTotal != null) "includeTotal": includeTotal});
  return DbQueryResult.fromJson(reply.meta as Json);
}

final class DbAggregateMetricsItem {
  final String function;
  final String? field;
  final Json? expr;
  final String as;
  const DbAggregateMetricsItem({required this.function, this.field, this.expr, required this.as});
  factory DbAggregateMetricsItem.fromJson(Json data) => DbAggregateMetricsItem(
    function: data["function"] as String,
    field: data["field"] == null ? null : data["field"] as String,
    expr: data["expr"] == null ? null : data["expr"] as Json,
    as: data["as"] as String
  );
  Json toJson() => {"function": function, if (field != null) "field": field, if (expr != null) "expr": expr, "as": as};
}

final class DbAggregateResult {
  final List<Json> rows;
  final Json? plan;
  final String? nextCursor;
  const DbAggregateResult({required this.rows, this.plan, this.nextCursor});
  factory DbAggregateResult.fromJson(Json data) => DbAggregateResult(
    rows: (data["rows"] as List).map((e) => e as Json).toList(),
    plan: data["plan"] == null ? null : data["plan"] as Json,
    nextCursor: data["nextCursor"] == null ? null : data["nextCursor"] as String
  );
  Json toJson() => {"rows": rows, if (plan != null) "plan": plan, if (nextCursor != null) "nextCursor": nextCursor};
}

DbAggregateResult dbAggregate({String? database, required String collection, Json? where, List<Object?>? groupBy, List<DbAggregateMetricsItem>? metrics, bool? explain, String? numbers, Json? having, List<DbQuerySortItem>? sort, int? limit, String? cursor}) {
  final reply = hostCall("ts_db", "aggregate", {if (database != null) "database": database, "collection": collection, if (where != null) "where": where, if (groupBy != null) "groupBy": groupBy, if (metrics != null) "metrics": metrics, if (explain != null) "explain": explain, if (numbers != null) "numbers": numbers, if (having != null) "having": having, if (sort != null) "sort": sort, if (limit != null) "limit": limit, if (cursor != null) "cursor": cursor});
  return DbAggregateResult.fromJson(reply.meta as Json);
}

final class DbVectorSearchResultItemsItem {
  final String id;
  final num score;
  const DbVectorSearchResultItemsItem({required this.id, required this.score});
  factory DbVectorSearchResultItemsItem.fromJson(Json data) => DbVectorSearchResultItemsItem(
    id: data["id"] as String,
    score: data["score"] as num
  );
  Json toJson() => {"id": id, "score": score};
}

final class DbVectorSearchResult {
  final List<DbVectorSearchResultItemsItem> items;
  const DbVectorSearchResult({required this.items});
  factory DbVectorSearchResult.fromJson(Json data) => DbVectorSearchResult(
    items: (data["items"] as List).map((e) => DbVectorSearchResultItemsItem.fromJson(e as Json)).toList()
  );
  Json toJson() => {"items": items};
}

DbVectorSearchResult dbVectorSearch({String? database, required String collection, required String field, required List<num> vector, Json? where, int? limit}) {
  final reply = hostCall("ts_db", "vectorSearch", {if (database != null) "database": database, "collection": collection, "field": field, "vector": vector, if (where != null) "where": where, if (limit != null) "limit": limit});
  return DbVectorSearchResult.fromJson(reply.meta as Json);
}

DbInsertResult dbUpdate({String? database, required String collection, required String id, required Json data, bool? replace, String? expectedUpdatedAt}) {
  final reply = hostCall("ts_db", "update", {if (database != null) "database": database, "collection": collection, "id": id, "data": data, if (replace != null) "replace": replace, if (expectedUpdatedAt != null) "expectedUpdatedAt": expectedUpdatedAt});
  return DbInsertResult.fromJson(reply.meta as Json);
}

DbInsertResult dbUpsert({String? database, required String collection, required String id, required Json data, String? expectedUpdatedAt}) {
  final reply = hostCall("ts_db", "upsert", {if (database != null) "database": database, "collection": collection, "id": id, "data": data, if (expectedUpdatedAt != null) "expectedUpdatedAt": expectedUpdatedAt});
  return DbInsertResult.fromJson(reply.meta as Json);
}

final class DbDeleteResult {
  final bool deleted;
  const DbDeleteResult({required this.deleted});
  factory DbDeleteResult.fromJson(Json data) => DbDeleteResult(
    deleted: data["deleted"] as bool
  );
  Json toJson() => {"deleted": deleted};
}

DbDeleteResult dbDelete({String? database, required String collection, required String id, String? expectedUpdatedAt}) {
  final reply = hostCall("ts_db", "delete", {if (database != null) "database": database, "collection": collection, "id": id, if (expectedUpdatedAt != null) "expectedUpdatedAt": expectedUpdatedAt});
  return DbDeleteResult.fromJson(reply.meta as Json);
}

final class DbBulkInsertResult {
  final int count;
  final List<String> ids;
  const DbBulkInsertResult({required this.count, required this.ids});
  factory DbBulkInsertResult.fromJson(Json data) => DbBulkInsertResult(
    count: data["count"] as int,
    ids: (data["ids"] as List).map((e) => e as String).toList()
  );
  Json toJson() => {"count": count, "ids": ids};
}

DbBulkInsertResult dbBulkInsert({String? database, required String collection, required List<Json> items}) {
  final reply = hostCall("ts_db", "bulkInsert", {if (database != null) "database": database, "collection": collection, "items": items});
  return DbBulkInsertResult.fromJson(reply.meta as Json);
}

final class DbBulkUpdateResult {
  final int count;
  const DbBulkUpdateResult({required this.count});
  factory DbBulkUpdateResult.fromJson(Json data) => DbBulkUpdateResult(
    count: data["count"] as int
  );
  Json toJson() => {"count": count};
}

DbBulkUpdateResult dbBulkUpdate({String? database, required String collection, required Json where, required Json data}) {
  final reply = hostCall("ts_db", "bulkUpdate", {if (database != null) "database": database, "collection": collection, "where": where, "data": data});
  return DbBulkUpdateResult.fromJson(reply.meta as Json);
}

DbBulkUpdateResult dbBulkDelete({String? database, required String collection, required Json where}) {
  final reply = hostCall("ts_db", "bulkDelete", {if (database != null) "database": database, "collection": collection, "where": where});
  return DbBulkUpdateResult.fromJson(reply.meta as Json);
}

final class DbTransactionOperationsItem {
  final String op;
  final String collection;
  final String? id;
  final Json? data;
  final String? expectedUpdatedAt;
  final String? ifUpdatedAt;
  final bool? ifExists;
  const DbTransactionOperationsItem({required this.op, required this.collection, this.id, this.data, this.expectedUpdatedAt, this.ifUpdatedAt, this.ifExists});
  factory DbTransactionOperationsItem.fromJson(Json data) => DbTransactionOperationsItem(
    op: data["op"] as String,
    collection: data["collection"] as String,
    id: data["id"] == null ? null : data["id"] as String,
    data: data["data"] == null ? null : data["data"] as Json,
    expectedUpdatedAt: data["expectedUpdatedAt"] == null ? null : data["expectedUpdatedAt"] as String,
    ifUpdatedAt: data["ifUpdatedAt"] == null ? null : data["ifUpdatedAt"] as String,
    ifExists: data["ifExists"] == null ? null : data["ifExists"] as bool
  );
  Json toJson() => {"op": op, "collection": collection, if (id != null) "id": id, if (data != null) "data": data, if (expectedUpdatedAt != null) "expectedUpdatedAt": expectedUpdatedAt, if (ifUpdatedAt != null) "ifUpdatedAt": ifUpdatedAt, if (ifExists != null) "ifExists": ifExists};
}

final class DbTransactionResultResultsItem {
  final String op;
  final String collection;
  final String id;
  final bool? missing;
  final String? updatedAt;
  final DbInsertResult? document;
  const DbTransactionResultResultsItem({required this.op, required this.collection, required this.id, this.missing, this.updatedAt, this.document});
  factory DbTransactionResultResultsItem.fromJson(Json data) => DbTransactionResultResultsItem(
    op: data["op"] as String,
    collection: data["collection"] as String,
    id: data["id"] as String,
    missing: data["missing"] == null ? null : data["missing"] as bool,
    updatedAt: data["updatedAt"] == null ? null : data["updatedAt"] as String,
    document: data["document"] == null ? null : DbInsertResult.fromJson(data["document"] as Json)
  );
  Json toJson() => {"op": op, "collection": collection, "id": id, if (missing != null) "missing": missing, if (updatedAt != null) "updatedAt": updatedAt, if (document != null) "document": document};
}

final class DbTransactionResult {
  final List<DbTransactionResultResultsItem> results;
  const DbTransactionResult({required this.results});
  factory DbTransactionResult.fromJson(Json data) => DbTransactionResult(
    results: (data["results"] as List).map((e) => DbTransactionResultResultsItem.fromJson(e as Json)).toList()
  );
  Json toJson() => {"results": results};
}

DbTransactionResult dbTransaction({String? database, required List<DbTransactionOperationsItem> operations, bool? returnDocuments}) {
  final reply = hostCall("ts_db", "transaction", {if (database != null) "database": database, "operations": operations, if (returnDocuments != null) "returnDocuments": returnDocuments});
  return DbTransactionResult.fromJson(reply.meta as Json);
}

final class DbTenantResult {
  final String tenantId;
  final String externalId;
  final String database;
  const DbTenantResult({required this.tenantId, required this.externalId, required this.database});
  factory DbTenantResult.fromJson(Json data) => DbTenantResult(
    tenantId: data["tenantId"] as String,
    externalId: data["externalId"] as String,
    database: data["database"] as String
  );
  Json toJson() => {"tenantId": tenantId, "externalId": externalId, "database": database};
}

DbTenantResult dbTenant({String? database, String? externalId}) {
  final reply = hostCall("ts_db", "tenant", {if (database != null) "database": database, if (externalId != null) "externalId": externalId});
  return DbTenantResult.fromJson(reply.meta as Json);
}
