import 'dart:convert';

import 'path.dart';

const String readTokenHeader = 'x-terrascale-read-token';
const int edgeReadTokenRefreshMarginSeconds = 30;

final RegExp _eligibleReadPathPattern = RegExp(
  r'^(?:/projects/([^/?]+))?/databases/[^/?]+/collections/[^/?]+/(?:documents(?:/[^/?]+)?|count|search)$',
);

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
  if (raw == null || raw.isEmpty || raw.contains('\r') || raw.contains('\n') || !isValidHeaderValue(raw)) {
    return null;
  }
  final parts = raw.split('.');
  if (parts.length != 3 || parts[0] != 'v0' || parts[1].isEmpty || parts[2].isEmpty) {
    return null;
  }
  final Object? parsed;
  try {
    final decoded = utf8.decode(base64Url.decode(base64Url.normalize(parts[1])));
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
      final stale = _entries.entries.where((e) => e.value.token == token).map((e) => e.key).toList(growable: false);
      for (final key in stale) {
        _entries.remove(key);
      }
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

String? eligibleReadProjectKey(String method, String path) {
  if (method != 'GET') {
    return null;
  }
  final queryIndex = path.indexOf('?');
  final route = queryIndex < 0 ? path : path.substring(0, queryIndex);
  final match = _eligibleReadPathPattern.firstMatch(route);
  if (match == null) {
    return null;
  }
  final segment = match.group(1);
  if (segment == null || segment.isEmpty) {
    return '';
  }
  try {
    return Uri.decodeComponent(segment);
  } catch (_) {
    return segment;
  }
}

bool isInferredProjectPath(String path) => path.startsWith('/databases/');
