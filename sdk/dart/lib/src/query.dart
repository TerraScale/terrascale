import 'dart:convert';

import 'errors.dart';
import 'expression.dart';
import 'filter.dart';
import 'live.dart';
import 'models.dart';
import 'path.dart';

const int maxGetQueryLength = 2048;
const int _defaultQueryLimit = 50;

final class IncludeSpec {
  IncludeSpec({
    required this.relation,
    this.as,
    this.where,
    List<SortSpec>? sort,
    this.limit,
    List<IncludeSpec>? include,
  })  : sort = sort == null ? null : List<SortSpec>.unmodifiable(sort),
        include = include == null ? null : List<IncludeSpec>.unmodifiable(include);

  final String relation;
  final String? as;
  final FilterNode? where;
  final List<SortSpec>? sort;
  final int? limit;
  final List<IncludeSpec>? include;

  JsonMap toJson() {
    final map = <String, Object?>{'relation': relation};
    if (as != null) {
      map['as'] = as;
    }
    if (where != null) {
      map['where'] = where!.toJson();
    }
    if (sort != null && sort!.isNotEmpty) {
      map['sort'] = sort!.map((s) => s.toJson()).toList(growable: false);
    }
    if (limit != null) {
      map['limit'] = limit;
    }
    if (include != null && include!.isNotEmpty) {
      map['include'] = include!.map((i) => i.toJson()).toList(growable: false);
    }
    return map;
  }
}

final class QueryRequest {
  QueryRequest({
    this.where,
    List<SortSpec>? sort,
    List<IncludeSpec>? include,
    List<String>? select,
    this.limit,
    this.offset,
    this.cursor,
    this.includeTotal,
    List<ComputedField>? computed,
    List<SortEntry>? sortEntries,
  })  : sort = sort == null ? null : List<SortSpec>.unmodifiable(sort),
        include = include == null ? null : List<IncludeSpec>.unmodifiable(include),
        select = select == null ? null : List<String>.unmodifiable(select),
        computed = computed == null ? null : List<ComputedField>.unmodifiable(computed),
        sortEntries = sortEntries == null ? null : List<SortEntry>.unmodifiable(sortEntries);

  final FilterNode? where;
  final List<SortSpec>? sort;
  final List<IncludeSpec>? include;
  final List<String>? select;
  final int? limit;
  final int? offset;
  final String? cursor;
  final bool? includeTotal;
  final List<ComputedField>? computed;
  final List<SortEntry>? sortEntries;

  bool get needsBody => (computed != null && computed!.isNotEmpty) || (sortEntries != null && sortEntries!.isNotEmpty);

  JsonMap toJson() {
    final map = <String, Object?>{};
    if (where != null) {
      map['where'] = where!.toJson();
    }
    final sorts = <Object?>[
      ...?sort?.map((s) => s.toJson()),
      ...?sortEntries?.map((s) => s.toJson()),
    ];
    if (sorts.isNotEmpty) {
      map['sort'] = sorts;
    }
    if (include != null && include!.isNotEmpty) {
      map['include'] = include!.map((i) => i.toJson()).toList(growable: false);
    }
    final selects = <Object?>[
      ...?select,
      ...?computed?.map((c) => c.toJson()),
    ];
    if (selects.isNotEmpty) {
      map['select'] = selects;
    }
    if (limit != null) {
      map['limit'] = limit;
    }
    if (offset != null) {
      map['offset'] = offset;
    }
    if (cursor != null && cursor!.isNotEmpty) {
      map['cursor'] = cursor;
    }
    if (includeTotal != null) {
      map['includeTotal'] = includeTotal;
    }
    return map;
  }
}

final class ListDocumentsOptions {
  const ListDocumentsOptions({
    this.where,
    this.sort,
    this.include,
    this.select,
    this.limit,
    this.offset,
    this.cursor,
    this.includeTotal,
    this.request,
  });

  final FilterNode? where;
  final List<SortSpec>? sort;
  final List<IncludeSpec>? include;
  final List<String>? select;
  final int? limit;
  final int? offset;
  final String? cursor;
  final bool? includeTotal;
  final RequestOptions? request;
}

typedef QueryExecutor<T> = Future<QueryResponse<T>> Function(QueryRequest request, RequestOptions? options);

typedef QueryWatcher<T> = Stream<LiveSnapshot<T>> Function(QueryRequest request, WatchOptions? options);

final class QueryBuilder<T> {
  QueryBuilder(
    this._execute, {
    QueryWatcher<T>? watcher,
    FilterNode? where,
    List<SortSpec> sort = const <SortSpec>[],
    List<IncludeSpec> include = const <IncludeSpec>[],
    List<String>? select,
    int? limit,
    int? offset,
    String? cursor,
    bool? includeTotal,
    List<SortEntry> sortEntries = const <SortEntry>[],
    List<ComputedField> computed = const <ComputedField>[],
  })  : _watcher = watcher,
        _where = where,
        _sort = List<SortEntry>.unmodifiable(<SortEntry>[...sort.map(SortEntry.fromSpec), ...sortEntries]),
        _include = List<IncludeSpec>.unmodifiable(include),
        _select = select == null ? null : List<String>.unmodifiable(select),
        _computed = List<ComputedField>.unmodifiable(computed),
        _limit = limit,
        _offset = offset,
        _cursor = cursor,
        _includeTotal = includeTotal;

  final QueryExecutor<T> _execute;
  final QueryWatcher<T>? _watcher;
  final FilterNode? _where;
  final List<SortEntry> _sort;
  final List<IncludeSpec> _include;
  final List<String>? _select;
  final List<ComputedField> _computed;
  final int? _limit;
  final int? _offset;
  final String? _cursor;
  final bool? _includeTotal;

  QueryBuilder<T> where(FilterNode filter) => _copyWith(where: combineFilters(FilterOperator.and, _where, filter));

  QueryBuilder<T> and(FilterNode filter) => _copyWith(where: combineFilters(FilterOperator.and, _where, filter));

  QueryBuilder<T> or(FilterNode filter) => _copyWith(where: combineFilters(FilterOperator.or, _where, filter));

  QueryBuilder<T> not(FilterNode filter) => _copyWith(where: combineFilters(FilterOperator.and, _where, Filter.not(filter)));

  QueryBuilder<T> whereEq(String field, Object? value) => where(Filter.eq(field, value));

  QueryBuilder<T> whereNeq(String field, Object? value) => where(Filter.neq(field, value));

  QueryBuilder<T> whereGt(String field, Object value) => where(Filter.gt(field, value));

  QueryBuilder<T> whereGte(String field, Object value) => where(Filter.gte(field, value));

  QueryBuilder<T> whereLt(String field, Object value) => where(Filter.lt(field, value));

  QueryBuilder<T> whereLte(String field, Object value) => where(Filter.lte(field, value));

  QueryBuilder<T> whereIn(String field, List<Object?> values) => where(Filter.inList(field, values));

  QueryBuilder<T> whereNotIn(String field, List<Object?> values) => where(Filter.notIn(field, values));

  QueryBuilder<T> whereContains(String field, String value) => where(Filter.contains(field, value));

  QueryBuilder<T> whereIContains(String field, String value) => where(Filter.iContains(field, value));

  QueryBuilder<T> whereStartsWith(String field, String value) => where(Filter.startsWith(field, value));

  QueryBuilder<T> whereEndsWith(String field, String value) => where(Filter.endsWith(field, value));

  QueryBuilder<T> whereArrayContains(String field, Object? value) => where(Filter.arrayContains(field, value));

  QueryBuilder<T> whereIsNull(String field) => where(Filter.isNull(field));

  QueryBuilder<T> whereIsNotNull(String field) => where(Filter.isNotNull(field));

  QueryBuilder<T> whereExists(String field, {bool present = true}) => where(Filter.exists(field, present: present));

  QueryBuilder<T> whereRelation(String relation, {FilterNode? where}) => this.where(Filter.relation(relation, where: where));

  QueryBuilder<T> whereBetween(String field, Object low, Object high) => where(Filter.between(field, low, high));

  QueryBuilder<T> whereIsEmpty(String field) => where(Filter.isEmpty(field));

  QueryBuilder<T> sort(String field, {SortDirection direction = SortDirection.asc}) =>
      _copyWith(sort: <SortEntry>[..._sort, SortEntry.field(field, direction: direction)]);

  QueryBuilder<T> sortBy(Expr expr, {SortDirection direction = SortDirection.asc}) =>
      _copyWith(sort: <SortEntry>[..._sort, SortEntry.expr(expr, direction: direction)]);

  QueryBuilder<T> compute(String as, Expr expr) => _copyWith(computed: <ComputedField>[..._computed, ComputedField(as, expr)]);

  QueryBuilder<T> include(
    String relation, {
    String? as,
    FilterNode? where,
    List<SortSpec>? sort,
    int? limit,
    List<IncludeSpec>? include,
  }) =>
      includeSpec(
        IncludeSpec(
          relation: relation,
          as: as,
          where: where,
          sort: sort,
          limit: limit,
          include: include,
        ),
      );

  QueryBuilder<T> includeSpec(IncludeSpec spec) => _copyWith(include: <IncludeSpec>[..._include, spec]);

  QueryBuilder<T> select(List<String> fields) => _copyWith(select: fields);

  QueryBuilder<T> limit(int value) => _copyWith(limit: value);

  QueryBuilder<T> offset(int value) => _copyWith(offset: value);

  QueryBuilder<T> cursor(String? value) => _copyWith(cursor: value == null || value.isEmpty ? null : value, setCursor: true);

  QueryBuilder<T> includeTotal([bool value = true]) => _copyWith(includeTotal: value);

  QueryRequest toRequest() {
    final fieldsOnly = _sort.every((entry) => entry.expr == null);
    return QueryRequest(
      where: _where,
      sort: _sort.isEmpty || !fieldsOnly
          ? null
          : _sort.map((entry) => SortSpec(field: entry.field!, direction: entry.direction)).toList(growable: false),
      include: _include.isEmpty ? null : _include,
      select: _select,
      limit: _limit,
      offset: _offset,
      cursor: _cursor,
      includeTotal: _includeTotal,
      computed: _computed.isEmpty ? null : _computed,
      sortEntries: _sort.isEmpty || fieldsOnly ? null : _sort,
    );
  }

  Future<QueryResponse<T>> run({RequestOptions? options}) => _execute(toRequest(), options);

  Future<StoredDocument<T>?> first({RequestOptions? options}) async {
    final response = await _copyWith(limit: 1, includeTotal: false).run(options: options);
    return response.items.isEmpty ? null : response.items.first;
  }

  Stream<LiveSnapshot<T>> watch({WatchOptions? options}) {
    final watcher = _watcher;
    if (watcher == null) {
      return Stream<LiveSnapshot<T>>.error(
        TerraScaleError(
          kind: TerraScaleErrorKind.invalid,
          code: 'live_unavailable',
          message: 'This query cannot be watched because it has no live connection.',
        ),
      );
    }
    return watcher(toRequest(), options);
  }

  QueryBuilder<T> _copyWith({
    FilterNode? where,
    List<SortEntry>? sort,
    List<ComputedField>? computed,
    List<IncludeSpec>? include,
    List<String>? select,
    int? limit,
    int? offset,
    String? cursor,
    bool setCursor = false,
    bool? includeTotal,
  }) {
    return QueryBuilder<T>(
      _execute,
      watcher: _watcher,
      where: where ?? _where,
      sortEntries: sort ?? _sort,
      computed: computed ?? _computed,
      include: include ?? _include,
      select: select ?? _select,
      limit: limit ?? _limit,
      offset: offset ?? _offset,
      cursor: setCursor ? cursor : _cursor,
      includeTotal: includeTotal ?? _includeTotal,
    );
  }
}

Map<String, String?>? tryBuildQueryGetParams(QueryRequest request) {
  if (request.needsBody) {
    return null;
  }
  final include = _encodeSimpleIncludes(request.include);
  if (include == _unrepresentable) {
    return null;
  }
  final sort = _encodeSimpleSorts(request.sort);
  if (sort == _unrepresentable) {
    return null;
  }
  final select = _encodeSimpleSelect(request.select);
  if (select == _unrepresentable) {
    return null;
  }
  String? whereJson;
  if (request.where != null) {
    final serialized = canonicalJsonEncode(request.where!.toJson());
    if (serialized == null) {
      return null;
    }
    whereJson = serialized;
  }
  final cursor = request.cursor != null && request.cursor!.isNotEmpty ? request.cursor : null;
  final includeTotal = request.includeTotal == false ? 'false' : null;
  final limit = request.limit != null && request.limit != _defaultQueryLimit ? request.limit.toString() : null;
  final offset = request.offset != null && request.offset != 0 ? request.offset.toString() : null;
  final params = <String, String?>{
    'cursor': cursor,
    'include': include,
    'includeTotal': includeTotal,
    'limit': limit,
    'offset': offset,
    'select': select,
    'sort': sort,
    'where': whereJson,
  };
  final encoded = encodeQueryString(params);
  if (encoded.isNotEmpty && encoded.length - 1 > maxGetQueryLength) {
    return null;
  }
  return params;
}

const String _unrepresentable = '\x00';

bool _isSimpleToken(String value) => value.isNotEmpty && value.trim() == value && !value.contains(',');

String? _encodeSimpleIncludes(List<IncludeSpec>? includes) {
  if (includes == null || includes.isEmpty) {
    return null;
  }
  final names = <String>[];
  for (final spec in includes) {
    if (spec.as != null ||
        spec.where != null ||
        (spec.sort != null && spec.sort!.isNotEmpty) ||
        spec.limit != null ||
        (spec.include != null && spec.include!.isNotEmpty) ||
        !_isSimpleToken(spec.relation)) {
      return _unrepresentable;
    }
    names.add(spec.relation);
  }
  return names.join(',');
}

String? _encodeSimpleSorts(List<SortSpec>? sorts) {
  if (sorts == null || sorts.isEmpty) {
    return null;
  }
  final entries = <String>[];
  for (final spec in sorts) {
    if (!_isSimpleToken(spec.field) || spec.field.startsWith('-') || spec.field.startsWith('+')) {
      return _unrepresentable;
    }
    entries.add(spec.direction == SortDirection.desc ? '-${spec.field}' : spec.field);
  }
  return entries.join(',');
}

String? _encodeSimpleSelect(List<String>? select) {
  if (select == null || select.isEmpty) {
    return null;
  }
  for (final field in select) {
    if (!_isSimpleToken(field)) {
      return _unrepresentable;
    }
  }
  return select.join(',');
}

String? canonicalJsonEncode(Object? value) {
  return _canonicalSerialize(value);
}

String? _canonicalSerialize(Object? value) {
  if (value == null) {
    return 'null';
  }
  if (value is String) {
    return jsonEncode(value);
  }
  if (value is bool) {
    return value ? 'true' : 'false';
  }
  if (value is int) {
    return value.toString();
  }
  if (value is double) {
    return value.isFinite ? value.toString() : 'null';
  }
  if (value is DateTime) {
    return jsonEncode(value.toUtc().toIso8601String());
  }
  if (value is List<Object?>) {
    final buffer = StringBuffer('[');
    for (var i = 0; i < value.length; i++) {
      if (i > 0) {
        buffer.write(',');
      }
      final encoded = _canonicalSerialize(value[i]);
      if (encoded == null) {
        return null;
      }
      buffer.write(encoded);
    }
    buffer.write(']');
    return buffer.toString();
  }
  if (value is Map<Object?, Object?>) {
    final keys = <String>[];
    final map = <String, Object?>{};
    for (final entry in value.entries) {
      final rawKey = entry.key;
      if (rawKey is! String) {
        return null;
      }
      keys.add(rawKey);
      map[rawKey] = entry.value;
    }
    keys.sort();
    final buffer = StringBuffer('{');
    for (var i = 0; i < keys.length; i++) {
      if (i > 0) {
        buffer.write(',');
      }
      final key = keys[i];
      final encoded = _canonicalSerialize(map[key]);
      if (encoded == null) {
        return null;
      }
      buffer.write(jsonEncode(key));
      buffer.write(':');
      buffer.write(encoded);
    }
    buffer.write('}');
    return buffer.toString();
  }
  return null;
}
