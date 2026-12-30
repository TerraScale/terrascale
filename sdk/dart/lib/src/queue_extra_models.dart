import 'models.dart';
import 'queue_models.dart';
import 'queue_wire.dart' show queueInvalid;

final class QueuePercentiles {
  const QueuePercentiles({
    this.p50Ms,
    this.p95Ms,
    this.p99Ms,
    this.samples = 0,
  });

  factory QueuePercentiles.fromJson(JsonMap json) {
    return QueuePercentiles(
      p50Ms: _optionalDouble(json, 'p50Ms'),
      p95Ms: _optionalDouble(json, 'p95Ms'),
      p99Ms: _optionalDouble(json, 'p99Ms'),
      samples: _optionalInt(json, 'samples'),
    );
  }

  final double? p50Ms;
  final double? p95Ms;
  final double? p99Ms;
  final int samples;
}

final class QueueMetricTotals {
  const QueueMetricTotals({
    this.sent = 0,
    this.received = 0,
    this.acknowledged = 0,
    this.retried = 0,
    this.leasesExpired = 0,
    this.deadLettered = 0,
    this.replayed = 0,
    this.purged = 0,
    this.bytesSent = 0,
    this.waitMs = const QueuePercentiles(),
    this.processMs = const QueuePercentiles(),
  });

  factory QueueMetricTotals.fromJson(JsonMap json) {
    return QueueMetricTotals(
      sent: _optionalInt(json, 'sent'),
      received: _optionalInt(json, 'received'),
      acknowledged: _optionalInt(json, 'acknowledged'),
      retried: _optionalInt(json, 'retried'),
      leasesExpired: _optionalInt(json, 'leasesExpired'),
      deadLettered: _optionalInt(json, 'deadLettered'),
      replayed: _optionalInt(json, 'replayed'),
      purged: _optionalInt(json, 'purged'),
      bytesSent: _optionalInt(json, 'bytesSent'),
      waitMs: _parsePercentiles(json['waitMs']),
      processMs: _parsePercentiles(json['processMs']),
    );
  }

  final int sent;
  final int received;
  final int acknowledged;
  final int retried;
  final int leasesExpired;
  final int deadLettered;
  final int replayed;
  final int purged;
  final int bytesSent;
  final QueuePercentiles waitMs;
  final QueuePercentiles processMs;
}

final class QueueMetricsSeriesPoint {
  const QueueMetricsSeriesPoint({
    required this.bucketStart,
    this.sent = 0,
    this.received = 0,
    this.acknowledged = 0,
    this.retried = 0,
    this.leasesExpired = 0,
    this.deadLettered = 0,
    this.replayed = 0,
    this.purged = 0,
    this.bytesSent = 0,
    this.ready = 0,
    this.delayed = 0,
    this.inFlight = 0,
    this.dead = 0,
    this.oldestReadyAgeMs,
    this.lastReceivedAt,
    this.waitMs = const QueuePercentiles(),
    this.processMs = const QueuePercentiles(),
  });

  factory QueueMetricsSeriesPoint.fromJson(JsonMap json) {
    return QueueMetricsSeriesPoint(
      bucketStart: requireQueueString(json, 'bucketStart'),
      sent: _optionalInt(json, 'sent'),
      received: _optionalInt(json, 'received'),
      acknowledged: _optionalInt(json, 'acknowledged'),
      retried: _optionalInt(json, 'retried'),
      leasesExpired: _optionalInt(json, 'leasesExpired'),
      deadLettered: _optionalInt(json, 'deadLettered'),
      replayed: _optionalInt(json, 'replayed'),
      purged: _optionalInt(json, 'purged'),
      bytesSent: _optionalInt(json, 'bytesSent'),
      ready: _optionalInt(json, 'ready'),
      delayed: _optionalInt(json, 'delayed'),
      inFlight: _optionalInt(json, 'inFlight'),
      dead: _optionalInt(json, 'dead'),
      oldestReadyAgeMs: _nullableInt(json, 'oldestReadyAgeMs'),
      lastReceivedAt: optionalQueueString(json, 'lastReceivedAt'),
      waitMs: _parsePercentiles(json['waitMs']),
      processMs: _parsePercentiles(json['processMs']),
    );
  }

  final String bucketStart;
  final int sent;
  final int received;
  final int acknowledged;
  final int retried;
  final int leasesExpired;
  final int deadLettered;
  final int replayed;
  final int purged;
  final int bytesSent;
  final int ready;
  final int delayed;
  final int inFlight;
  final int dead;
  final int? oldestReadyAgeMs;
  final String? lastReceivedAt;
  final QueuePercentiles waitMs;
  final QueuePercentiles processMs;
}

final class AnalyticsNodeCoverage {
  const AnalyticsNodeCoverage({required this.node, required this.region});

  factory AnalyticsNodeCoverage.fromJson(JsonMap json) {
    return AnalyticsNodeCoverage(
      node: requireQueueString(json, 'node'),
      region: requireQueueString(json, 'region'),
    );
  }

  final String node;
  final String region;
}

final class AnalyticsMissingNode {
  const AnalyticsMissingNode({
    required this.node,
    required this.region,
    required this.since,
    required this.reason,
  });

  factory AnalyticsMissingNode.fromJson(JsonMap json) {
    return AnalyticsMissingNode(
      node: requireQueueString(json, 'node'),
      region: requireQueueString(json, 'region'),
      since: requireQueueString(json, 'since'),
      reason: requireQueueString(json, 'reason'),
    );
  }

  final String node;
  final String region;
  final String since;
  final String reason;
}

final class AnalyticsCoverage {
  AnalyticsCoverage({
    required this.complete,
    required List<AnalyticsNodeCoverage> nodes,
    required List<AnalyticsMissingNode> missing,
  })  : nodes = List<AnalyticsNodeCoverage>.unmodifiable(nodes),
        missing = List<AnalyticsMissingNode>.unmodifiable(missing);

  factory AnalyticsCoverage.fromJson(JsonMap json) {
    final rawNodes = json['nodes'];
    final rawMissing = json['missing'];
    return AnalyticsCoverage(
      complete: requireQueueBool(json, 'complete'),
      nodes: rawNodes is List<Object?>
          ? <AnalyticsNodeCoverage>[
              for (final item in rawNodes)
                AnalyticsNodeCoverage.fromJson(requireQueueMap(item, 'coverage.nodes[]')),
            ]
          : const <AnalyticsNodeCoverage>[],
      missing: rawMissing is List<Object?>
          ? <AnalyticsMissingNode>[
              for (final item in rawMissing)
                AnalyticsMissingNode.fromJson(requireQueueMap(item, 'coverage.missing[]')),
            ]
          : const <AnalyticsMissingNode>[],
    );
  }

  final bool complete;
  final List<AnalyticsNodeCoverage> nodes;
  final List<AnalyticsMissingNode> missing;
}

final class QueueMetricsResponse {
  QueueMetricsResponse({
    required this.projectId,
    required this.database,
    required this.queue,
    required this.range,
    this.observedAt,
    required this.totals,
    required this.previousTotals,
    required List<QueueMetricsSeriesPoint> series,
    this.coverage,
  }) : series = List<QueueMetricsSeriesPoint>.unmodifiable(series);

  factory QueueMetricsResponse.fromJson(JsonMap json) {
    final rawSeries = json['series'];
    final rawCov = json['coverage'];
    return QueueMetricsResponse(
      projectId: requireQueueString(json, 'projectId'),
      database: requireQueueString(json, 'database'),
      queue: requireQueueString(json, 'queue'),
      range: requireQueueString(json, 'range'),
      observedAt: optionalQueueString(json, 'observedAt'),
      totals: QueueMetricTotals.fromJson(requireQueueMap(json['totals'], 'totals')),
      previousTotals: QueueMetricTotals.fromJson(requireQueueMap(json['previousTotals'], 'previousTotals')),
      series: rawSeries is List<Object?>
          ? <QueueMetricsSeriesPoint>[
              for (final item in rawSeries)
                QueueMetricsSeriesPoint.fromJson(requireQueueMap(item, 'series[]')),
            ]
          : const <QueueMetricsSeriesPoint>[],
      coverage: rawCov == null ? null : AnalyticsCoverage.fromJson(requireQueueMap(rawCov, 'coverage')),
    );
  }

  final String projectId;
  final String database;
  final String queue;
  final String range;
  final String? observedAt;
  final QueueMetricTotals totals;
  final QueueMetricTotals previousTotals;
  final List<QueueMetricsSeriesPoint> series;
  final AnalyticsCoverage? coverage;
}

final class QueueErrorGroup {
  const QueueErrorGroup({
    required this.signature,
    required this.count,
    required this.firstSeenAt,
    required this.lastSeenAt,
    required this.exampleMessageId,
    this.exampleError,
  });

  factory QueueErrorGroup.fromJson(JsonMap json) {
    return QueueErrorGroup(
      signature: requireQueueString(json, 'signature'),
      count: requireQueueInt(json, 'count'),
      firstSeenAt: requireQueueString(json, 'firstSeenAt'),
      lastSeenAt: requireQueueString(json, 'lastSeenAt'),
      exampleMessageId: requireQueueString(json, 'exampleMessageId'),
      exampleError: optionalQueueString(json, 'exampleError'),
    );
  }

  final String signature;
  final int count;
  final String firstSeenAt;
  final String lastSeenAt;
  final String exampleMessageId;
  final String? exampleError;
}

final class QueueErrorsResponse {
  QueueErrorsResponse({
    required this.projectId,
    required this.database,
    required this.queue,
    required this.scanned,
    required this.truncated,
    required List<QueueErrorGroup> groups,
  }) : groups = List<QueueErrorGroup>.unmodifiable(groups);

  factory QueueErrorsResponse.fromJson(JsonMap json) {
    final rawGroups = json['groups'];
    return QueueErrorsResponse(
      projectId: requireQueueString(json, 'projectId'),
      database: requireQueueString(json, 'database'),
      queue: requireQueueString(json, 'queue'),
      scanned: requireQueueInt(json, 'scanned'),
      truncated: requireQueueBool(json, 'truncated'),
      groups: rawGroups is List<Object?>
          ? <QueueErrorGroup>[
              for (final item in rawGroups)
                QueueErrorGroup.fromJson(requireQueueMap(item, 'groups[]')),
            ]
          : const <QueueErrorGroup>[],
    );
  }

  final String projectId;
  final String database;
  final String queue;
  final int scanned;
  final bool truncated;
  final List<QueueErrorGroup> groups;
}

enum ProjectQueueSort {
  problems('problems'),
  depth('depth'),
  throughput('throughput'),
  failures('failures'),
  name('name');

  const ProjectQueueSort(this.wireValue);

  final String wireValue;
}

final class ProjectQueueListOptions {
  const ProjectQueueListOptions({
    this.limit,
    this.cursor,
    this.database,
    this.search,
    this.sort,
    this.request,
  });

  final int? limit;
  final String? cursor;
  final String? database;
  final String? search;
  final ProjectQueueSort? sort;
  final RequestOptions? request;
}

final class ProjectQueueEntry {
  const ProjectQueueEntry({
    required this.database,
    required this.name,
    this.ready = 0,
    this.delayed = 0,
    this.inFlight = 0,
    this.dead = 0,
    this.oldestReadyAgeMs,
    this.lastReceivedAt,
    this.sent24h = 0,
    this.received24h = 0,
    this.acknowledged24h = 0,
    this.retried24h = 0,
    this.leasesExpired24h = 0,
    this.deadLettered24h = 0,
    this.replayed24h = 0,
    this.purged24h = 0,
    this.bytesSent24h = 0,
    this.waitP95Ms,
    this.processP95Ms,
    required this.observedAt,
    this.sentHourly24h,
  });

  factory ProjectQueueEntry.fromJson(JsonMap json) {
    final rawHourly = json['sentHourly24h'];
    return ProjectQueueEntry(
      database: requireQueueString(json, 'database'),
      name: requireQueueString(json, 'name'),
      ready: _optionalInt(json, 'ready'),
      delayed: _optionalInt(json, 'delayed'),
      inFlight: _optionalInt(json, 'inFlight'),
      dead: _optionalInt(json, 'dead'),
      oldestReadyAgeMs: _nullableInt(json, 'oldestReadyAgeMs'),
      lastReceivedAt: optionalQueueString(json, 'lastReceivedAt'),
      sent24h: _optionalInt(json, 'sent24h'),
      received24h: _optionalInt(json, 'received24h'),
      acknowledged24h: _optionalInt(json, 'acknowledged24h'),
      retried24h: _optionalInt(json, 'retried24h'),
      leasesExpired24h: _optionalInt(json, 'leasesExpired24h'),
      deadLettered24h: _optionalInt(json, 'deadLettered24h'),
      replayed24h: _optionalInt(json, 'replayed24h'),
      purged24h: _optionalInt(json, 'purged24h'),
      bytesSent24h: _optionalInt(json, 'bytesSent24h'),
      waitP95Ms: _optionalDouble(json, 'waitP95Ms'),
      processP95Ms: _optionalDouble(json, 'processP95Ms'),
      observedAt: requireQueueString(json, 'observedAt'),
      sentHourly24h: rawHourly is List<Object?>
          ? List<int>.unmodifiable(rawHourly.whereType<num>().map((n) => n.toInt()))
          : null,
    );
  }

  final String database;
  final String name;
  final int ready;
  final int delayed;
  final int inFlight;
  final int dead;
  final int? oldestReadyAgeMs;
  final String? lastReceivedAt;
  final int sent24h;
  final int received24h;
  final int acknowledged24h;
  final int retried24h;
  final int leasesExpired24h;
  final int deadLettered24h;
  final int replayed24h;
  final int purged24h;
  final int bytesSent24h;
  final double? waitP95Ms;
  final double? processP95Ms;
  final String observedAt;
  final List<int>? sentHourly24h;
}

final class ProjectQueueOther {
  const ProjectQueueOther({
    this.sent24h = 0,
    this.acknowledged24h = 0,
    this.deadLettered24h = 0,
    this.ready = 0,
    this.delayed = 0,
    this.inFlight = 0,
    this.dead = 0,
  });

  factory ProjectQueueOther.fromJson(JsonMap json) {
    return ProjectQueueOther(
      sent24h: _optionalInt(json, 'sent24h'),
      acknowledged24h: _optionalInt(json, 'acknowledged24h'),
      deadLettered24h: _optionalInt(json, 'deadLettered24h'),
      ready: _optionalInt(json, 'ready'),
      delayed: _optionalInt(json, 'delayed'),
      inFlight: _optionalInt(json, 'inFlight'),
      dead: _optionalInt(json, 'dead'),
    );
  }

  final int sent24h;
  final int acknowledged24h;
  final int deadLettered24h;
  final int ready;
  final int delayed;
  final int inFlight;
  final int dead;
}

final class ProjectQueuesResponse {
  ProjectQueuesResponse({
    required this.projectId,
    required List<ProjectQueueEntry> queues,
    this.nextCursor,
    this.observedAt,
    this.coverage,
    this.other,
  }) : queues = List<ProjectQueueEntry>.unmodifiable(queues);

  factory ProjectQueuesResponse.fromJson(JsonMap json) {
    final rawQueues = json['queues'];
    final rawCov = json['coverage'];
    final rawOther = json['other'];
    return ProjectQueuesResponse(
      projectId: requireQueueString(json, 'projectId'),
      queues: rawQueues is List<Object?>
          ? <ProjectQueueEntry>[
              for (final item in rawQueues)
                ProjectQueueEntry.fromJson(requireQueueMap(item, 'queues[]')),
            ]
          : const <ProjectQueueEntry>[],
      nextCursor: optionalQueueString(json, 'nextCursor'),
      observedAt: optionalQueueString(json, 'observedAt'),
      coverage: rawCov == null ? null : AnalyticsCoverage.fromJson(requireQueueMap(rawCov, 'coverage')),
      other: rawOther == null ? null : ProjectQueueOther.fromJson(requireQueueMap(rawOther, 'other')),
    );
  }

  final String projectId;
  final List<ProjectQueueEntry> queues;
  final String? nextCursor;
  final String? observedAt;
  final AnalyticsCoverage? coverage;
  final ProjectQueueOther? other;
}

final class QueueRankingItem {
  const QueueRankingItem({
    required this.database,
    required this.name,
    this.sent = 0,
    this.acknowledged = 0,
    this.retried = 0,
    this.leasesExpired = 0,
    this.deadLettered = 0,
    this.bytesSent = 0,
    this.waitP95Ms,
    this.processP95Ms,
    this.ready = 0,
    this.dead = 0,
  });

  factory QueueRankingItem.fromJson(JsonMap json) {
    return QueueRankingItem(
      database: requireQueueString(json, 'database'),
      name: requireQueueString(json, 'name'),
      sent: _optionalInt(json, 'sent'),
      acknowledged: _optionalInt(json, 'acknowledged'),
      retried: _optionalInt(json, 'retried'),
      leasesExpired: _optionalInt(json, 'leasesExpired'),
      deadLettered: _optionalInt(json, 'deadLettered'),
      bytesSent: _optionalInt(json, 'bytesSent'),
      waitP95Ms: _optionalDouble(json, 'waitP95Ms'),
      processP95Ms: _optionalDouble(json, 'processP95Ms'),
      ready: _optionalInt(json, 'ready'),
      dead: _optionalInt(json, 'dead'),
    );
  }

  final String database;
  final String name;
  final int sent;
  final int acknowledged;
  final int retried;
  final int leasesExpired;
  final int deadLettered;
  final int bytesSent;
  final double? waitP95Ms;
  final double? processP95Ms;
  final int ready;
  final int dead;
}

final class ProjectQueueMetricsResponse {
  ProjectQueueMetricsResponse({
    required this.projectId,
    required this.range,
    this.database,
    this.observedAt,
    required this.totals,
    required this.previousTotals,
    required List<QueueMetricsSeriesPoint> series,
    required List<QueueRankingItem> topByVolume,
    required List<QueueRankingItem> topByFailures,
    required List<QueueRankingItem> topByWaitingTime,
    this.coverage,
  })  : series = List<QueueMetricsSeriesPoint>.unmodifiable(series),
        topByVolume = List<QueueRankingItem>.unmodifiable(topByVolume),
        topByFailures = List<QueueRankingItem>.unmodifiable(topByFailures),
        topByWaitingTime = List<QueueRankingItem>.unmodifiable(topByWaitingTime);

  factory ProjectQueueMetricsResponse.fromJson(JsonMap json) {
    final rawSeries = json['series'];
    final rawCov = json['coverage'];
    return ProjectQueueMetricsResponse(
      projectId: requireQueueString(json, 'projectId'),
      range: requireQueueString(json, 'range'),
      database: optionalQueueString(json, 'database'),
      observedAt: optionalQueueString(json, 'observedAt'),
      totals: QueueMetricTotals.fromJson(requireQueueMap(json['totals'], 'totals')),
      previousTotals: QueueMetricTotals.fromJson(requireQueueMap(json['previousTotals'], 'previousTotals')),
      series: rawSeries is List<Object?>
          ? <QueueMetricsSeriesPoint>[
              for (final item in rawSeries)
                QueueMetricsSeriesPoint.fromJson(requireQueueMap(item, 'series[]')),
            ]
          : const <QueueMetricsSeriesPoint>[],
      topByVolume: _parseRanking(json['topByVolume']),
      topByFailures: _parseRanking(json['topByFailures']),
      topByWaitingTime: _parseRanking(json['topByWaitingTime']),
      coverage: rawCov == null ? null : AnalyticsCoverage.fromJson(requireQueueMap(rawCov, 'coverage')),
    );
  }

  final String projectId;
  final String range;
  final String? database;
  final String? observedAt;
  final QueueMetricTotals totals;
  final QueueMetricTotals previousTotals;
  final List<QueueMetricsSeriesPoint> series;
  final List<QueueRankingItem> topByVolume;
  final List<QueueRankingItem> topByFailures;
  final List<QueueRankingItem> topByWaitingTime;
  final AnalyticsCoverage? coverage;
}

enum TransactionOpKind {
  create('Create'),
  update('Update'),
  upsert('Upsert'),
  delete('Delete'),
  enqueue('Enqueue'),
  ack('Ack'),
  publish('Publish'),
  check('Check');

  const TransactionOpKind(this.wireValue);

  final String wireValue;
}

final class TransactionOperation {
  const TransactionOperation({
    required this.op,
    required this.collection,
    this.id,
    this.data,
    this.ifExists = false,
    this.ifUpdatedAt,
  });

  factory TransactionOperation.enqueue({
    required String queue,
    required Object? body,
    int? delayMs,
    String? deliverAt,
    String? deduplicationId,
    String? group,
  }) {
    final payload = <String, Object?>{
      'body': body,
      if (delayMs != null) 'delayMs': delayMs,
      if (deliverAt != null) 'deliverAt': deliverAt,
      if (deduplicationId != null) 'deduplicationId': deduplicationId,
      if (group != null) 'group': group,
    };
    return TransactionOperation(
      op: TransactionOpKind.enqueue,
      collection: queue,
      data: payload,
    );
  }

  factory TransactionOperation.publish({
    required String topic,
    required Object? body,
    String? deduplicationId,
    String? group,
    int? priority,
    int? expiresInMs,
  }) {
    return TransactionOperation(
      op: TransactionOpKind.publish,
      collection: topic,
      data: <String, Object?>{
        'body': body,
        if (deduplicationId != null) 'deduplicationId': deduplicationId,
        if (group != null) 'group': group,
        if (priority != null) 'priority': priority,
        if (expiresInMs != null) 'expiresInMs': expiresInMs,
      },
    );
  }

  factory TransactionOperation.ack({
    required String queue,
    required String id,
    required String lease,
  }) {
    return TransactionOperation(
      op: TransactionOpKind.ack,
      collection: queue,
      id: id,
      data: <String, Object?>{'lease': lease},
    );
  }

  factory TransactionOperation.check({
    required String collection,
    required String id,
    required String ifUpdatedAt,
  }) {
    _requireCheck(id, ifUpdatedAt);
    return TransactionOperation(
      op: TransactionOpKind.check,
      collection: collection,
      id: id,
      ifUpdatedAt: ifUpdatedAt,
    );
  }

  static void _requireCheck(String? id, String? ifUpdatedAt) {
    if (id == null || id.isEmpty || ifUpdatedAt == null || ifUpdatedAt.isEmpty) {
      throw queueInvalid('A check requires a document id and the updatedAt text of the document you read.');
    }
  }

  final TransactionOpKind op;
  final String collection;
  final String? id;
  final Object? data;
  final bool ifExists;
  final String? ifUpdatedAt;

  JsonMap toJson() {
    if (op == TransactionOpKind.check) {
      _requireCheck(id, ifUpdatedAt);
    }
    return <String, Object?>{
      'op': op.wireValue,
      'collection': collection,
      if (id != null) 'id': id,
      if (data != null) 'data': data,
      if (ifExists) 'ifExists': true,
      if (ifUpdatedAt != null) 'ifUpdatedAt': ifUpdatedAt,
    };
  }
}

final class TransactionResultItem {
  const TransactionResultItem({
    required this.op,
    required this.collection,
    required this.id,
    this.document,
    this.missing = false,
    this.updatedAt,
  });

  factory TransactionResultItem.fromJson(JsonMap json) {
    final rawDoc = json['document'];
    return TransactionResultItem(
      op: requireQueueString(json, 'op'),
      collection: requireQueueString(json, 'collection'),
      id: requireQueueString(json, 'id'),
      document: rawDoc == null ? null : requireQueueMap(rawDoc, 'document'),
      missing: json['missing'] == true,
      updatedAt: optionalQueueString(json, 'updatedAt'),
    );
  }

  final String op;
  final String collection;
  final String id;
  final JsonMap? document;
  final bool missing;
  final String? updatedAt;
}

final class TransactionResponse {
  TransactionResponse({required List<TransactionResultItem> results})
      : results = List<TransactionResultItem>.unmodifiable(results);

  factory TransactionResponse.fromJson(JsonMap json) {
    final rawResults = json['results'];
    return TransactionResponse(
      results: rawResults is List<Object?>
          ? <TransactionResultItem>[
              for (final item in rawResults)
                TransactionResultItem.fromJson(requireQueueMap(item, 'results[]')),
            ]
          : const <TransactionResultItem>[],
    );
  }

  final List<TransactionResultItem> results;
}

List<QueueRankingItem> _parseRanking(Object? raw) {
  if (raw is! List<Object?>) {
    return const <QueueRankingItem>[];
  }
  return <QueueRankingItem>[
    for (final item in raw)
      QueueRankingItem.fromJson(requireQueueMap(item, 'ranking[]')),
  ];
}

QueuePercentiles _parsePercentiles(Object? raw) {
  if (raw == null) {
    return const QueuePercentiles();
  }
  return QueuePercentiles.fromJson(requireQueueMap(raw, 'percentiles'));
}

int _optionalInt(JsonMap json, String key) {
  final value = json[key];
  return value is num ? value.toInt() : 0;
}

int? _nullableInt(JsonMap json, String key) {
  final value = json[key];
  return value is num ? value.toInt() : null;
}

double? _optionalDouble(JsonMap json, String key) {
  final value = json[key];
  return value is num ? value.toDouble() : null;
}
