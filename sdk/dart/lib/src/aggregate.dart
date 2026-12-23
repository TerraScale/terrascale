import 'errors.dart';
import 'filter.dart';
import 'models.dart';

enum AggregateFunction {
  count('Count'),
  sum('Sum'),
  avg('Avg'),
  min('Min'),
  max('Max');

  const AggregateFunction(this.wireValue);

  final String wireValue;
}

enum AggregateNumbers {
  json('Json'),
  text('Text');

  const AggregateNumbers(this.wireValue);

  final String wireValue;
}

final class AggregateMetric {
  const AggregateMetric(this.as, this.function, {this.field});

  final String as;
  final AggregateFunction function;
  final String? field;

  JsonMap toJson() => <String, Object?>{
        'as': as,
        'function': function.wireValue,
        if (field != null) 'field': field,
      };
}

final class AggregateOptions {
  const AggregateOptions({
    this.where,
    this.groupBy,
    this.metrics,
    this.explain = false,
    this.numbers,
    this.request,
  });

  final FilterNode? where;
  final List<String>? groupBy;
  final List<AggregateMetric>? metrics;
  final bool explain;
  final AggregateNumbers? numbers;
  final RequestOptions? request;
}

final class AggregateExplain {
  const AggregateExplain({
    required this.access,
    required this.index,
    required this.covering,
    required this.sortsGroups,
    required this.warning,
    required this.warningMessage,
  });

  factory AggregateExplain.fromJson(Object? json) {
    if (json is! Map<String, Object?>) {
      throw _parseError(json);
    }
    final access = json['access'];
    final index = json['index'];
    final covering = json['covering'];
    final sortsGroups = json['sortsGroups'];
    final warning = json['warning'];
    final warningMessage = json['warningMessage'];
    if (access is! String ||
        index is! String? ||
        covering is! bool ||
        sortsGroups is! bool ||
        warning is! String? ||
        warningMessage is! String?) {
      throw _parseError(json);
    }
    return AggregateExplain(
      access: access,
      index: index,
      covering: covering,
      sortsGroups: sortsGroups,
      warning: warning,
      warningMessage: warningMessage,
    );
  }

  final String access;
  final String? index;
  final bool covering;
  final bool sortsGroups;
  final String? warning;
  final String? warningMessage;

  static TerraScaleError _parseError(Object? json) => TerraScaleError(
        kind: TerraScaleErrorKind.parse,
        code: 'parse_error',
        message: 'Expected an aggregate explain JSON object with access, index, covering and sortsGroups.',
        cause: json,
      );
}

final class AggregateResponse {
  AggregateResponse({required List<JsonMap> rows, this.explain}) : rows = List<JsonMap>.unmodifiable(rows);

  factory AggregateResponse.fromJson(JsonMap json) {
    final rawRows = json['rows'];
    if (rawRows is! List<Object?> || rawRows.any((row) => row is! Map<String, Object?>)) {
      throw TerraScaleError(
        kind: TerraScaleErrorKind.parse,
        code: 'parse_error',
        message: 'Expected an AggregateResponse JSON object with rows.',
        cause: json,
      );
    }
    final rawExplain = json['explain'];
    return AggregateResponse(
      rows: rawRows.cast<JsonMap>().toList(growable: false),
      explain: rawExplain == null ? null : AggregateExplain.fromJson(rawExplain),
    );
  }

  final List<JsonMap> rows;
  final AggregateExplain? explain;
}

JsonMap buildAggregateBody(AggregateOptions? options) {
  final where = options?.where;
  final groupBy = options?.groupBy;
  final metrics = options?.metrics;
  final numbers = options?.numbers;
  return <String, Object?>{
    if (where != null) 'where': where.toJson(),
    if (groupBy != null) 'groupBy': List<String>.of(groupBy, growable: false),
    if (metrics != null) 'metrics': metrics.map((metric) => metric.toJson()).toList(growable: false),
    if (options?.explain ?? false) 'explain': true,
    if (numbers != null) 'numbers': numbers.wireValue,
  };
}
