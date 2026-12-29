import 'errors.dart';
import 'models.dart';

typedef QueueDecoder<T> = T Function(Object? json);
typedef QueueEncoder<T> = Object? Function(T value);

const String queueCodeLeaseLost = 'lease_lost';
const int maxQueueBodyBytes = 256 * 1024;
const int maxQueueBatch = 250;
const int maxQueueReceive = 100;
const int maxQueueWaitMs = 30000;
const int maxQueueVisibilitySeconds = 3600;
const int maxQueueAttempts = 100;
const int maxQueueDelayMs = 7 * 86400000;
const int maxQueueErrorLength = 2000;
const int maxQueueReplayIds = 100;
const int maxQueueResourceNameLength = 96;
const int defaultQueueWaitMs = 20000;
const int defaultQueueVisibilitySeconds = 30;

enum QueueMessageState {
  ready('ready'),
  delayed('delayed'),
  inFlight('in_flight'),
  dead('dead');

  const QueueMessageState(this.wireValue);

  final String wireValue;

  static QueueMessageState fromWire(String value) {
    return switch (value) {
      'ready' => QueueMessageState.ready,
      'delayed' => QueueMessageState.delayed,
      'in_flight' => QueueMessageState.inFlight,
      'dead' => QueueMessageState.dead,
      _ => throw TerraScaleError(
          kind: TerraScaleErrorKind.parse,
          code: 'parse_error',
          message: 'Unknown queue message state: $value',
        ),
    };
  }
}

enum QueuePurgeState {
  ready('ready'),
  delayed('delayed'),
  dead('dead');

  const QueuePurgeState(this.wireValue);

  final String wireValue;
}

final class QueueStats {
  const QueueStats({
    required this.name,
    required this.ready,
    required this.delayed,
    required this.inFlight,
    required this.dead,
    required this.expiredLeases,
    this.oldestReadyAt,
    this.oldestExpiredLeaseAt,
    this.lastReceivedAt,
    required this.maxAttempts,
    required this.visibilitySeconds,
    required this.enqueued,
    required this.acknowledged,
  });

  factory QueueStats.fromJson(JsonMap json) {
    return QueueStats(
      name: requireQueueString(json, 'name'),
      ready: requireQueueInt(json, 'ready'),
      delayed: requireQueueInt(json, 'delayed'),
      inFlight: requireQueueInt(json, 'inFlight'),
      dead: requireQueueInt(json, 'dead'),
      expiredLeases: requireQueueInt(json, 'expiredLeases'),
      oldestReadyAt: optionalQueueString(json, 'oldestReadyAt'),
      oldestExpiredLeaseAt: optionalQueueString(json, 'oldestExpiredLeaseAt'),
      lastReceivedAt: optionalQueueString(json, 'lastReceivedAt'),
      maxAttempts: requireQueueInt(json, 'maxAttempts'),
      visibilitySeconds: requireQueueInt(json, 'visibilitySeconds'),
      enqueued: requireQueueInt(json, 'enqueued'),
      acknowledged: requireQueueInt(json, 'acknowledged'),
    );
  }

  final String name;
  final int ready;
  final int delayed;
  final int inFlight;
  final int dead;
  final int expiredLeases;
  final String? oldestReadyAt;
  final String? oldestExpiredLeaseAt;
  final String? lastReceivedAt;
  final int maxAttempts;
  final int visibilitySeconds;
  final int enqueued;
  final int acknowledged;
}

final class QueueListResponse {
  QueueListResponse({
    required List<QueueStats> queues,
    this.nextCursor,
  }) : queues = List<QueueStats>.unmodifiable(queues);

  factory QueueListResponse.fromJson(JsonMap json) {
    final raw = json['queues'];
    if (raw is! List<Object?>) {
      throw queueParseError('Expected queues array in QueueListResponse.', json);
    }
    final items = <QueueStats>[
      for (final item in raw)
        QueueStats.fromJson(requireQueueMap(item, 'QueueListResponse.queues[]')),
    ];
    return QueueListResponse(
      queues: items,
      nextCursor: optionalQueueString(json, 'nextCursor'),
    );
  }

  final List<QueueStats> queues;
  final String? nextCursor;
}

final class QueueListOptions {
  const QueueListOptions({
    this.limit,
    this.cursor,
    this.request,
  });

  final int? limit;
  final String? cursor;
  final RequestOptions? request;
}

final class QueueConfiguration {
  const QueueConfiguration({
    this.maxAttempts,
    this.visibilitySeconds,
  });

  final int? maxAttempts;
  final int? visibilitySeconds;
}

final class QueueSendOptions {
  const QueueSendOptions({
    this.delayMs,
    this.deliverAt,
    this.deduplicationId,
    this.group,
    this.request,
    this.cancelSignal,
  });

  final int? delayMs;
  final Object? deliverAt;
  final String? deduplicationId;
  final String? group;
  final RequestOptions? request;
  final Future<void>? cancelSignal;
}

final class QueueBatchMessage<T> {
  const QueueBatchMessage({
    required this.body,
    this.delayMs,
    this.deliverAt,
    this.deduplicationId,
    this.group,
  });

  final T body;
  final int? delayMs;
  final Object? deliverAt;
  final String? deduplicationId;
  final String? group;
}

final class QueueSent {
  const QueueSent({
    required this.id,
    required this.duplicate,
  });

  factory QueueSent.fromJson(JsonMap json) {
    return QueueSent(
      id: requireQueueString(json, 'id'),
      duplicate: requireQueueBool(json, 'duplicate'),
    );
  }

  final String id;
  final bool duplicate;
}

final class QueueReceiveOptions {
  const QueueReceiveOptions({
    this.limit,
    this.waitMs,
    this.visibilitySeconds,
    this.request,
  });

  final int? limit;
  final int? waitMs;
  final int? visibilitySeconds;
  final RequestOptions? request;
}

final class QueueLeaseRef {
  const QueueLeaseRef({
    required this.id,
    required this.lease,
  });

  final String id;
  final String lease;
}

final class QueueAckBatchResponse {
  QueueAckBatchResponse({
    required this.acknowledged,
    required List<String> lost,
  }) : lost = List<String>.unmodifiable(lost);

  factory QueueAckBatchResponse.fromJson(JsonMap json) {
    final rawLost = json['lost'];
    final lost = <String>[];
    if (rawLost is List<Object?>) {
      for (final item in rawLost) {
        if (item is String) {
          lost.add(item);
        }
      }
    }
    return QueueAckBatchResponse(
      acknowledged: requireQueueInt(json, 'acknowledged'),
      lost: lost,
    );
  }

  final int acknowledged;
  final List<String> lost;
}

final class QueueMutation {
  const QueueMutation({
    required this.id,
    this.expiresAt,
  });

  factory QueueMutation.fromJson(JsonMap json) {
    return QueueMutation(
      id: requireQueueString(json, 'id'),
      expiresAt: optionalQueueString(json, 'expiresAt'),
    );
  }

  final String id;
  final String? expiresAt;
}

final class QueueRetryOptions {
  const QueueRetryOptions({
    this.delayMs,
    this.error,
    this.request,
  });

  final int? delayMs;
  final String? error;
  final RequestOptions? request;
}

final class QueueExtendOptions {
  const QueueExtendOptions({
    this.visibilitySeconds,
    this.request,
  });

  final int? visibilitySeconds;
  final RequestOptions? request;
}

final class QueueDeleteOptions {
  const QueueDeleteOptions({
    this.force = false,
    this.request,
  });

  final bool force;
  final RequestOptions? request;
}

final class QueueDeletedResponse {
  const QueueDeletedResponse({
    required this.name,
    required this.deleted,
    required this.deletedMessages,
  });

  factory QueueDeletedResponse.fromJson(JsonMap json) {
    return QueueDeletedResponse(
      name: requireQueueString(json, 'name'),
      deleted: requireQueueBool(json, 'deleted'),
      deletedMessages: requireQueueInt(json, 'deletedMessages'),
    );
  }

  final String name;
  final bool deleted;
  final int deletedMessages;
}

final class QueueBrowseOptions {
  const QueueBrowseOptions({
    this.state = QueueMessageState.ready,
    this.limit,
    this.cursor,
    this.request,
  });

  final QueueMessageState state;
  final int? limit;
  final String? cursor;
  final RequestOptions? request;
}

final class QueueMessageInfo<T> {
  const QueueMessageInfo({
    required this.id,
    required this.body,
    required this.state,
    this.group,
    required this.attempt,
    required this.enqueuedAt,
    this.dueAt,
    this.expiresAt,
    this.lastError,
    this.deadReason,
  });

  factory QueueMessageInfo.fromJson(JsonMap json, QueueDecoder<T> decodeBody) {
    return QueueMessageInfo<T>(
      id: requireQueueString(json, 'id'),
      body: decodeBody(json['body']),
      state: QueueMessageState.fromWire(requireQueueString(json, 'state')),
      group: optionalQueueString(json, 'group'),
      attempt: requireQueueInt(json, 'attempt'),
      enqueuedAt: requireQueueString(json, 'enqueuedAt'),
      dueAt: optionalQueueString(json, 'dueAt'),
      expiresAt: optionalQueueString(json, 'expiresAt'),
      lastError: optionalQueueString(json, 'lastError'),
      deadReason: optionalQueueString(json, 'deadReason'),
    );
  }

  final String id;
  final T body;
  final QueueMessageState state;
  final String? group;
  final int attempt;
  final String enqueuedAt;
  final String? dueAt;
  final String? expiresAt;
  final String? lastError;
  final String? deadReason;
}

final class QueueMessagesResponse<T> {
  QueueMessagesResponse({
    required List<QueueMessageInfo<T>> messages,
    this.nextCursor,
  }) : messages = List<QueueMessageInfo<T>>.unmodifiable(messages);

  final List<QueueMessageInfo<T>> messages;
  final String? nextCursor;
}

final class QueueReplayRequest {
  const QueueReplayRequest._({
    this.id,
    this.ids,
    this.all = false,
  });

  const QueueReplayRequest.single(String id) : this._(id: id);

  QueueReplayRequest.batch(List<String> ids)
      : this._(ids: List<String>.unmodifiable(ids));

  const QueueReplayRequest.all() : this._(all: true);

  final String? id;
  final List<String>? ids;
  final bool all;
}

final class QueueReplayResponse {
  QueueReplayResponse({
    required this.replayed,
    required List<String> notFound,
  }) : notFound = List<String>.unmodifiable(notFound);

  factory QueueReplayResponse.fromJson(JsonMap json) {
    final rawNotFound = json['notFound'];
    final notFound = <String>[];
    if (rawNotFound is List<Object?>) {
      for (final item in rawNotFound) {
        if (item is String) {
          notFound.add(item);
        }
      }
    }
    return QueueReplayResponse(
      replayed: requireQueueInt(json, 'replayed'),
      notFound: notFound,
    );
  }

  final int replayed;
  final List<String> notFound;
}

final class QueuePurgeResponse {
  const QueuePurgeResponse({required this.purged});

  factory QueuePurgeResponse.fromJson(JsonMap json) {
    return QueuePurgeResponse(purged: requireQueueInt(json, 'purged'));
  }

  final int purged;
}

TerraScaleError queueParseError(String message, Object? cause) {
  return TerraScaleError(
    kind: TerraScaleErrorKind.parse,
    code: 'parse_error',
    message: message,
    cause: cause,
  );
}

String requireQueueString(JsonMap json, String key) {
  final value = json[key];
  if (value is String) {
    return value;
  }
  throw queueParseError('Expected string field "$key".', json);
}

String? optionalQueueString(JsonMap json, String key) {
  final value = json[key];
  if (value == null) {
    return null;
  }
  if (value is String) {
    return value;
  }
  throw queueParseError('Expected optional string field "$key".', json);
}

int requireQueueInt(JsonMap json, String key) {
  final value = json[key];
  if (value is num) {
    return value.toInt();
  }
  throw queueParseError('Expected numeric field "$key".', json);
}

bool requireQueueBool(JsonMap json, String key) {
  final value = json[key];
  if (value is bool) {
    return value;
  }
  throw queueParseError('Expected boolean field "$key".', json);
}

JsonMap requireQueueMap(Object? value, String label) {
  if (value is Map<String, Object?>) {
    return value;
  }
  if (value is Map<Object?, Object?>) {
    return coerceJsonMap(value, label);
  }
  throw queueParseError('Expected JSON object for $label.', value);
}
