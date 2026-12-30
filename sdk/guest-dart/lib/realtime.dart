part of 'terrascale.dart';

final class RealtimePublishResult {
  final String delivered;
  const RealtimePublishResult({required this.delivered});
  factory RealtimePublishResult.fromJson(Json data) => RealtimePublishResult(
    delivered: data["delivered"] as String
  );
  Json toJson() => {"delivered": delivered};
}

RealtimePublishResult realtimePublish({required String room, required String event, Object? data, Uint8List? body}) {
  final reply = hostCall("ts_realtime", "publish", {"room": room, "event": event, if (data != null) "data": data}, body);
  return RealtimePublishResult.fromJson(reply.meta as Json);
}

final class RealtimePurgeCacheResult {
  final String delivered;
  final int purged;
  const RealtimePurgeCacheResult({required this.delivered, required this.purged});
  factory RealtimePurgeCacheResult.fromJson(Json data) => RealtimePurgeCacheResult(
    delivered: data["delivered"] as String,
    purged: data["purged"] as int
  );
  Json toJson() => {"delivered": delivered, "purged": purged};
}

RealtimePurgeCacheResult realtimePurgeCache({List<String>? tags, List<String>? paths}) {
  final reply = hostCall("ts_realtime", "purgeCache", {if (tags != null) "tags": tags, if (paths != null) "paths": paths});
  return RealtimePurgeCacheResult.fromJson(reply.meta as Json);
}
