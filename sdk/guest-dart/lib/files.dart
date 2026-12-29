part of 'terrascale.dart';

final class FilesPutResult {
  final String key;
  final int sizeBytes;
  final String sha256;
  final String contentType;
  final String etag;
  final String updatedAt;
  const FilesPutResult({required this.key, required this.sizeBytes, required this.sha256, required this.contentType, required this.etag, required this.updatedAt});
  factory FilesPutResult.fromJson(Json data) => FilesPutResult(
    key: data["key"] as String,
    sizeBytes: data["sizeBytes"] as int,
    sha256: data["sha256"] as String,
    contentType: data["contentType"] as String,
    etag: data["etag"] as String,
    updatedAt: data["updatedAt"] as String
  );
  Json toJson() => {"key": key, "sizeBytes": sizeBytes, "sha256": sha256, "contentType": contentType, "etag": etag, "updatedAt": updatedAt};
}

FilesPutResult filesPut({required String bucket, required String key, String? contentType, Object? ifNoneMatch, Uint8List? body}) {
  final reply = hostCall("ts_files", "put", {"bucket": bucket, "key": key, if (contentType != null) "contentType": contentType, if (ifNoneMatch != null) "ifNoneMatch": ifNoneMatch}, body);
  return FilesPutResult.fromJson(reply.meta as Json);
}

final class FilesGetResult {
  final String key;
  final int sizeBytes;
  final String sha256;
  final String contentType;
  final String etag;
  final String updatedAt;
  const FilesGetResult({required this.key, required this.sizeBytes, required this.sha256, required this.contentType, required this.etag, required this.updatedAt});
  factory FilesGetResult.fromJson(Json data) => FilesGetResult(
    key: data["key"] as String,
    sizeBytes: data["sizeBytes"] as int,
    sha256: data["sha256"] as String,
    contentType: data["contentType"] as String,
    etag: data["etag"] as String,
    updatedAt: data["updatedAt"] as String
  );
  Json toJson() => {"key": key, "sizeBytes": sizeBytes, "sha256": sha256, "contentType": contentType, "etag": etag, "updatedAt": updatedAt};
}

Binary<FilesGetResult> filesGet({required String bucket, required String key, int? offset, int? length}) {
  final reply = hostCall("ts_files", "get", {"bucket": bucket, "key": key, if (offset != null) "offset": offset, if (length != null) "length": length});
  return Binary(FilesGetResult.fromJson(reply.meta as Json), reply.body);
}

FilesPutResult? filesHead({required String bucket, required String key}) {
  final reply = hostCall("ts_files", "head", {"bucket": bucket, "key": key});
  return reply.meta == null ? null : FilesPutResult.fromJson(reply.meta as Json);
}

final class FilesListResult {
  final List<FilesPutResult> items;
  final String? nextCursor;
  const FilesListResult({required this.items, this.nextCursor});
  factory FilesListResult.fromJson(Json data) => FilesListResult(
    items: (data["items"] as List).map((e) => FilesPutResult.fromJson(e as Json)).toList(),
    nextCursor: data["nextCursor"] == null ? null : data["nextCursor"] as String
  );
  Json toJson() => {"items": items, if (nextCursor != null) "nextCursor": nextCursor};
}

FilesListResult filesList({required String bucket, String? prefix, int? limit, String? cursor}) {
  final reply = hostCall("ts_files", "list", {"bucket": bucket, if (prefix != null) "prefix": prefix, if (limit != null) "limit": limit, if (cursor != null) "cursor": cursor});
  return FilesListResult.fromJson(reply.meta as Json);
}

DbDeleteResult filesDelete({required String bucket, required String key}) {
  final reply = hostCall("ts_files", "delete", {"bucket": bucket, "key": key});
  return DbDeleteResult.fromJson(reply.meta as Json);
}
