import 'aggregate.dart';
import 'errors.dart';
import 'filter.dart';
import 'live.dart';
import 'models.dart';
import 'path.dart';
import 'query.dart';
import 'transport.dart';
import 'vector_search.dart';

const int maxGetManyIds = 500;

final class CollectionHandle<T> {
  CollectionHandle({
    required TerraScaleTransport transport,
    required this.projectId,
    required this.database,
    required this.name,
    required DocumentDecoder<T> fromJson,
    required DocumentEncoder<T> toJson,
  })  : _transport = transport,
        _fromJson = fromJson,
        _toJson = toJson;

  final TerraScaleTransport _transport;
  final String? projectId;
  final String database;
  final String name;
  final DocumentDecoder<T> _fromJson;
  final DocumentEncoder<T> _toJson;

  String _documentsPath() => buildScopedPath(projectId, <String>['databases', database, 'collections', name, 'documents']);

  String _queryPath() => buildScopedPath(projectId, <String>['databases', database, 'collections', name, 'query']);

  Future<StoredDocument<T>> insert(T data, {RequestOptions? options}) async {
    final payload = _toJson(data);
    final json = await _transport.requestJsonObject(
      method: 'POST',
      path: _documentsPath(),
      jsonBody: payload,
      idempotent: false,
      options: options,
    );
    return StoredDocument<T>.fromJson(json, _fromJson);
  }

  Future<StoredDocument<T>> get(String id, {GetDocumentOptions? options}) async {
    final include = _joinNonEmpty(options?.include);
    final select = _joinNonEmpty(options?.select);
    final query = include == null && select == null ? null : <String, String?>{'include': include, 'select': select};
    final json = await _transport.requestJsonObject(
      method: 'GET',
      path: appendPathSegment(_documentsPath(), id),
      query: query,
      idempotent: true,
      options: options?.request,
    );
    return StoredDocument<T>.fromJson(json, _fromJson);
  }

  Future<List<StoredDocument<T>?>> getMany(List<String> ids, {GetDocumentOptions? options}) async {
    if (ids.length > maxGetManyIds || ids.any((id) => id.isEmpty)) {
      throw TerraScaleError(
        kind: TerraScaleErrorKind.invalid,
        code: 'validation_error',
        message: 'getMany accepts up to $maxGetManyIds non-empty document IDs.',
      );
    }
    if (ids.isEmpty) {
      return List<StoredDocument<T>?>.empty(growable: false);
    }
    final requested = List<String>.of(ids, growable: false);
    final uniqueKeys = requested.toSet().toList()..sort();
    final includes = options?.include?.map((relation) => IncludeSpec(relation: relation)).toList(growable: false);
    final response = await runQuery(
      QueryRequest(
        where: Filter.inList('id', uniqueKeys),
        limit: uniqueKeys.length,
        includeTotal: false,
        include: includes != null && includes.isNotEmpty ? includes : null,
        select: options?.select != null && options!.select!.isNotEmpty ? options.select : null,
      ),
      options: options?.request,
    );
    final byId = <String, StoredDocument<T>>{};
    for (final item in response.items) {
      byId[item.id] = item;
    }
    return List<StoredDocument<T>?>.unmodifiable(
      requested.map((id) => byId[id]),
    );
  }

  Future<StoredDocument<T>> update(String id, JsonMap patch, {UpdateDocumentOptions? options}) async {
    final body = mergeUnsetPatch(patch, options?.unset);
    final expected = resolveExpectedUpdatedAt(options?.expectedUpdatedAt);
    final json = await _transport.requestJsonObject(
      method: 'PATCH',
      path: appendPathSegment(_documentsPath(), id),
      query: expected == null ? null : <String, String?>{'expectedUpdatedAt': expected},
      jsonBody: body,
      idempotent: false,
      options: options?.request,
    );
    return StoredDocument<T>.fromJson(json, _fromJson);
  }

  Future<StoredDocument<T>> upsert(String id, T data, {WriteConditionOptions? options}) async {
    final payload = _toJson(data);
    final expected = resolveExpectedUpdatedAt(options?.expectedUpdatedAt);
    final json = await _transport.requestJsonObject(
      method: 'PUT',
      path: appendPathSegment(_documentsPath(), id),
      query: expected == null ? null : <String, String?>{'expectedUpdatedAt': expected},
      jsonBody: payload,
      idempotent: expected == null,
      options: options?.request,
    );
    return StoredDocument<T>.fromJson(json, _fromJson);
  }

  Future<DeletedResponse> delete(String id, {WriteConditionOptions? options}) async {
    final expected = resolveExpectedUpdatedAt(options?.expectedUpdatedAt);
    final json = await _transport.requestJsonObject(
      method: 'DELETE',
      path: appendPathSegment(_documentsPath(), id),
      query: expected == null ? null : <String, String?>{'expectedUpdatedAt': expected},
      idempotent: expected == null,
      options: options?.request,
    );
    return DeletedResponse.fromJson(json);
  }

  Future<QueryResponse<T>> list({ListDocumentsOptions? options}) {
    final cursor = options?.cursor;
    final request = QueryRequest(
      where: options?.where,
      sort: options?.sort,
      include: options?.include,
      select: options?.select,
      limit: options?.limit,
      offset: options?.offset,
      cursor: cursor == null || cursor.isEmpty ? null : cursor,
      includeTotal: options?.includeTotal,
    );
    return runQuery(request, options: options?.request);
  }

  Future<VectorSearchResponse> vectorSearch(String field, List<num> vector, {VectorSearchOptions? options}) async {
    final json = await _transport.requestJsonObject(
      method: 'POST',
      path: buildScopedPath(projectId, <String>['databases', database, 'collections', name, 'vector-search']),
      jsonBody: buildVectorSearchBody(field, vector, options),
      idempotent: true,
      options: options?.request,
    );
    return VectorSearchResponse.fromJson(json);
  }

  Future<AggregateResponse> aggregate({AggregateOptions? options}) async {
    final json = await _transport.requestJsonObject(
      method: 'POST',
      path: buildScopedPath(projectId, <String>['databases', database, 'collections', name, 'aggregate']),
      jsonBody: buildAggregateBody(options),
      idempotent: true,
      options: options?.request,
    );
    return checkAggregateAnswer(options, AggregateResponse.fromJson(json));
  }

  QueryBuilder<T> query() => QueryBuilder<T>(
        (request, options) => runQuery(request, options: options),
        watcher: (request, options) => watchQuery(request, options: options),
      );

  Stream<LiveSnapshot<T>> watch({WatchOptions? options}) => query().watch(options: options);

  Stream<LiveSnapshot<T>> watchQuery(QueryRequest request, {WatchOptions? options}) {
    return watchLiveQuery<T>(
      transport: _transport,
      projectId: projectId,
      database: database,
      collection: name,
      request: request,
      decode: _fromJson,
      options: options,
    );
  }

  Future<QueryResponse<T>> runQuery(QueryRequest request, {RequestOptions? options}) async {
    final getParams = tryBuildQueryGetParams(request);
    final JsonMap json;
    if (getParams != null) {
      json = await _transport.requestJsonObject(
        method: 'GET',
        path: _documentsPath(),
        query: getParams,
        idempotent: true,
        options: options,
      );
    } else {
      json = await _transport.requestJsonObject(
        method: 'POST',
        path: _queryPath(),
        jsonBody: request.toJson(),
        idempotent: true,
        options: options,
      );
    }
    return QueryResponse<T>.fromJson(json, _fromJson);
  }
}

JsonMap mergeUnsetPatch(JsonMap patch, List<String>? unset) {
  final hasExisting = patch.containsKey(r'$unset');
  final existing = hasExisting ? patch[r'$unset'] : null;
  if (!hasExisting && unset == null) {
    return patch;
  }
  final List<Object?> current;
  if (!hasExisting) {
    current = const <Object?>[];
  } else if (existing is List<Object?>) {
    current = existing;
  } else {
    throw TerraScaleError(
      kind: TerraScaleErrorKind.invalid,
      code: 'validation_error',
      message: '"\$unset" must be an array of field names.',
    );
  }
  final extra = unset ?? const <String>[];
  if (current.isEmpty && extra.isEmpty) {
    return patch;
  }
  final merged = <String>{};
  for (final entry in current) {
    if (entry is! String || entry.trim().isEmpty) {
      throw TerraScaleError(
        kind: TerraScaleErrorKind.invalid,
        code: 'validation_error',
        message: '"\$unset" entries must be non-empty field name strings.',
      );
    }
    merged.add(entry);
  }
  for (final entry in extra) {
    if (entry.trim().isEmpty) {
      throw TerraScaleError(
        kind: TerraScaleErrorKind.invalid,
        code: 'validation_error',
        message: '"\$unset" entries must be non-empty field name strings.',
      );
    }
    merged.add(entry);
  }
  return <String, Object?>{
    ...patch,
    r'$unset': merged.toList(growable: false),
  };
}

String? _joinNonEmpty(List<String>? values) {
  if (values == null || values.isEmpty) {
    return null;
  }
  return values.join(',');
}
