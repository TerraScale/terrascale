import 'dart:convert';

import 'path.dart';

const String readTokenHeader = 'x-terrascale-read-token';
const int edgeReadTokenRefreshMarginSeconds = 30;

final class CachedReadToken {
  const CachedReadToken({
    required this.projectId,
    required this.token,
    required this.expiresAtSeconds,
    this.credential,
  });

  final String projectId;
  final String token;
  final int expiresAtSeconds;
  final String? credential;
}

CachedReadToken? parseEdgeReadToken(String? raw, {String? credential}) {
  if (raw == null || raw.isEmpty || !isValidHeaderValue(raw)) {
    return null;
  }
  final dot1 = raw.indexOf('.');
  if (dot1 != 2 || raw.codeUnitAt(0) != 0x76 || raw.codeUnitAt(1) != 0x30) {
    return null;
  }
  final dot2 = raw.indexOf('.', 3);
  if (dot2 <= 3 || dot2 == raw.length - 1 || raw.indexOf('.', dot2 + 1) >= 0) {
    return null;
  }
  final Object? parsed;
  try {
    final decoded = utf8.decode(base64Url.decode(base64Url.normalize(raw.substring(3, dot2))));
    parsed = jsonDecode(decoded);
  } catch (_) {
    return null;
  }
  if (parsed is! Map<Object?, Object?>) {
    return null;
  }
  final projectId = parsed['p'];
  final scope = parsed['s'];
  final exp = parsed['exp'];
  if (projectId is! String || projectId.isEmpty || scope != 'read' || exp is! int || exp <= 0) {
    return null;
  }
  return CachedReadToken(
    projectId: projectId,
    token: raw,
    expiresAtSeconds: exp,
    credential: credential,
  );
}

final class ReadTokenCache {
  final Map<String, CachedReadToken> _entries = <String, CachedReadToken>{};

  CachedReadToken? get(String projectKey, {required String? credential, int? nowSeconds}) {
    final now = nowSeconds ?? (DateTime.now().millisecondsSinceEpoch ~/ 1000);
    final entry = _entries[projectKey];
    if (entry == null || entry.credential != credential) {
      return null;
    }
    if (entry.expiresAtSeconds > now + edgeReadTokenRefreshMarginSeconds) {
      return entry;
    }
    _entries.remove(projectKey);
    return null;
  }

  void observe(String? raw, {required String? credential, required bool inferredProject, int? nowSeconds}) {
    final now = nowSeconds ?? (DateTime.now().millisecondsSinceEpoch ~/ 1000);
    final entry = parseEdgeReadToken(raw, credential: credential);
    if (entry == null || entry.expiresAtSeconds <= now + edgeReadTokenRefreshMarginSeconds) {
      return;
    }
    _put(entry.projectId, entry);
    if (inferredProject) {
      _put('', entry);
    }
  }

  void evict(String projectKey, String token) {
    final current = _entries[projectKey];
    if (current != null && current.token == token) {
      _entries.remove(projectKey);
    }
    if (projectKey.isEmpty) {
      _entries.removeWhere((_, entry) => entry.token == token);
      return;
    }
    final inferred = _entries[''];
    if (inferred != null && inferred.token == token) {
      _entries.remove('');
    }
  }

  void clear() {
    _entries.clear();
  }

  void _put(String key, CachedReadToken entry) {
    final existing = _entries[key];
    if (existing == null || existing.credential != entry.credential || entry.expiresAtSeconds >= existing.expiresAtSeconds) {
      _entries[key] = entry;
    }
  }
}

int _segmentEnd(String path, int start, int limit) {
  for (var i = start; i < limit; i++) {
    if (path.codeUnitAt(i) == 0x2F) {
      return i;
    }
  }
  return limit;
}

String? eligibleReadProjectKey(String method, String path) {
  if (method != 'GET') {
    return null;
  }
  final queryIndex = path.indexOf('?');
  final limit = queryIndex < 0 ? path.length : queryIndex;
  if (limit < 12) {
    return null;
  }
  var pos = 0;
  var projStart = 0;
  var projEnd = 0;
  if (path.startsWith('/projects/')) {
    projStart = 10;
    final slash = _segmentEnd(path, projStart, limit);
    if (slash == projStart || slash >= limit) {
      return null;
    }
    projEnd = slash;
    pos = slash;
  }
  if (pos + 11 > limit || !path.startsWith('/databases/', pos)) {
    return null;
  }
  final dbStart = pos + 11;
  final dbEnd = _segmentEnd(path, dbStart, limit);
  if (dbEnd == dbStart || dbEnd + 13 > limit || path.startsWith('tsdb_', dbStart) || !path.startsWith('/collections/', dbEnd)) {
    return null;
  }
  final colStart = dbEnd + 13;
  final colEnd = _segmentEnd(path, colStart, limit);
  if (colEnd == colStart || colEnd >= limit || path.codeUnitAt(colEnd) != 0x2F) {
    return null;
  }
  final tailStart = colEnd + 1;
  final tailLen = limit - tailStart;
  var valid = false;
  if (tailLen == 5 && path.startsWith('count', tailStart)) {
    valid = true;
  } else if (tailLen == 6 && path.startsWith('search', tailStart)) {
    valid = true;
  } else if (tailLen == 9 && path.startsWith('documents', tailStart)) {
    valid = true;
  } else if (tailLen > 10 && path.startsWith('documents/', tailStart)) {
    final docEnd = _segmentEnd(path, tailStart + 10, limit);
    valid = docEnd == limit;
  }
  if (!valid) {
    return null;
  }
  if (projEnd == 0) {
    return '';
  }
  final segment = path.substring(projStart, projEnd);
  if (segment.indexOf('%') < 0) {
    return segment;
  }
  try {
    return Uri.decodeComponent(segment);
  } catch (_) {
    return segment;
  }
}

bool isInferredProjectPath(String path) => path.startsWith('/databases/');
