part of 'terrascale.dart';

final class JobsScheduleResult {
  final String id;
  final String dueAt;
  final bool deduplicated;
  const JobsScheduleResult({required this.id, required this.dueAt, required this.deduplicated});
  factory JobsScheduleResult.fromJson(Json data) => JobsScheduleResult(
    id: data["id"] as String,
    dueAt: data["dueAt"] as String,
    deduplicated: data["deduplicated"] as bool
  );
  Json toJson() => {"id": id, "dueAt": dueAt, "deduplicated": deduplicated};
}

JobsScheduleResult jobsSchedule({required String export, Object? payload, Object? runAt, num? delaySeconds, int? maxAttempts, String? dedupeKey}) {
  final reply = hostCall("ts_jobs", "schedule", {"export": export, if (payload != null) "payload": payload, if (runAt != null) "runAt": runAt, if (delaySeconds != null) "delaySeconds": delaySeconds, if (maxAttempts != null) "maxAttempts": maxAttempts, if (dedupeKey != null) "dedupeKey": dedupeKey});
  return JobsScheduleResult.fromJson(reply.meta as Json);
}

final class JobsCancelResult {
  final String id;
  final bool cancelled;
  final bool alreadyCancelled;
  const JobsCancelResult({required this.id, required this.cancelled, required this.alreadyCancelled});
  factory JobsCancelResult.fromJson(Json data) => JobsCancelResult(
    id: data["id"] as String,
    cancelled: data["cancelled"] as bool,
    alreadyCancelled: data["alreadyCancelled"] as bool
  );
  Json toJson() => {"id": id, "cancelled": cancelled, "alreadyCancelled": alreadyCancelled};
}

JobsCancelResult jobsCancel({required String id}) {
  final reply = hostCall("ts_jobs", "cancel", {"id": id});
  return JobsCancelResult.fromJson(reply.meta as Json);
}

final class JobsGetResult {
  final String id;
  final String export;
  final Object? payload;
  final String dueAt;
  final String state;
  final int attempts;
  final int maxAttempts;
  final String createdAt;
  final String updatedAt;
  final String? dedupeKey;
  final String? lastError;
  final String? finishedAt;
  const JobsGetResult({required this.id, required this.export, this.payload, required this.dueAt, required this.state, required this.attempts, required this.maxAttempts, required this.createdAt, required this.updatedAt, this.dedupeKey, this.lastError, this.finishedAt});
  factory JobsGetResult.fromJson(Json data) => JobsGetResult(
    id: data["id"] as String,
    export: data["export"] as String,
    payload: data["payload"] == null ? null : data["payload"] as Object,
    dueAt: data["dueAt"] as String,
    state: data["state"] as String,
    attempts: data["attempts"] as int,
    maxAttempts: data["maxAttempts"] as int,
    createdAt: data["createdAt"] as String,
    updatedAt: data["updatedAt"] as String,
    dedupeKey: data["dedupeKey"] == null ? null : data["dedupeKey"] as String,
    lastError: data["lastError"] == null ? null : data["lastError"] as String,
    finishedAt: data["finishedAt"] == null ? null : data["finishedAt"] as String
  );
  Json toJson() => {"id": id, "export": export, if (payload != null) "payload": payload, "dueAt": dueAt, "state": state, "attempts": attempts, "maxAttempts": maxAttempts, "createdAt": createdAt, "updatedAt": updatedAt, if (dedupeKey != null) "dedupeKey": dedupeKey, if (lastError != null) "lastError": lastError, if (finishedAt != null) "finishedAt": finishedAt};
}

JobsGetResult jobsGet({required String id}) {
  final reply = hostCall("ts_jobs", "get", {"id": id});
  return JobsGetResult.fromJson(reply.meta as Json);
}
