import 'dart:collection';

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

  const QueryRequest._raw({
    this.where,
    this.sort,
    this.include,
    this.select,
    this.limit,
    this.offset,
    this.cursor,
    this.includeTotal,
    this.computed,
    this.sortEntries,
  });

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
    final sortList = sort;
    final sortEntryList = sortEntries;
    if ((sortList != null && sortList.isNotEmpty) || (sortEntryList != null && sortEntryList.isNotEmpty)) {
      map['sort'] = <Object?>[
        if (sortList != null)
          for (final s in sortList) s.toJson(),
        if (sortEntryList != null)
          for (final s in sortEntryList) s.toJson(),
      ];
    }
    final includeList = include;
    if (includeList != null && includeList.isNotEmpty) {
      map['include'] = includeList.map((i) => i.toJson()).toList(growable: false);
    }
    final selectList = select;
    final computedList = computed;
    if ((selectList != null && selectList.isNotEmpty) || (computedList != null && computedList.isNotEmpty)) {
      map['select'] = <Object?>[
        if (selectList != null) ...selectList,
        if (computedList != null)
          for (final c in computedList) c.toJson(),
      ];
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

final class _Link<E> {
  const _Link(this.prev, this.item, this.length);

  final _Link<E>? prev;
  final E item;
  final int length;

  List<E> toUnmodifiableList() {
    final result = List<E>.filled(length, item, growable: false);
    _Link<E>? cur = this;
    for (var i = length - 1; cur != null; i--) {
      result[i] = cur.item;
      cur = cur.prev;
    }
    return UnmodifiableListView<E>(result);
  }
}

_Link<E>? _linkFromList<E>(List<E> items) {
  _Link<E>? head;
  for (var i = 0; i < items.length; i++) {
    head = _Link<E>(head, items[i], i + 1);
  }
  return head;
}

_Link<SortEntry>? _linkSortInit(List<SortSpec> sort, List<SortEntry> sortEntries) {
  if (sort.isEmpty && sortEntries.isEmpty) {
    return null;
  }
  _Link<SortEntry>? head;
  var len = 0;
  for (var i = 0; i < sort.length; i++) {
    head = _Link<SortEntry>(head, SortEntry.fromSpec(sort[i]), ++len);
  }
  for (var i = 0; i < sortEntries.length; i++) {
    head = _Link<SortEntry>(head, sortEntries[i], ++len);
  }
  return head;
}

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
        _sort = _linkSortInit(sort, sortEntries),
        _include = include.isEmpty ? null : _linkFromList<IncludeSpec>(include),
        _select = select == null ? null : List<String>.unmodifiable(select),
        _computed = computed.isEmpty ? null : _linkFromList<ComputedField>(computed),
        _limit = limit,
        _offset = offset,
        _cursor = cursor,
        _includeTotal = includeTotal;

  const QueryBuilder._raw(
    this._execute,
    this._watcher,
    this._where,
    this._sort,
    this._include,
    this._select,
    this._computed,
    this._limit,
    this._offset,
    this._cursor,
    this._includeTotal,
  );

  final QueryExecutor<T> _execute;
  final QueryWatcher<T>? _watcher;
  final FilterNode? _where;
  final _Link<SortEntry>? _sort;
  final _Link<IncludeSpec>? _include;
  final List<String>? _select;
  final _Link<ComputedField>? _computed;
  final int? _limit;
  final int? _offset;
  final String? _cursor;
  final bool? _includeTotal;

  QueryBuilder<T> where(FilterNode filter) => _withWhere(combineFilters(FilterOperator.and, _where, filter));

  QueryBuilder<T> and(FilterNode filter) => _withWhere(combineFilters(FilterOperator.and, _where, filter));

  QueryBuilder<T> or(FilterNode filter) => _withWhere(combineFilters(FilterOperator.or, _where, filter));

  QueryBuilder<T> not(FilterNode filter) => _withWhere(combineFilters(FilterOperator.and, _where, Filter.not(filter)));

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

  QueryBuilder<T> sort(String field, {SortDirection direction = SortDirection.asc}) {
    final prev = _sort;
    return QueryBuilder<T>._raw(
      _execute,
      _watcher,
      _where,
      _Link<SortEntry>(prev, SortEntry.field(field, direction: direction), prev == null ? 1 : prev.length + 1),
      _include,
      _select,
      _computed,
      _limit,
      _offset,
      _cursor,
      _includeTotal,
    );
  }

  QueryBuilder<T> sortBy(Expr expr, {SortDirection direction = SortDirection.asc}) {
    final prev = _sort;
    return QueryBuilder<T>._raw(
      _execute,
      _watcher,
      _where,
      _Link<SortEntry>(prev, SortEntry.expr(expr, direction: direction), prev == null ? 1 : prev.length + 1),
      _include,
      _select,
      _computed,
      _limit,
      _offset,
      _cursor,
      _includeTotal,
    );
  }

  QueryBuilder<T> compute(String as, Expr expr) {
    final prev = _computed;
    return QueryBuilder<T>._raw(
      _execute,
      _watcher,
      _where,
      _sort,
      _include,
      _select,
      _Link<ComputedField>(prev, ComputedField(as, expr), prev == null ? 1 : prev.length + 1),
      _limit,
      _offset,
      _cursor,
      _includeTotal,
    );
  }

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

  QueryBuilder<T> includeSpec(IncludeSpec spec) {
    final prev = _include;
    return QueryBuilder<T>._raw(
      _execute,
      _watcher,
      _where,
      _sort,
      _Link<IncludeSpec>(prev, spec, prev == null ? 1 : prev.length + 1),
      _select,
      _computed,
      _limit,
      _offset,
      _cursor,
      _includeTotal,
    );
  }

  QueryBuilder<T> select(List<String> fields) => QueryBuilder<T>._raw(
        _execute,
        _watcher,
        _where,
        _sort,
        _include,
        List<String>.unmodifiable(fields),
        _computed,
        _limit,
        _offset,
        _cursor,
        _includeTotal,
      );

  QueryBuilder<T> limit(int value) => QueryBuilder<T>._raw(
        _execute,
        _watcher,
        _where,
        _sort,
        _include,
        _select,
        _computed,
        value,
        _offset,
        _cursor,
        _includeTotal,
      );

  QueryBuilder<T> offset(int value) => QueryBuilder<T>._raw(
        _execute,
        _watcher,
        _where,
        _sort,
        _include,
        _select,
        _computed,
        _limit,
        value,
        _cursor,
        _includeTotal,
      );

  QueryBuilder<T> cursor(String? value) => QueryBuilder<T>._raw(
        _execute,
        _watcher,
        _where,
        _sort,
        _include,
        _select,
        _computed,
        _limit,
        _offset,
        value == null || value.isEmpty ? null : value,
        _includeTotal,
      );

  QueryBuilder<T> includeTotal([bool value = true]) => QueryBuilder<T>._raw(
        _execute,
        _watcher,
        _where,
        _sort,
        _include,
        _select,
        _computed,
        _limit,
        _offset,
        _cursor,
        value,
      );

  QueryBuilder<T> _withWhere(FilterNode filter) => QueryBuilder<T>._raw(
        _execute,
        _watcher,
        filter,
        _sort,
        _include,
        _select,
        _computed,
        _limit,
        _offset,
        _cursor,
        _includeTotal,
      );

  QueryRequest toRequest() {
    List<SortSpec>? sort;
    List<SortEntry>? sortEntries;
    final sortLink = _sort;
    if (sortLink != null) {
      var fieldsOnly = true;
      _Link<SortEntry>? cur = sortLink;
      while (cur != null) {
        if (cur.item.expr != null) {
          fieldsOnly = false;
          break;
        }
        cur = cur.prev;
      }
      if (fieldsOnly) {
        final len = sortLink.length;
        final specs = List<SortSpec>.filled(
          len,
          SortSpec(field: sortLink.item.field!, direction: sortLink.item.direction),
          growable: false,
        );
        cur = sortLink.prev;
        for (var i = len - 2; cur != null; i--) {
          specs[i] = SortSpec(field: cur.item.field!, direction: cur.item.direction);
          cur = cur.prev;
        }
        sort = UnmodifiableListView<SortSpec>(specs);
      } else {
        sortEntries = sortLink.toUnmodifiableList();
      }
    }
    return QueryRequest._raw(
      where: _where,
      sort: sort,
      include: _include?.toUnmodifiableList(),
      select: _select,
      limit: _limit,
      offset: _offset,
      cursor: _cursor,
      includeTotal: _includeTotal,
      computed: _computed?.toUnmodifiableList(),
      sortEntries: sortEntries,
    );
  }

  Future<QueryResponse<T>> run({RequestOptions? options}) => _execute(toRequest(), options);

  Future<StoredDocument<T>?> first({RequestOptions? options}) async {
    final response = await QueryBuilder<T>._raw(
      _execute,
      _watcher,
      _where,
      _sort,
      _include,
      _select,
      _computed,
      1,
      _offset,
      _cursor,
      false,
    ).run(options: options);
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
}

Map<String, String?>? tryBuildQueryGetParams(QueryRequest request) {
  if (request.needsBody) {
    return null;
  }
  final include = _encodeSimpleIncludes(request.include);
  if (identical(include, _unrepresentable)) {
    return null;
  }
  final sort = _encodeSimpleSorts(request.sort);
  if (identical(sort, _unrepresentable)) {
    return null;
  }
  final select = _encodeSimpleSelect(request.select);
  if (identical(select, _unrepresentable)) {
    return null;
  }
  String? whereJson;
  final where = request.where;
  if (where != null) {
    final buffer = StringBuffer();
    if (!writeCanonicalFilterJson(buffer, where)) {
      return null;
    }
    whereJson = buffer.toString();
  }
  final rawCursor = request.cursor;
  final cursor = rawCursor != null && rawCursor.isNotEmpty ? rawCursor : null;
  final includeTotal = request.includeTotal == false ? 'false' : null;
  final rawLimit = request.limit;
  final limit = rawLimit != null && rawLimit != _defaultQueryLimit ? rawLimit.toString() : null;
  final rawOffset = request.offset;
  final offset = rawOffset != null && rawOffset != 0 ? rawOffset.toString() : null;

  var encodedLen = 0;
  var count = 0;
  void addLen(int keyLen, String? value) {
    if (value != null) {
      if (count > 0) {
        encodedLen++;
      }
      encodedLen += keyLen + 1 + encodedQueryComponentLength(value);
      count++;
    }
  }

  addLen(6, cursor);
  addLen(7, include);
  addLen(12, includeTotal);
  addLen(5, limit);
  addLen(6, offset);
  addLen(6, select);
  addLen(4, sort);
  addLen(5, whereJson);

  if (encodedLen > maxGetQueryLength) {
    return null;
  }
  if (count == 0) {
    return const <String, String?>{};
  }
  final params = <String, String?>{};
  if (cursor != null) {
    params['cursor'] = cursor;
  }
  if (include != null) {
    params['include'] = include;
  }
  if (includeTotal != null) {
    params['includeTotal'] = includeTotal;
  }
  if (limit != null) {
    params['limit'] = limit;
  }
  if (offset != null) {
    params['offset'] = offset;
  }
  if (select != null) {
    params['select'] = select;
  }
  if (sort != null) {
    params['sort'] = sort;
  }
  if (whereJson != null) {
    params['where'] = whereJson;
  }
  return params;
}

const String _unrepresentable = '\x00';

bool _isSimpleToken(String value) {
  final len = value.length;
  if (len == 0) {
    return false;
  }
  if (value.codeUnitAt(0) <= 0x20 || value.codeUnitAt(len - 1) <= 0x20) {
    if (value.trim() != value) {
      return false;
    }
  }
  return value.indexOf(',') < 0;
}

String? _encodeSimpleIncludes(List<IncludeSpec>? includes) {
  if (includes == null || includes.isEmpty) {
    return null;
  }
  if (includes.length == 1) {
    final spec = includes[0];
    if (spec.as != null ||
        spec.where != null ||
        (spec.sort != null && spec.sort!.isNotEmpty) ||
        spec.limit != null ||
        (spec.include != null && spec.include!.isNotEmpty) ||
        !_isSimpleToken(spec.relation)) {
      return _unrepresentable;
    }
    return spec.relation;
  }
  final buffer = StringBuffer();
  for (var i = 0; i < includes.length; i++) {
    final spec = includes[i];
    if (spec.as != null ||
        spec.where != null ||
        (spec.sort != null && spec.sort!.isNotEmpty) ||
        spec.limit != null ||
        (spec.include != null && spec.include!.isNotEmpty) ||
        !_isSimpleToken(spec.relation)) {
      return _unrepresentable;
    }
    if (i > 0) {
      buffer.write(',');
    }
    buffer.write(spec.relation);
  }
  return buffer.toString();
}

String? _encodeSimpleSorts(List<SortSpec>? sorts) {
  if (sorts == null || sorts.isEmpty) {
    return null;
  }
  if (sorts.length == 1) {
    final spec = sorts[0];
    final field = spec.field;
    if (!_isSimpleToken(field)) {
      return _unrepresentable;
    }
    final first = field.codeUnitAt(0);
    if (first == 0x2D || first == 0x2B) {
      return _unrepresentable;
    }
    return spec.direction == SortDirection.desc ? '-$field' : field;
  }
  final buffer = StringBuffer();
  for (var i = 0; i < sorts.length; i++) {
    final spec = sorts[i];
    final field = spec.field;
    if (!_isSimpleToken(field)) {
      return _unrepresentable;
    }
    final first = field.codeUnitAt(0);
    if (first == 0x2D || first == 0x2B) {
      return _unrepresentable;
    }
    if (i > 0) {
      buffer.write(',');
    }
    if (spec.direction == SortDirection.desc) {
      buffer.write('-');
    }
    buffer.write(field);
  }
  return buffer.toString();
}

String? _encodeSimpleSelect(List<String>? select) {
  if (select == null || select.isEmpty) {
    return null;
  }
  if (select.length == 1) {
    final field = select[0];
    return _isSimpleToken(field) ? field : _unrepresentable;
  }
  final buffer = StringBuffer();
  for (var i = 0; i < select.length; i++) {
    final field = select[i];
    if (!_isSimpleToken(field)) {
      return _unrepresentable;
    }
    if (i > 0) {
      buffer.write(',');
    }
    buffer.write(field);
  }
  return buffer.toString();
}

String? canonicalJsonEncode(Object? value) {
  final buffer = StringBuffer();
  return writeCanonicalJsonValue(buffer, value) ? buffer.toString() : null;
}
