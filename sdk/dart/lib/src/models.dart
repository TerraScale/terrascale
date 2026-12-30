import 'dart:collection';

import 'errors.dart';

typedef JsonMap = Map<String, Object?>;
typedef DocumentDecoder<T> = T Function(JsonMap json);
typedef DocumentEncoder<T> = JsonMap Function(T value);

enum SortDirection {
  asc('Asc'),
  desc('Desc');

  const SortDirection(this.wireValue);

  final String wireValue;
}

final class SortSpec {
  const SortSpec({
    required this.field,
    this.direction = SortDirection.asc,
  });

  factory SortSpec.parse(String shorthand) {
    final trimmed = shorthand.trim();
    if (trimmed.startsWith('-')) {
      return SortSpec(field: trimmed.substring(1), direction: SortDirection.desc);
    }
    if (trimmed.startsWith('+')) {
      return SortSpec(field: trimmed.substring(1), direction: SortDirection.asc);
    }
    return SortSpec(field: trimmed, direction: SortDirection.asc);
  }

  final String field;
  final SortDirection direction;

  JsonMap toJson() => <String, Object?>{
        'field': field,
        'direction': direction.wireValue,
      };
}

final class StoredDocument<T> {
  const StoredDocument({
    required this.id,
    required this.createdAt,
    required this.updatedAt,
    required this.data,
    this.score,
  });

  factory StoredDocument.fromJson(JsonMap json, DocumentDecoder<T> decodeData) {
    final id = json['id'];
    final createdAt = json['createdAt'];
    final updatedAt = json['updatedAt'];
    final rawData = json['data'];
    final score = json['score'];
    if (id is! String || createdAt is! String || updatedAt is! String || rawData is! Map<Object?, Object?>) {
      throw TerraScaleError(
        kind: TerraScaleErrorKind.parse,
        code: 'parse_error',
        message: 'Expected a StoredDocument JSON object with id, createdAt, updatedAt, and data.',
        cause: json,
      );
    }
    final dataMap = rawData is JsonMap ? rawData : coerceJsonMap(rawData, 'StoredDocument.data');
    return StoredDocument<T>(
      id: id,
      createdAt: createdAt,
      updatedAt: updatedAt,
      data: decodeData(dataMap),
      score: score is num ? score.toDouble() : null,
    );
  }

  final String id;
  final String createdAt;
  final String updatedAt;
  final T data;
  final double? score;
}

final class QueryResponse<T> {
  QueryResponse({
    required List<StoredDocument<T>> items,
    required this.total,
    required this.limit,
    required this.offset,
    this.nextCursor,
  }) : items = List<StoredDocument<T>>.unmodifiable(items);

  QueryResponse._wrap({
    required List<StoredDocument<T>> items,
    required this.total,
    required this.limit,
    required this.offset,
    this.nextCursor,
  }) : items = UnmodifiableListView<StoredDocument<T>>(items);

  factory QueryResponse.fromJson(JsonMap json, DocumentDecoder<T> decodeData) {
    final rawItems = json['items'];
    final total = json['total'];
    final limit = json['limit'];
    final offset = json['offset'];
    final nextCursor = json['nextCursor'];
    if (rawItems is! List<Object?> || total is! num || limit is! num || offset is! num) {
      throw TerraScaleError(
        kind: TerraScaleErrorKind.parse,
        code: 'parse_error',
        message: 'Expected a QueryResponse JSON object with items, total, limit, and offset.',
        cause: json,
      );
    }
    if (nextCursor is! String?) {
      throw TerraScaleError(
        kind: TerraScaleErrorKind.parse,
        code: 'parse_error',
        message: 'Expected nextCursor in QueryResponse to be a string or null.',
        cause: json,
      );
    }
    final count = rawItems.length;
    final List<StoredDocument<T>> items;
    if (count == 0) {
      items = const <Never>[];
    } else {
      final decodedItems = List<StoredDocument<T>>.generate(
        count,
        (i) {
          final entry = rawItems[i];
          if (entry is! Map<Object?, Object?>) {
            throw TerraScaleError(
              kind: TerraScaleErrorKind.parse,
              code: 'parse_error',
              message: 'Expected each item in QueryResponse.items to be a JSON object.',
              cause: entry,
            );
          }
          final map = entry is JsonMap ? entry : coerceJsonMap(entry, 'QueryResponse.items[]');
          return StoredDocument<T>.fromJson(map, decodeData);
        },
        growable: false,
      );
      items = decodedItems;
    }
    return QueryResponse<T>._wrap(
      items: items,
      total: total.toInt(),
      limit: limit.toInt(),
      offset: offset.toInt(),
      nextCursor: nextCursor,
    );
  }

  final List<StoredDocument<T>> items;
  final int total;
  final int limit;
  final int offset;
  final String? nextCursor;
}

final class DeletedResponse {
  const DeletedResponse({
    required this.id,
    required this.deleted,
  });

  factory DeletedResponse.fromJson(JsonMap json) {
    final id = json['id'];
    final deleted = json['deleted'];
    if (id is! String || deleted is! bool) {
      throw TerraScaleError(
        kind: TerraScaleErrorKind.parse,
        code: 'parse_error',
        message: 'Expected a DeletedResponse JSON object with id and deleted.',
        cause: json,
      );
    }
    return DeletedResponse(id: id, deleted: deleted);
  }

  final String id;
  final bool deleted;
}

final class RequestOptions {
  const RequestOptions({
    this.timeout,
    this.maxAttempts,
    this.headers,
  });

  final Duration? timeout;
  final int? maxAttempts;
  final Map<String, String>? headers;
}

final class GetDocumentOptions {
  const GetDocumentOptions({
    this.include,
    this.select,
    this.request,
  });

  final List<String>? include;
  final List<String>? select;
  final RequestOptions? request;
}

final class WriteConditionOptions {
  const WriteConditionOptions({
    this.expectedUpdatedAt,
    this.request,
  });

  final Object? expectedUpdatedAt;
  final RequestOptions? request;
}

final class UpdateDocumentOptions {
  const UpdateDocumentOptions({
    this.expectedUpdatedAt,
    this.unset,
    this.request,
  });

  final Object? expectedUpdatedAt;
  final List<String>? unset;
  final RequestOptions? request;
}

String? resolveExpectedUpdatedAt(Object? value) {
  if (value == null) {
    return null;
  }
  if (value is String) {
    return value;
  }
  throw TerraScaleError(
    kind: TerraScaleErrorKind.invalid,
    code: 'validation_error',
    message: 'expectedUpdatedAt must be the updatedAt text of the document you read. A DateTime loses its last digit and does not match.',
  );
}

JsonMap coerceJsonMap(Map<Object?, Object?> raw, String label) {
  if (raw is JsonMap) {
    return raw;
  }
  final result = <String, Object?>{};
  for (final entry in raw.entries) {
    final key = entry.key;
    if (key is! String) {
      throw TerraScaleError(
        kind: TerraScaleErrorKind.parse,
        code: 'parse_error',
        message: 'Expected string keys in $label.',
        cause: raw,
      );
    }
    result[key] = entry.value;
  }
  return result;
}
