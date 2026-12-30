import 'errors.dart';
import 'filter.dart';
import 'models.dart';

const int maxVectorSearchLimit = 1000;

final class VectorSearchOptions {
  const VectorSearchOptions({
    this.where,
    this.limit,
    this.request,
  });

  final FilterNode? where;
  final int? limit;
  final RequestOptions? request;
}

final class VectorSearchHit {
  const VectorSearchHit({
    required this.id,
    required this.score,
  });

  factory VectorSearchHit.fromJson(Object? json) {
    if (json is! Map<String, Object?>) {
      throw _parseError(json);
    }
    final id = json['id'];
    final score = json['score'];
    if (id is! String || score is! num) {
      throw _parseError(json);
    }
    return VectorSearchHit(id: id, score: score.toDouble());
  }

  final String id;
  final double score;

  static TerraScaleError _parseError(Object? json) => TerraScaleError(
        kind: TerraScaleErrorKind.parse,
        code: 'parse_error',
        message: 'Expected a vector search hit JSON object with id and score.',
        cause: json,
      );
}

final class VectorSearchResponse {
  VectorSearchResponse({required List<VectorSearchHit> items}) : items = List<VectorSearchHit>.unmodifiable(items);

  factory VectorSearchResponse.fromJson(JsonMap json) {
    final rawItems = json['items'];
    if (rawItems is! List<Object?>) {
      throw TerraScaleError(
        kind: TerraScaleErrorKind.parse,
        code: 'parse_error',
        message: 'Expected a VectorSearchResponse JSON object with items.',
        cause: json,
      );
    }
    return VectorSearchResponse(items: rawItems.map(VectorSearchHit.fromJson).toList(growable: false));
  }

  final List<VectorSearchHit> items;
}

JsonMap buildVectorSearchBody(String field, List<num> vector, VectorSearchOptions? options) {
  if (field.trim().isEmpty) {
    throw _invalid('vectorSearch requires a non-empty field name.');
  }
  if (vector.isEmpty || vector.any((value) => !value.isFinite)) {
    throw _invalid('vectorSearch requires a non-empty vector of finite numbers.');
  }
  final limit = options?.limit;
  if (limit != null && (limit < 1 || limit > maxVectorSearchLimit)) {
    throw _invalid('vectorSearch limit must be between 1 and $maxVectorSearchLimit.');
  }
  final where = options?.where;
  return <String, Object?>{
    'field': field,
    'vector': List<num>.of(vector, growable: false),
    if (where != null) 'where': where.toJson(),
    if (limit != null) 'limit': limit,
  };
}

TerraScaleError _invalid(String message) => TerraScaleError(
      kind: TerraScaleErrorKind.invalid,
      code: 'validation_error',
      message: message,
    );
