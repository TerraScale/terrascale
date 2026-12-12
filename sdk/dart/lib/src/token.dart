import 'dart:async';

import 'errors.dart';

final class TokenRequest {
  const TokenRequest({required this.refresh});

  final bool refresh;
}

typedef TokenProvider = FutureOr<String?> Function(TokenRequest request);

final class TokenSource {
  TokenSource(this._provider);

  final TokenProvider _provider;
  Future<String?>? _current;
  Future<String?>? _refreshing;
  String? _last;

  String? get last => _last;

  Future<String?> get() {
    final refreshing = _refreshing;
    if (refreshing != null) {
      return refreshing;
    }
    final existing = _current;
    if (existing != null) {
      return existing;
    }
    late final Future<String?> pending;
    pending = _call(false).whenComplete(() {
      if (identical(_current, pending)) {
        _current = null;
      }
    });
    _current = pending;
    return pending;
  }

  Future<String?> refresh() {
    final existing = _refreshing;
    if (existing != null) {
      return existing;
    }
    late final Future<String?> pending;
    pending = _call(true).whenComplete(() {
      if (identical(_refreshing, pending)) {
        _refreshing = null;
      }
    });
    _refreshing = pending;
    return pending;
  }

  Future<String?> _call(bool refresh) async {
    try {
      final raw = await _provider(TokenRequest(refresh: refresh));
      final normalized = raw == null || raw.isEmpty ? null : raw;
      _last = normalized;
      return normalized;
    } on TerraScaleError {
      rethrow;
    } catch (cause) {
      throw TerraScaleError(
        kind: TerraScaleErrorKind.network,
        code: 'token_unavailable',
        message: 'The token provider failed: $cause',
        cause: cause,
      );
    }
  }
}
