part of 'terrascale.dart';

final class QueuesSendResult {
  final String id;
  final String? visibleAt;
  final bool deduplicated;
  final String? state;
  const QueuesSendResult({required this.id, this.visibleAt, required this.deduplicated, this.state});
  factory QueuesSendResult.fromJson(Json data) => QueuesSendResult(
    id: data["id"] as String,
    visibleAt: data["visibleAt"] == null ? null : data["visibleAt"] as String,
    deduplicated: data["deduplicated"] as bool,
    state: data["state"] == null ? null : data["state"] as String
  );
  Json toJson() => {"id": id, if (visibleAt != null) "visibleAt": visibleAt, "deduplicated": deduplicated, if (state != null) "state": state};
}

QueuesSendResult queuesSend({String? database, required String queue, Object? payload, num? delaySeconds, String? dedupeKey}) {
  final reply = hostCall("ts_queues", "send", {if (database != null) "database": database, "queue": queue, if (payload != null) "payload": payload, if (delaySeconds != null) "delaySeconds": delaySeconds, if (dedupeKey != null) "dedupeKey": dedupeKey});
  return QueuesSendResult.fromJson(reply.meta as Json);
}

final class QueuesReceiveResultMessagesItem {
  final String id;
  final String queue;
  final Object? payload;
  final int attempt;
  final int maxAttempts;
  final String enqueuedAt;
  final String expiresAt;
  final String lease;
  final String? key;
  final String? lastError;
  const QueuesReceiveResultMessagesItem({required this.id, required this.queue, this.payload, required this.attempt, required this.maxAttempts, required this.enqueuedAt, required this.expiresAt, required this.lease, this.key, this.lastError});
  factory QueuesReceiveResultMessagesItem.fromJson(Json data) => QueuesReceiveResultMessagesItem(
    id: data["id"] as String,
    queue: data["queue"] as String,
    payload: data["payload"] == null ? null : data["payload"] as Object,
    attempt: data["attempt"] as int,
    maxAttempts: data["maxAttempts"] as int,
    enqueuedAt: data["enqueuedAt"] as String,
    expiresAt: data["expiresAt"] as String,
    lease: data["lease"] as String,
    key: data["key"] == null ? null : data["key"] as String,
    lastError: data["lastError"] == null ? null : data["lastError"] as String
  );
  Json toJson() => {"id": id, "queue": queue, if (payload != null) "payload": payload, "attempt": attempt, "maxAttempts": maxAttempts, "enqueuedAt": enqueuedAt, "expiresAt": expiresAt, "lease": lease, if (key != null) "key": key, if (lastError != null) "lastError": lastError};
}

final class QueuesReceiveResult {
  final List<QueuesReceiveResultMessagesItem> messages;
  const QueuesReceiveResult({required this.messages});
  factory QueuesReceiveResult.fromJson(Json data) => QueuesReceiveResult(
    messages: (data["messages"] as List).map((e) => QueuesReceiveResultMessagesItem.fromJson(e as Json)).toList()
  );
  Json toJson() => {"messages": messages};
}

QueuesReceiveResult queuesReceive({String? database, required String queue, int? max, num? leaseSeconds}) {
  final reply = hostCall("ts_queues", "receive", {if (database != null) "database": database, "queue": queue, if (max != null) "max": max, if (leaseSeconds != null) "leaseSeconds": leaseSeconds});
  return QueuesReceiveResult.fromJson(reply.meta as Json);
}

final class QueuesAckResult {
  final String id;
  final bool acked;
  const QueuesAckResult({required this.id, required this.acked});
  factory QueuesAckResult.fromJson(Json data) => QueuesAckResult(
    id: data["id"] as String,
    acked: data["acked"] as bool
  );
  Json toJson() => {"id": id, "acked": acked};
}

QueuesAckResult queuesAck({String? database, required String queue, required String id, required String lease}) {
  final reply = hostCall("ts_queues", "ack", {if (database != null) "database": database, "queue": queue, "id": id, "lease": lease});
  return QueuesAckResult.fromJson(reply.meta as Json);
}

final class QueuesRetryResult {
  final String id;
  final bool retried;
  final int? attempt;
  final String? visibleAt;
  final bool? deadLettered;
  final String? reason;
  final int? attempts;
  const QueuesRetryResult({required this.id, required this.retried, this.attempt, this.visibleAt, this.deadLettered, this.reason, this.attempts});
  factory QueuesRetryResult.fromJson(Json data) => QueuesRetryResult(
    id: data["id"] as String,
    retried: data["retried"] as bool,
    attempt: data["attempt"] == null ? null : data["attempt"] as int,
    visibleAt: data["visibleAt"] == null ? null : data["visibleAt"] as String,
    deadLettered: data["deadLettered"] == null ? null : data["deadLettered"] as bool,
    reason: data["reason"] == null ? null : data["reason"] as String,
    attempts: data["attempts"] == null ? null : data["attempts"] as int
  );
  Json toJson() => {"id": id, "retried": retried, if (attempt != null) "attempt": attempt, if (visibleAt != null) "visibleAt": visibleAt, if (deadLettered != null) "deadLettered": deadLettered, if (reason != null) "reason": reason, if (attempts != null) "attempts": attempts};
}

QueuesRetryResult queuesRetry({String? database, required String queue, required String id, required String lease, num? delaySeconds, String? error}) {
  final reply = hostCall("ts_queues", "retry", {if (database != null) "database": database, "queue": queue, "id": id, "lease": lease, if (delaySeconds != null) "delaySeconds": delaySeconds, if (error != null) "error": error});
  return QueuesRetryResult.fromJson(reply.meta as Json);
}

final class QueuesDeadLetterResult {
  final String id;
  final bool deadLettered;
  final String reason;
  final int attempts;
  const QueuesDeadLetterResult({required this.id, required this.deadLettered, required this.reason, required this.attempts});
  factory QueuesDeadLetterResult.fromJson(Json data) => QueuesDeadLetterResult(
    id: data["id"] as String,
    deadLettered: data["deadLettered"] as bool,
    reason: data["reason"] as String,
    attempts: data["attempts"] as int
  );
  Json toJson() => {"id": id, "deadLettered": deadLettered, "reason": reason, "attempts": attempts};
}

QueuesDeadLetterResult queuesDeadLetter({String? database, required String queue, required String id, required String lease, String? reason}) {
  final reply = hostCall("ts_queues", "deadLetter", {if (database != null) "database": database, "queue": queue, "id": id, "lease": lease, if (reason != null) "reason": reason});
  return QueuesDeadLetterResult.fromJson(reply.meta as Json);
}

final class QueuesExtendResult {
  final String id;
  final String lease;
  final String expiresAt;
  const QueuesExtendResult({required this.id, required this.lease, required this.expiresAt});
  factory QueuesExtendResult.fromJson(Json data) => QueuesExtendResult(
    id: data["id"] as String,
    lease: data["lease"] as String,
    expiresAt: data["expiresAt"] as String
  );
  Json toJson() => {"id": id, "lease": lease, "expiresAt": expiresAt};
}

QueuesExtendResult queuesExtend({String? database, required String queue, required String id, required String lease, required num leaseSeconds}) {
  final reply = hostCall("ts_queues", "extend", {if (database != null) "database": database, "queue": queue, "id": id, "lease": lease, "leaseSeconds": leaseSeconds});
  return QueuesExtendResult.fromJson(reply.meta as Json);
}
