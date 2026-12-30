part of 'terrascale.dart';

final class TelemetryCaptureErrorResult {
  final String id;
  const TelemetryCaptureErrorResult({required this.id});
  factory TelemetryCaptureErrorResult.fromJson(Json data) => TelemetryCaptureErrorResult(
    id: data["id"] as String
  );
  Json toJson() => {"id": id};
}

TelemetryCaptureErrorResult telemetryCaptureError({required String message, required String type, String? level, String? stack, List<String>? fingerprint, Json? tags, Json? extra}) {
  final reply = hostCall("ts_telemetry", "captureError", {"message": message, "type": type, if (level != null) "level": level, if (stack != null) "stack": stack, if (fingerprint != null) "fingerprint": fingerprint, if (tags != null) "tags": tags, if (extra != null) "extra": extra});
  return TelemetryCaptureErrorResult.fromJson(reply.meta as Json);
}

Json telemetryEvent({required String name, Json? properties}) {
  final reply = hostCall("ts_telemetry", "event", {"name": name, if (properties != null) "properties": properties});
  return reply.meta as Json;
}

Json telemetryMetric({required String name, required String kind, required num value, Json? tags}) {
  final reply = hostCall("ts_telemetry", "metric", {"name": name, "kind": kind, "value": value, if (tags != null) "tags": tags});
  return reply.meta as Json;
}

final class TelemetrySpanResult {
  final bool accepted;
  const TelemetrySpanResult({required this.accepted});
  factory TelemetrySpanResult.fromJson(Json data) => TelemetrySpanResult(
    accepted: data["accepted"] as bool
  );
  Json toJson() => {"accepted": accepted};
}

TelemetrySpanResult telemetrySpan({required String name, required int startAgoUs, required int durationUs, String? parent, Json? attributes}) {
  final reply = hostCall("ts_telemetry", "span", {"name": name, "startAgoUs": startAgoUs, "durationUs": durationUs, if (parent != null) "parent": parent, if (attributes != null) "attributes": attributes});
  return TelemetrySpanResult.fromJson(reply.meta as Json);
}
