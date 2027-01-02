import 'dart:typed_data';

import 'package:http/http.dart' as http;

import 'errors.dart';
import 'models.dart';
import 'path.dart';
import 'transport.dart';

String resolveFilesUrl(String url, String? override) {
  if (override != null && override.isNotEmpty) return validateAndNormalizeBaseUrl(override);
  final base = validateAndNormalizeBaseUrl(url);
  final uri = Uri.parse(base);
  return uri.host == 'terrascale.tech' || uri.host == 'www.terrascale.tech'
      ? uri.replace(host: 'files.terrascale.tech').toString()
      : base;
}

Never _invalid(String message) =>
    throw TerraScaleError(kind: TerraScaleErrorKind.invalid, code: 'validation_error', message: message);

String _segment(String value) {
  if (value.trim().isEmpty || value.contains('/') || pathSegmentProblem(value) != null) _invalid('Invalid path segment.');
  return value;
}

T _field<T>(JsonMap json, String name) {
  return _checked<T>(json[name], name);
}

T _checked<T>(Object? value, String name) {
  if (value is T) return value;
  throw TerraScaleError(kind: TerraScaleErrorKind.parse, code: 'parse_error', message: 'Invalid response field $name.');
}

final class TenantInfo {
  TenantInfo._(JsonMap json) : id = _field(json, 'id');
  final String id;
}

final class BucketInfo {
  BucketInfo._(JsonMap json)
      : id = _field(json, 'id'),
        projectId = _field(json, 'projectId'),
        name = _field(json, 'name'),
        createdAt = _field(json, 'createdAt');
  final String id, projectId, name, createdAt;
}

final class ObjectInfo {
  ObjectInfo._(JsonMap json)
      : id = _field(json, 'id'),
        bucketId = _field(json, 'bucketId'),
        key = _field(json, 'key'),
        contentType = _field(json, 'contentType'),
        sizeBytes = _field(json, 'sizeBytes'),
        sha256 = _field(json, 'sha256'),
        updatedAt = _field(json, 'updatedAt');
  final String id, bucketId, key, contentType, sha256, updatedAt;
  final int sizeBytes;
}

final class DownloadedObject {
  DownloadedObject._(this.key, http.Response response)
      : bytes = response.bodyBytes,
        headers = Map.unmodifiable(response.headers),
        status = response.statusCode;
  final String key;
  final Uint8List bytes;
  final Map<String, String> headers;
  final int status;
  bool get partial => status == 206;
  bool get notModified => status == 304;
  String get contentType => headers['content-type'] ?? 'application/octet-stream';
  int? get contentLength => int.tryParse(headers['content-length'] ?? '');
  String? get contentRange => headers['content-range'];
  String? get etag => headers['etag'];
  String? get lastModified => headers['last-modified'];
  String? get sha256 => headers['x-terrascale-sha256'];
}

final class FilesPage<T> {
  FilesPage._(this.items, this.nextCursor);
  final List<T> items;
  final String? nextCursor;
}

final class FilesClient {
  FilesClient(this._transport, this._root, String? projectId)
      : projectId = projectId == null ? null : _segment(projectId),
        tenantId = null;
  FilesClient._(this._transport, this._root, this.projectId, this.tenantId);
  final TerraScaleTransport _transport;
  final String _root;
  final String? projectId, tenantId;

  FilesClient forTenant(String tenantId) {
    if (!RegExp(r'^[0-9a-f]{32}$').hasMatch(tenantId)) _invalid('tenantId must be 32 lowercase hexadecimal characters.');
    return FilesClient._(_transport, _root, projectId, tenantId);
  }

  Future<TenantInfo> ensureTenant(
      {required String type,
      required String externalId,
      required String displayName,
      Map<String, String>? attributes,
      RequestOptions? options}) async {
    if (type.trim().isEmpty || externalId.trim().isEmpty || displayName.trim().isEmpty)
      _invalid('Tenant fields cannot be blank.');
    return TenantInfo._(await _transport.requestJsonObject(
        method: 'POST',
        path: buildScopedPath(projectId, ['tenants']),
        idempotent: true,
        options: options,
        jsonBody: {
          'type': type,
          'externalId': externalId,
          'displayName': displayName,
          if (attributes != null) 'attributes': attributes
        }));
  }

  BucketHandle bucket(String name) => BucketHandle._(this, _segment(name));

  String _path([String? bucket, String? key]) => buildScopedPath(projectId, [
        if (tenantId != null) ...['tenants', tenantId!],
        'buckets',
        if (bucket != null) ...[_segment(bucket), 'objects'],
        if (key != null) ...key.split('/').map(_segment),
      ]);

  Uri _uri(String path, [Map<String, String?>? query]) => Uri.parse(buildRequestUrl(_root, path, query));

  Future<BucketInfo> createBucket(String name, {RequestOptions? options}) async {
    final path = _path();
    return BucketInfo._(await _transport.requestJsonObject(
        method: 'POST', path: path, prebuiltUri: _uri(path), jsonBody: {'name': _segment(name)}, options: options));
  }

  Future<DeletedResponse> _delete(String path, RequestOptions? options) async => DeletedResponse.fromJson(await _transport
      .requestJsonObject(method: 'DELETE', path: path, prebuiltUri: _uri(path), idempotent: true, options: options));

  Future<DeletedResponse> deleteBucket(String name, {RequestOptions? options}) =>
      _delete(appendPathSegment(_path(), _segment(name)), options);
  Future<DeletedResponse> deleteObject(String bucket, String key, {RequestOptions? options}) =>
      _delete(_path(bucket, key), options);

  Future<FilesPage<T>> _list<T>(
      String path, T Function(JsonMap) decode, int? limit, String? cursor, String? prefix, RequestOptions? options) async {
    final uri = _uri(path, {
      'limit': limit?.toString(),
      if (cursor != null && cursor.isNotEmpty) 'cursor': cursor,
      if (prefix != null && prefix.isNotEmpty) 'prefix': prefix
    });
    final json = await _transport.requestJsonObject(method: 'GET', path: path, prebuiltUri: uri, options: options);
    final items = _field<List<Object?>>(json, 'items');
    final next = json['nextCursor'];
    return FilesPage._(List<T>.unmodifiable(items.map((item) => decode(_checked<JsonMap>(item, 'item')))),
        next is String && next.isNotEmpty ? next : null);
  }

  Future<FilesPage<BucketInfo>> listBucketsPage({int? limit, String? cursor, RequestOptions? options}) =>
      _list(_path(), BucketInfo._, limit, cursor, null, options);
  Future<List<BucketInfo>> listBuckets({int? limit, String? cursor, RequestOptions? options}) async =>
      (await listBucketsPage(limit: limit, cursor: cursor, options: options)).items;
  Future<FilesPage<ObjectInfo>> listObjectsPage(String bucket,
          {int? limit, String? cursor, String? prefix, RequestOptions? options}) =>
      _list(_path(bucket), ObjectInfo._, limit, cursor, prefix, options);
  Future<List<ObjectInfo>> listObjects(String bucket,
          {int? limit, String? cursor, String? prefix, RequestOptions? options}) async =>
      (await listObjectsPage(bucket, limit: limit, cursor: cursor, prefix: prefix, options: options)).items;

  Future<ObjectInfo> putObject(String bucket, String key, List<int> body, {String? contentType, RequestOptions? options}) async {
    final path = _path(bucket, key);
    final headers = mergeHttpHeaders(options?.headers ?? const {}, {
      'content-type': contentType ?? findHeaderValue(options?.headers ?? const {}, 'content-type') ?? 'application/octet-stream'
    });
    return ObjectInfo._(await _transport.requestJsonObject(
        method: 'PUT',
        path: path,
        prebuiltUri: _uri(path),
        rawBodyBytes: Uint8List.fromList(body),
        idempotent: true,
        options: RequestOptions(headers: headers, timeout: options?.timeout, maxAttempts: options?.maxAttempts)));
  }

  Future<DownloadedObject> getObject(String bucket, String key, {RequestOptions? options}) async {
    final path = _path(bucket, key);
    final response =
        await _transport.requestJson(method: 'GET', path: path, prebuiltUri: _uri(path), binaryResponse: true, options: options);
    return DownloadedObject._(key, response as http.Response);
  }
}

final class BucketHandle {
  BucketHandle._(this._files, this.name);
  final FilesClient _files;
  final String name;
  Future<ObjectInfo> put(String key, List<int> body, {String? contentType, RequestOptions? options}) =>
      _files.putObject(name, key, body, contentType: contentType, options: options);
  Future<DownloadedObject> get(String key, {RequestOptions? options}) => _files.getObject(name, key, options: options);
  Future<List<ObjectInfo>> list({String? prefix, int? limit, String? cursor, RequestOptions? options}) =>
      _files.listObjects(name, prefix: prefix, limit: limit, cursor: cursor, options: options);
  Future<FilesPage<ObjectInfo>> listPage({String? prefix, int? limit, String? cursor, RequestOptions? options}) =>
      _files.listObjectsPage(name, prefix: prefix, limit: limit, cursor: cursor, options: options);
  Future<DeletedResponse> delete(String key, {RequestOptions? options}) => _files.deleteObject(name, key, options: options);
  Future<DeletedResponse> drop({RequestOptions? options}) => _files.deleteBucket(name, options: options);
}
