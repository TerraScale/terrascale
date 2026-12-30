import 'errors.dart';
import 'filter.dart';
import 'models.dart';
import 'path.dart';
import 'query.dart';

const int maxSearchLimit = 200;
const int maxSearchIdsLimit = 1000;
const int _defaultSearchLimit = 20;

enum SearchMatch {
  all('all'),
  any('any');

  const SearchMatch(this.wireValue);

  final String wireValue;
}

enum SearchLanguage {
  pt('pt'),
  en('en');

  const SearchLanguage(this.wireValue);

  final String wireValue;
}

final class SearchVector {
  SearchVector({required this.field, required List<num> vector}) : vector = List<num>.unmodifiable(vector);

  final String field;
  final List<num> vector;

  JsonMap toJson() => <String, Object?>{'field': field, 'vector': vector};
}

final class SearchOptions {
  const SearchOptions({
    this.where,
    this.include,
    this.select,
    this.limit,
    this.offset,
    this.includeTotal,
    this.match,
    this.languages,
    this.scores,
    this.vector,
    this.request,
  });

  final FilterNode? where;
  final List<IncludeSpec>? include;
  final List<String>? select;
  final int? limit;
  final int? offset;
  final bool? includeTotal;
  final SearchMatch? match;
  final List<SearchLanguage>? languages;
  final bool? scores;
  final SearchVector? vector;
  final RequestOptions? request;
}

final class SearchHit {
  const SearchHit({
    required this.id,
    required this.score,
  });

  factory SearchHit.fromJson(Object? json) {
    if (json is Map<String, Object?>) {
      final id = json['id'];
      final score = json['score'];
      if (id is String && score is num) {
        return SearchHit(id: id, score: score.toDouble());
      }
    }
    throw TerraScaleError(
      kind: TerraScaleErrorKind.parse,
      code: 'parse_error',
      message: 'Expected a search hit JSON object with id and score.',
      cause: json,
    );
  }

  final String id;
  final double score;
}

final class SearchHits {
  SearchHits({
    required List<SearchHit> items,
    required this.total,
    required this.limit,
    required this.offset,
  }) : items = List<SearchHit>.unmodifiable(items);

  factory SearchHits.fromJson(JsonMap json) {
    final rawItems = json['items'];
    final total = json['total'];
    final limit = json['limit'];
    final offset = json['offset'];
    if (rawItems is! List<Object?> || total is! num || limit is! num || offset is! num) {
      throw TerraScaleError(
        kind: TerraScaleErrorKind.parse,
        code: 'parse_error',
        message: 'Expected a SearchHits JSON object with items, total, limit, and offset.',
        cause: json,
      );
    }
    return SearchHits(
      items: <SearchHit>[for (final item in rawItems) SearchHit.fromJson(item)],
      total: total.toInt(),
      limit: limit.toInt(),
      offset: offset.toInt(),
    );
  }

  final List<SearchHit> items;
  final int total;
  final int limit;
  final int offset;
}

void validateSearch(String query, SearchOptions? options, {required bool idsOnly}) {
  if (query.trim().isEmpty) {
    throw _invalid('search requires a non-empty query.');
  }
  if (options == null) {
    return;
  }
  if (idsOnly && ((options.select?.isNotEmpty ?? false) || (options.include?.isNotEmpty ?? false))) {
    throw _invalid('searchIds returns ids and scores only, so select and include cannot be set.');
  }
  final limit = options.limit;
  final maxLimit = idsOnly ? maxSearchIdsLimit : maxSearchLimit;
  if (limit != null && (limit < 1 || limit > maxLimit)) {
    throw _invalid('${idsOnly ? 'searchIds' : 'search'} limit must be between 1 and $maxLimit.');
  }
  final offset = options.offset;
  if (offset != null && offset < 0) {
    throw _invalid('search offset must be 0 or more.');
  }
  final vector = options.vector;
  if (vector != null) {
    if (vector.field.trim().isEmpty) {
      throw _invalid('The search vector requires a non-empty field name.');
    }
    if (vector.vector.isEmpty || vector.vector.any((value) => !value.isFinite)) {
      throw _invalid('The search vector must be a non-empty list of finite numbers.');
    }
  }
}

String? tryBuildSearchGetQuery(String query, SearchOptions? options, {required bool idsOnly}) {
  final pairs = <String>[];
  if (idsOnly) {
    pairs
      ..add('idsOnly')
      ..add('true');
  }
  if (options == null) {
    pairs
      ..add('q')
      ..add(query);
  } else {
    if (options.vector != null) {
      return null;
    }
    final include = encodeSimpleIncludes(options.include);
    final select = encodeSimpleSelect(options.select);
    if (identical(include, unrepresentable) || identical(select, unrepresentable)) {
      return null;
    }
    void add(String key, String? value) {
      if (value != null) {
        pairs
          ..add(key)
          ..add(value);
      }
    }

    final languages = options.languages;
    final limit = options.limit;
    final offset = options.offset;
    add('include', include);
    add('includeTotal', options.includeTotal == false ? 'false' : null);
    add(
      'languages',
      languages == null || languages.isEmpty ? null : languages.map((language) => language.wireValue).join(','),
    );
    add('limit', limit == null || limit == _defaultSearchLimit ? null : limit.toString());
    add('match', options.match == SearchMatch.any ? 'any' : null);
    add('offset', offset == null || offset == 0 ? null : offset.toString());
    add('q', query);
    add('scores', options.scores == true && !idsOnly ? 'true' : null);
    add('select', select);
    final where = options.where;
    if (where != null) {
      final buffer = StringBuffer();
      if (!writeCanonicalFilterJson(buffer, where)) {
        return null;
      }
      add('where', buffer.toString());
    }
  }
  final encoded = encodeQueryPairs(pairs);
  return encoded.length - 1 > maxGetQueryLength ? null : encoded;
}

JsonMap buildSearchBody(String query, SearchOptions? options, {required bool idsOnly}) {
  final include = options?.include;
  final select = options?.select;
  final languages = options?.languages;
  return <String, Object?>{
    'query': query,
    if (idsOnly) 'idsOnly': true,
    if (options?.match != null) 'match': options!.match!.wireValue,
    if (languages != null && languages.isNotEmpty)
      'languages': <String>[for (final language in languages) language.wireValue],
    if (options?.scores != null && !idsOnly) 'scores': options!.scores,
    if (options?.vector != null) 'vector': options!.vector!.toJson(),
    if (options?.limit != null) 'limit': options!.limit,
    if (options?.offset != null) 'offset': options!.offset,
    if (options?.where != null) 'where': options!.where!.toJson(),
    if (include != null && include.isNotEmpty) 'include': <JsonMap>[for (final spec in include) spec.toJson()],
    if (select != null && select.isNotEmpty) 'select': select,
    if (options?.includeTotal != null) 'includeTotal': options!.includeTotal,
  };
}

TerraScaleError _invalid(String message) => TerraScaleError(
      kind: TerraScaleErrorKind.invalid,
      code: 'validation_error',
      message: message,
    );
