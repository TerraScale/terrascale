import 'dart:async';
import 'dart:convert';
import 'dart:math' as math;

import 'package:http/http.dart' as http;

import 'errors.dart';
import 'models.dart';
import 'path.dart';
import 'token.dart';

const Duration defaultRequestTimeout = Duration(seconds: 30);
const int defaultMaxAttempts = 3;
const int maxRetryAfterSeconds = 5;
const int _baseRetryDelayMs = 100;
const int _maxRetryDelayMs = 2000;
const String bookmarkHeader = 'x-terrascale-bookmark';

final class TerraScaleTransport {
  TerraScaleTransport({
    required String baseUrl,
    String? token,
    TokenSource? tokenSource,
    bool exclusiveToken = false,
    Map<String, String>? headers,
    Duration? timeout = defaultRequestTimeout,
    int maxAttempts = defaultMaxAttempts,
    String? bookmark,
    bool forwardBookmarks = true,
    http.Client? httpClient,
    bool ownsHttpClient = false,
  })  : baseUrl = validateAndNormalizeBaseUrl(baseUrl),
        _token = token,
        _tokenSource = tokenSource,
        _exclusiveToken = exclusiveToken,
        _defaultHeaders = _validateAndCopyHeaders(headers),
        _timeout = timeout,
        _maxAttempts = maxAttempts < 1 ? 1 : maxAttempts,
        _bookmark = bookmark == null || bookmark.trim().isEmpty ? null : bookmark.trim(),
        _forwardBookmarks = forwardBookmarks,
        _httpClient = httpClient ?? http.Client(),
        _ownsHttpClient = httpClient == null ? true : ownsHttpClient,
        _random = math.Random();

  final String baseUrl;
  String? _token;
  final TokenSource? _tokenSource;
  final bool _exclusiveToken;
  final Map<String, String> _defaultHeaders;
  final Duration? _timeout;
  final int _maxAttempts;
  String? _bookmark;
  final bool _forwardBookmarks;
  final http.Client _httpClient;
  final bool _ownsHttpClient;
  final math.Random _random;
  int _sessionRevision = 1;
  final StreamController<void> _sessionChanges = StreamController<void>.broadcast(sync: true);

  String? get token => _token;

  int get sessionRevision => _sessionRevision;

  Stream<void> get sessionChanges => _sessionChanges.stream;

  String? get bookmark => _bookmark;

  void setBookmark(String? value) {
    final trimmed = value?.trim();
    _bookmark = trimmed == null || trimmed.isEmpty ? null : trimmed;
  }

  void setToken(String? value) {
    final changed = value != _token;
    if (changed) {
      _sessionRevision++;
    }
    _token = value;
    if (changed) {
      _sessionChanges.add(null);
    }
  }

  TerraScaleTransport withToken(String? value) {
    return TerraScaleTransport(
      baseUrl: baseUrl,
      token: value,
      exclusiveToken: true,
      headers: _defaultHeaders,
      timeout: _timeout,
      maxAttempts: _maxAttempts,
      bookmark: _bookmark,
      forwardBookmarks: _forwardBookmarks,
      httpClient: _httpClient,
      ownsHttpClient: false,
    );
  }

  TerraScaleTransport withHeaders(Map<String, String> headers) {
    final validated = _validateAndCopyHeaders(headers);
    final merged = <String, String>{..._defaultHeaders};
    for (final entry in validated.entries) {
      merged.removeWhere((key, _) => key.toLowerCase() == entry.key.toLowerCase());
      merged[entry.key] = entry.value;
    }
    return TerraScaleTransport(
      baseUrl: baseUrl,
      token: _token,
      tokenSource: _tokenSource,
      exclusiveToken: _exclusiveToken,
      headers: merged,
      timeout: _timeout,
      maxAttempts: _maxAttempts,
      bookmark: _bookmark,
      forwardBookmarks: _forwardBookmarks,
      httpClient: _httpClient,
      ownsHttpClient: false,
    );
  }

  void close() {
    unawaited(_sessionChanges.close());
    if (_ownsHttpClient) {
      _httpClient.close();
    }
  }

  Future<http.StreamedResponse> openEventStream({
    required String path,
    required Object jsonBody,
    RequestOptions? options,
  }) async {
    final requestHeaders = _mergeHeaders(_defaultHeaders, options?.headers);
    final hasAuthOverride = _hasHeader(requestHeaders, 'authorization');
    final hasBookmarkHeader = _hasHeader(requestHeaders, bookmarkHeader);
    final encodedBody = _encodeJsonBody(jsonBody);
    final uri = Uri.parse(buildRequestUrl(baseUrl, path, null));
    final timeout = options?.timeout ?? _timeout;
    final startRevision = _sessionRevision;
    var refreshed = false;
    String? renewedToken;

    for (;;) {
      if (_sessionRevision != startRevision) {
        throw TerraScaleError(
          kind: TerraScaleErrorKind.aborted,
          code: 'aborted',
          message: 'Request was aborted because the session token changed.',
        );
      }
      final resolvedAuth = await _resolveToken(renewedToken: renewedToken);
      if (resolvedAuth.token != null && !isValidHeaderValue(resolvedAuth.token!)) {
        throw TerraScaleError(
          kind: resolvedAuth.fromProvider ? TerraScaleErrorKind.network : TerraScaleErrorKind.invalid,
          code: resolvedAuth.fromProvider ? 'token_unavailable' : 'invalid_request',
          message: resolvedAuth.fromProvider
              ? 'The token provider returned a token that is not a valid HTTP header value.'
              : 'The supplied token is not a valid HTTP header value; the request was not sent.',
        );
      }
      final headers = <String, String>{...requestHeaders};
      headers.removeWhere((key, _) => key.toLowerCase() == 'accept');
      headers['accept'] = 'text/event-stream';
      if (!_hasHeader(headers, 'content-type')) {
        headers['content-type'] = 'application/json';
      }
      if (!hasAuthOverride && resolvedAuth.token != null) {
        headers['authorization'] = 'Bearer ${resolvedAuth.token}';
      }
      final currentBookmark = _bookmark;
      if (_forwardBookmarks && !hasBookmarkHeader && currentBookmark != null) {
        headers[bookmarkHeader] = currentBookmark;
      }
      final request = http.Request('POST', uri);
      request.headers.addAll(headers);
      request.bodyBytes = utf8.encode(encodedBody);

      final http.StreamedResponse response;
      try {
        final pending = _httpClient.send(request);
        response = timeout == null || timeout <= Duration.zero ? await pending : await pending.timeout(timeout);
      } on TimeoutException catch (cause) {
        throw TerraScaleError(
          kind: TerraScaleErrorKind.timeout,
          code: 'timeout',
          message: 'Request timed out after ${timeout?.inMilliseconds ?? 0}ms.',
          cause: cause,
        );
      } on http.ClientException catch (cause) {
        throw TerraScaleError(
          kind: TerraScaleErrorKind.network,
          code: 'network_error',
          message: 'Network request failed: ${cause.message}',
          cause: cause,
        );
      } on TerraScaleError {
        rethrow;
      } catch (cause) {
        throw TerraScaleError(
          kind: TerraScaleErrorKind.network,
          code: 'network_error',
          message: 'Network request failed: $cause',
          cause: cause,
        );
      }
      final observedBookmark = response.headers[bookmarkHeader]?.trim();
      if (observedBookmark != null && observedBookmark.isNotEmpty) {
        _bookmark = observedBookmark;
      }
      if (response.statusCode >= 200 && response.statusCode < 300) {
        return response;
      }
      String text;
      try {
        final bytes = timeout == null || timeout <= Duration.zero
            ? await response.stream.toBytes()
            : await response.stream.toBytes().timeout(timeout);
        text = utf8.decode(bytes, allowMalformed: true);
      } catch (_) {
        text = '';
      }
      final error = parseHttpError(
        status: response.statusCode,
        reasonPhrase: response.reasonPhrase,
        headers: response.headers,
        bodyText: text,
      );
      if (error.status == 401 && resolvedAuth.fromProvider && !hasAuthOverride && !refreshed) {
        refreshed = true;
        final next = await _renewToken(resolvedAuth.token);
        if (next != null) {
          renewedToken = next;
          continue;
        }
      }
      throw error;
    }
  }

  Future<String?> _renewToken(String? current) async {
    final source = _tokenSource;
    if (source == null) {
      return null;
    }
    final latest = source.last;
    String? next;
    if (latest != null && latest != current) {
      next = latest;
    } else {
      try {
        next = await source.refresh();
      } on TerraScaleError {
        next = null;
      }
    }
    return next != null && next.isNotEmpty && next != current ? next : null;
  }

  Future<JsonMap> requestJsonObject({
    required String method,
    required String path,
    Map<String, String?>? query,
    Object? jsonBody,
    bool? idempotent,
    RequestOptions? options,
  }) async {
    final decoded = await requestJson(
      method: method,
      path: path,
      query: query,
      jsonBody: jsonBody,
      idempotent: idempotent,
      options: options,
    );
    if (decoded is! Map<Object?, Object?>) {
      throw TerraScaleError(
        kind: TerraScaleErrorKind.parse,
        code: 'parse_error',
        message: 'Expected a JSON object response.',
        cause: decoded,
      );
    }
    return coerceJsonMap(decoded, 'response');
  }

  Future<Object?> requestJson({
    required String method,
    required String path,
    Map<String, String?>? query,
    Object? jsonBody,
    bool? idempotent,
    RequestOptions? options,
  }) async {
    final requestHeaders = _mergeHeaders(_defaultHeaders, options?.headers);
    final hasAuthOverride = _hasHeader(requestHeaders, 'authorization');
    final hasAccept = _hasHeader(requestHeaders, 'accept');
    final hasBookmarkHeader = _hasHeader(requestHeaders, bookmarkHeader);
    final encodedBody = jsonBody == null ? null : _encodeJsonBody(jsonBody);
    final urlString = buildRequestUrl(baseUrl, path, query);
    final uri = Uri.parse(urlString);
    final isIdempotent = idempotent ?? (method == 'GET' || method == 'HEAD');
    final configuredAttempts = options?.maxAttempts ?? _maxAttempts;
    final maxAttempts = configuredAttempts < 1 ? 1 : configuredAttempts;
    final timeout = options?.timeout ?? _timeout;
    final deadline = timeout == null || timeout <= Duration.zero ? null : DateTime.now().add(timeout);
    final startRevision = _sessionRevision;

    var refreshed = false;
    String? renewedToken;

    for (var attempt = 1;; attempt++) {
      if (_sessionRevision != startRevision) {
        throw TerraScaleError(
          kind: TerraScaleErrorKind.aborted,
          code: 'aborted',
          message: 'Request was aborted because the session token changed.',
        );
      }
      final resolvedAuth = await _resolveToken(renewedToken: renewedToken);
      if (resolvedAuth.token != null && !isValidHeaderValue(resolvedAuth.token!)) {
        throw TerraScaleError(
          kind: resolvedAuth.fromProvider ? TerraScaleErrorKind.network : TerraScaleErrorKind.invalid,
          code: resolvedAuth.fromProvider ? 'token_unavailable' : 'invalid_request',
          message: resolvedAuth.fromProvider
              ? 'The token provider returned a token that is not a valid HTTP header value.'
              : 'The supplied token is not a valid HTTP header value; the request was not sent.',
        );
      }

      final remaining = _remainingTimeout(deadline, timeout);
      final headers = <String, String>{...requestHeaders};
      if (!hasAccept) {
        headers['accept'] = 'application/json';
      }
      if (encodedBody != null && !_hasHeader(headers, 'content-type')) {
        headers['content-type'] = 'application/json';
      }
      if (!hasAuthOverride && resolvedAuth.token != null) {
        headers['authorization'] = 'Bearer ${resolvedAuth.token}';
      }
      final currentBookmark = _bookmark;
      if (_forwardBookmarks && !hasBookmarkHeader && currentBookmark != null) {
        headers[bookmarkHeader] = currentBookmark;
      }

      try {
        final response = await _sendOnce(
          method: method,
          uri: uri,
          headers: headers,
          encodedBody: encodedBody,
          remaining: remaining,
          configuredTimeout: timeout,
        );
        final observedBookmark = response.headers[bookmarkHeader]?.trim();
        if (observedBookmark != null && observedBookmark.isNotEmpty) {
          _bookmark = observedBookmark;
        }
        final text = utf8.decode(response.bodyBytes, allowMalformed: true);
        if (response.statusCode >= 200 && response.statusCode < 300) {
          return _parseJsonText(text, response.statusCode);
        }
        throw parseHttpError(
          status: response.statusCode,
          reasonPhrase: response.reasonPhrase,
          headers: response.headers,
          bodyText: text,
        );
      } on TerraScaleError catch (error) {
        if (error.kind == TerraScaleErrorKind.http &&
            error.status == 401 &&
            resolvedAuth.fromProvider &&
            !hasAuthOverride &&
            !refreshed) {
          refreshed = true;
          final source = _tokenSource;
          if (source != null) {
            final latest = source.last;
            String? next;
            if (latest != null && latest != resolvedAuth.token) {
              next = latest;
            } else {
              try {
                next = await source.refresh();
              } on TerraScaleError {
                next = null;
              }
            }
            if (next != null && next.isNotEmpty && next != resolvedAuth.token) {
              renewedToken = next;
              attempt--;
              continue;
            }
          }
        }
        final verdict = _judgeRetry(error, isIdempotent);
        final annotated = error.withRetryInfo(
          retryable: verdict.retry,
          outcomeUnknown: verdict.outcomeUnknown,
        );
        if (!verdict.retry || attempt >= maxAttempts) {
          throw annotated;
        }
        final delayMs = _retryDelayMs(error, attempt);
        if (delayMs == null) {
          throw annotated;
        }
        if (deadline != null && DateTime.now().add(Duration(milliseconds: delayMs)).isAfter(deadline)) {
          throw annotated;
        }
        if (delayMs > 0) {
          await Future<void>.delayed(Duration(milliseconds: delayMs));
        }
      }
    }
  }

  Future<_ResolvedToken> _resolveToken({required String? renewedToken}) async {
    if (renewedToken != null) {
      return _ResolvedToken(token: renewedToken, fromProvider: true);
    }
    final staticToken = _token;
    if (_exclusiveToken) {
      if (staticToken == null || staticToken.isEmpty) {
        throw TerraScaleError(
          kind: TerraScaleErrorKind.invalid,
          code: 'empty_token',
          message: 'The supplied token is empty; the request was not sent.',
        );
      }
      return _ResolvedToken(token: staticToken, fromProvider: false);
    }
    if (staticToken != null && staticToken.isNotEmpty) {
      return _ResolvedToken(token: staticToken, fromProvider: false);
    }
    final source = _tokenSource;
    if (source != null) {
      final provided = await source.get();
      return _ResolvedToken(token: provided, fromProvider: true);
    }
    return const _ResolvedToken(token: null, fromProvider: false);
  }

  Duration? _remainingTimeout(DateTime? deadline, Duration? configuredTimeout) {
    if (deadline == null) {
      return null;
    }
    final diff = deadline.difference(DateTime.now());
    if (diff <= Duration.zero) {
      final ms = configuredTimeout?.inMilliseconds ?? 0;
      throw TerraScaleError(
        kind: TerraScaleErrorKind.timeout,
        code: 'timeout',
        message: 'Request timed out after ${ms}ms.',
        retryable: true,
      );
    }
    return diff;
  }

  Future<http.Response> _sendOnce({
    required String method,
    required Uri uri,
    required Map<String, String> headers,
    required String? encodedBody,
    required Duration? remaining,
    required Duration? configuredTimeout,
  }) async {
    final request = http.Request(method, uri);
    request.headers.addAll(headers);
    if (encodedBody != null) {
      request.bodyBytes = utf8.encode(encodedBody);
    }
    Future<http.Response> execute() async {
      final streamed = await _httpClient.send(request);
      return http.Response.fromStream(streamed);
    }

    try {
      if (remaining == null) {
        return await execute();
      }
      return await execute().timeout(remaining);
    } on TimeoutException catch (cause) {
      final ms = configuredTimeout?.inMilliseconds ?? remaining?.inMilliseconds ?? 0;
      throw TerraScaleError(
        kind: TerraScaleErrorKind.timeout,
        code: 'timeout',
        message: 'Request timed out after ${ms}ms.',
        cause: cause,
      );
    } on http.ClientException catch (cause) {
      throw TerraScaleError(
        kind: TerraScaleErrorKind.network,
        code: 'network_error',
        message: 'Network request failed: ${cause.message}',
        cause: cause,
      );
    } catch (cause) {
      if (cause is TerraScaleError) {
        rethrow;
      }
      throw TerraScaleError(
        kind: TerraScaleErrorKind.network,
        code: 'network_error',
        message: 'Network request failed: $cause',
        cause: cause,
      );
    }
  }

  Object? _parseJsonText(String text, int status) {
    if (text.trim().isEmpty) {
      throw TerraScaleError(
        kind: TerraScaleErrorKind.parse,
        code: 'empty_response',
        message: 'Expected a JSON response body but the body was empty.',
        status: status,
      );
    }
    try {
      return jsonDecode(text);
    } on FormatException catch (cause) {
      throw TerraScaleError(
        kind: TerraScaleErrorKind.parse,
        code: 'invalid_json',
        message: 'Failed to parse JSON response: ${cause.message}',
        status: status,
        cause: cause,
      );
    }
  }

  String _encodeJsonBody(Object body) {
    try {
      return jsonEncode(body);
    } catch (cause) {
      throw TerraScaleError(
        kind: TerraScaleErrorKind.invalid,
        code: 'invalid_document',
        message: 'Failed to serialize request body to JSON: $cause',
        cause: cause,
      );
    }
  }

  _RetryVerdict _judgeRetry(TerraScaleError error, bool idempotent) {
    switch (error.kind) {
      case TerraScaleErrorKind.http:
        if (nonRetryableErrorCodes.contains(error.code)) {
          return const _RetryVerdict(retry: false, outcomeUnknown: false);
        }
        if (error.status == 429) {
          return const _RetryVerdict(retry: true, outcomeUnknown: false);
        }
        if (error.status == 502 || error.status == 503 || error.status == 504) {
          return idempotent
              ? const _RetryVerdict(retry: true, outcomeUnknown: false)
              : const _RetryVerdict(retry: false, outcomeUnknown: true);
        }
        return const _RetryVerdict(retry: false, outcomeUnknown: false);
      case TerraScaleErrorKind.network:
      case TerraScaleErrorKind.timeout:
        return idempotent
            ? const _RetryVerdict(retry: true, outcomeUnknown: false)
            : const _RetryVerdict(retry: false, outcomeUnknown: true);
      case TerraScaleErrorKind.aborted:
      case TerraScaleErrorKind.parse:
      case TerraScaleErrorKind.invalid:
        return const _RetryVerdict(retry: false, outcomeUnknown: false);
    }
  }

  int? _retryDelayMs(TerraScaleError error, int attempt) {
    final hinted = error.retryAfterSeconds;
    if (hinted != null) {
      return hinted > maxRetryAfterSeconds ? null : hinted * 1000;
    }
    final shift = attempt - 1 > 16 ? 16 : attempt - 1;
    final ceiling = math.min(_maxRetryDelayMs, _baseRetryDelayMs * (1 << shift));
    return (_random.nextDouble() * ceiling).floor();
  }
}

final class _ResolvedToken {
  const _ResolvedToken({required this.token, required this.fromProvider});

  final String? token;
  final bool fromProvider;
}

final class _RetryVerdict {
  const _RetryVerdict({required this.retry, required this.outcomeUnknown});

  final bool retry;
  final bool outcomeUnknown;
}

Map<String, String> _validateAndCopyHeaders(Map<String, String>? headers) {
  if (headers == null || headers.isEmpty) {
    return const <String, String>{};
  }
  final copy = <String, String>{};
  for (final entry in headers.entries) {
    if (!isValidHeaderName(entry.key) || !isValidHeaderValue(entry.value)) {
      final subject = isValidHeaderName(entry.key) ? 'The ${entry.key} header' : 'A header';
      throw TerraScaleError(
        kind: TerraScaleErrorKind.invalid,
        code: 'invalid_request',
        message: '$subject has a name or value that is not valid in HTTP; the request was not sent.',
      );
    }
    copy.removeWhere((key, _) => key.toLowerCase() == entry.key.toLowerCase());
    copy[entry.key] = entry.value;
  }
  return Map<String, String>.unmodifiable(copy);
}

Map<String, String> _mergeHeaders(Map<String, String> base, Map<String, String>? extra) {
  final merged = <String, String>{...base};
  if (extra == null || extra.isEmpty) {
    return merged;
  }
  final validated = _validateAndCopyHeaders(extra);
  for (final entry in validated.entries) {
    merged.removeWhere((key, _) => key.toLowerCase() == entry.key.toLowerCase());
    merged[entry.key] = entry.value;
  }
  return merged;
}

bool _hasHeader(Map<String, String> headers, String lowerName) {
  for (final key in headers.keys) {
    if (key.toLowerCase() == lowerName) {
      return true;
    }
  }
  return false;
}
