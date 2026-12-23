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

final class QueryPlan {
  const QueryPlan({
    required this.access,
    required this.index,
    required this.covering,
    required this.sorted,
    required this.warning,
    required this.summary,
  });

  factory QueryPlan.fromJson(Object? json) {
    if (json is! Map<String, Object?>) {
      throw _parseError(json);
    }
    final access = json['access'];
    final index = json['index'];
    final covering = json['covering'];
    final sorted = json['sorted'];
    final warning = json['warning'];
    final summary = json['summary'];
    if (access is! String || index is! String? || covering is! bool || sorted is! bool || warning is! String? || summary is! String) {
      throw _parseError(json);
    }
    return QueryPlan(
      access: access,
      index: index,
      covering: covering,
      sorted: sorted,
      warning: warning,
      summary: summary,
    );
  }

  final String access;
  final String? index;
  final bool covering;
  final bool sorted;
  final String? warning;
  final String summary;

  static TerraScaleError _parseError(Object? json) => TerraScaleError(
        kind: TerraScaleErrorKind.parse,
        code: 'parse_error',
        message: 'Expected a plan JSON object with access, index, covering, sorted and summary.',
        cause: json,
      );
}

final class AggregateResponse {
  AggregateResponse({required List<JsonMap> rows, this.numbers, this.plan}) : rows = List<JsonMap>.unmodifiable(rows);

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
    final rawPlan = json['plan'];
    return AggregateResponse(
      rows: rawRows.cast<JsonMap>().toList(growable: false),
      numbers: json['numbers'] == AggregateNumbers.text.wireValue ? AggregateNumbers.text : null,
      plan: rawPlan == null ? null : QueryPlan.fromJson(rawPlan),
    );
  }

  final List<JsonMap> rows;
  final AggregateNumbers? numbers;
  final QueryPlan? plan;
}

const String _aggregateNumbersIgnored =
    'The server ignored numbers: Text, so whole results could be rounded. Every server must run a version that supports it.';
const String _aggregateExplainIgnored = 'The server ignored explain: true. Every server must run a version that supports it.';

AggregateResponse checkAggregateAnswer(AggregateOptions? options, AggregateResponse answer) {
  if (options?.numbers == AggregateNumbers.text && answer.numbers != AggregateNumbers.text) {
    throw TerraScaleError(kind: TerraScaleErrorKind.parse, code: 'aggregate_option_ignored', message: _aggregateNumbersIgnored);
  }
  if ((options?.explain ?? false) && answer.plan == null) {
    throw TerraScaleError(kind: TerraScaleErrorKind.parse, code: 'aggregate_option_ignored', message: _aggregateExplainIgnored);
  }
  return answer;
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
