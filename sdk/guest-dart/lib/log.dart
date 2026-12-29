part of 'terrascale.dart';

final class LogWriteResult {
  final bool accepted;
  final bool truncated;
  const LogWriteResult({required this.accepted, required this.truncated});
  factory LogWriteResult.fromJson(Json data) => LogWriteResult(
    accepted: data["accepted"] as bool,
    truncated: data["truncated"] as bool
  );
  Json toJson() => {"accepted": accepted, "truncated": truncated};
}

LogWriteResult logWrite({required String level, required String message, Json? fields}) {
  final reply = hostCall("ts_log", "write", {"level": level, "message": message, if (fields != null) "fields": fields});
  return LogWriteResult.fromJson(reply.meta as Json);
}
