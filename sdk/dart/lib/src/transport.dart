import 'dart:async';
import 'dart:convert';
import 'dart:math' as math;

import 'package:http/http.dart' as http;

import 'bookmark.dart';
import 'errors.dart';
import 'http_client.dart';
import 'models.dart';
import 'path.dart';
export 'path.dart' show findHeaderValue;
import 'queue_auto_batcher.dart';
import 'read_token.dart';
import 'redirect.dart';
import 'token.dart';

const Duration defaultRequestTimeout = Duration(seconds: 30);
const int defaultMaxAttempts = 3;
const int maxRetryAfterSeconds = 5;
const int _baseRetryDelayMs = 100;
const int _maxRetryDelayMs = 2000;
const String bookmarkHeader = 'x-terrascale-bookmark';
final Converter<List<int>, Object?> _utf8JsonDecoder = utf8.decoder.fuse(json.decoder);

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
    bool autoBatch = true,
  }) : this._internal(
          baseUrl: validateAndNormalizeBaseUrl(baseUrl),
          token: token,
          tokenSource: tokenSource,
          exclusiveToken: exclusiveToken,
          defaultHeaders: validateAndCopyHeaders(headers),
          timeout: timeout,
          maxAttempts: maxAttempts < 1 ? 1 : maxAttempts,
          bookmarks: BookmarkState(bookmark),
          readTokens: ReadTokenCache(),
          forwardBookmarks: forwardBookmarks,
          httpClient: httpClient ?? createDefaultHttpClient(),
          ownsHttpClient: httpClient == null ? true : ownsHttpClient,
          autoBatch: autoBatch,
          queueBatchers: QueueAutoBatcherRegistry(),
        );

  TerraScaleTransport._internal({
    required this.baseUrl,
    required String? token,
    required TokenSource? tokenSource,
    required bool exclusiveToken,
    required Map<String, String> defaultHeaders,
    required Duration? timeout,
    required int maxAttempts,
    required BookmarkState bookmarks,
    required ReadTokenCache readTokens,
    required bool forwardBookmarks,
    required http.Client httpClient,
    required bool ownsHttpClient,
    required this.autoBatch,
    required this.queueBatchers,
  })  : _token = token,
        _tokenSource = tokenSource,
        _exclusiveToken = exclusiveToken,
        _defaultHeaders = defaultHeaders,
        _timeout = timeout,
        _maxAttempts = maxAttempts,
        _bookmarks = bookmarks,
        _readTokens = readTokens,
        _forwardBookmarks = forwardBookmarks,
        _httpClient = httpClient,
        _ownsHttpClient = ownsHttpClient,
        _random = math.Random(),
        _hasDefaultAuth = hasHttpHeader(defaultHeaders, 'authorization'),
        _hasDefaultAccept = hasHttpHeader(defaultHeaders, 'accept'),
        _hasDefaultContentType = hasHttpHeader(defaultHeaders, 'content-type'),
        _hasDefaultBookmark = hasHttpHeader(defaultHeaders, bookmarkHeader);

  final String baseUrl;
  String? _token;
  final TokenSource? _tokenSource;
  final bool _exclusiveToken;
  final Map<String, String> _defaultHeaders;
  final Duration? _timeout;
  final int _maxAttempts;
  final BookmarkState _bookmarks;
  final ReadTokenCache _readTokens;
  final bool _forwardBookmarks;
  final http.Client _httpClient;
  final bool _ownsHttpClient;
  final math.Random _random;
  final bool _hasDefaultAuth;
  final bool _hasDefaultAccept;
  final bool _hasDefaultContentType;
  final bool _hasDefaultBookmark;
  final bool autoBatch;
  final QueueAutoBatcherRegistry queueBatchers;
  int _sessionRevision = 1;
  final StreamController<void> _sessionChanges = StreamController<void>.broadcast(sync: true);

  String? get token => _token;

  int get sessionRevision => _sessionRevision;

  Stream<void> get sessionChanges => _sessionChanges.stream;

  String? get bookmark => _bookmarks.bookmark;

  void setBookmark(String? value) {
    _bookmarks.setBookmark(value);
  }

  void setToken(String? value) {
    final changed = value != _token;
    _readTokens.clear();
    if (changed) {
      _sessionRevision++;
      _bookmarks.clear();
    }
    _token = value;
    if (changed && !_sessionChanges.isClosed) {
      _sessionChanges.add(null);
    }
  }

  TerraScaleTransport withToken(String? value) {
    return TerraScaleTransport._internal(
      baseUrl: baseUrl,
      token: value,
      tokenSource: null,
      exclusiveToken: true,
      defaultHeaders: _defaultHeaders,
      timeout: _timeout,
      maxAttempts: _maxAttempts,
      bookmarks: BookmarkState(),
      readTokens: ReadTokenCache(),
      forwardBookmarks: _forwardBookmarks,
      httpClient: _httpClient,
      ownsHttpClient: false,
      autoBatch: autoBatch,
      queueBatchers: queueBatchers,
    );
  }

  TerraScaleTransport withHeaders(Map<String, String> headers) {
    final validated = validateAndCopyHeaders(headers);
    final merged = <String, String>{..._defaultHeaders};
    for (final entry in validated.entries) {
      merged.removeWhere((key, _) => key.toLowerCase() == entry.key.toLowerCase());
      merged[entry.key] = entry.value;
    }
    return TerraScaleTransport._internal(
      baseUrl: baseUrl,
      token: _token,
      tokenSource: _tokenSource,
      exclusiveToken: _exclusiveToken,
      defaultHeaders: Map<String, String>.unmodifiable(merged),
      timeout: _timeout,
      maxAttempts: _maxAttempts,
      bookmarks: _bookmarks,
      readTokens: _readTokens,
      forwardBookmarks: _forwardBookmarks,
      httpClient: _httpClient,
      ownsHttpClient: false,
      autoBatch: autoBatch,
      queueBatchers: queueBatchers,
    );
  }

  void close() {
    queueBatchers.close();
    if (!_sessionChanges.isClosed) {
      unawaited(_sessionChanges.close());
    }
    if (_ownsHttpClient) {
      _httpClient.close();
    }
  }

  Future<BatchCredential> resolveBatchCredential() async {
    final startRevision = _sessionRevision;
    final resolved = await _resolveToken(renewedToken: null);
    return BatchCredential(
      revision: startRevision,
      token: resolved.token,
      fromProvider: resolved.fromProvider,
    );
  }

  Future<http.StreamedResponse> openEventStream({
    required String path,
    required Object jsonBody,
    RequestOptions? options,
  }) async {
    final requestHeaders = mergeHttpHeaders(_defaultHeaders, options?.headers);
    final hasAuthOverride = hasHttpHeader(requestHeaders, 'authorization');
    final hasBookmarkHeader = hasHttpHeader(requestHeaders, bookmarkHeader);
    final encodedBody = _encodeJsonBody(jsonBody);
    final scope = bookmarkScope(path);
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
      if (!hasHttpHeader(headers, 'content-type')) {
        headers['content-type'] = 'application/json';
      }
      if (!hasAuthOverride && resolvedAuth.token != null) {
        headers['authorization'] = 'Bearer ${resolvedAuth.token}';
      }
      final currentBookmark = _bookmarks.forScope(scope);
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
      final observedBookmark = findHeaderValue(response.headers, bookmarkHeader)?.trim();
      if (_sessionRevision == startRevision && observedBookmark != null && observedBookmark.isNotEmpty) {
        _bookmarks.observe(observedBookmark, scope);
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
    final String? next;
    if (latest != null && latest != current) {
      next = latest;
    } else {
      String? refreshedValue;
      try {
        refreshedValue = await source.refresh();
      } on TerraScaleError {
        refreshedValue = null;
      }
      next = refreshedValue;
    }
    final valid = next != null && next.isNotEmpty && next != current ? next : null;
    if (valid != null) {
      _readTokens.clear();
    }
    return valid;
  }

  Future<JsonMap> requestJsonObjectBytes({
    required String method,
    required String path,
    required List<int> bodyBytes,
    Uri? prebuiltUri,
    bool? idempotent,
    RequestOptions? options,
    int? expectedRevision,
  }) =>
      requestJsonObject(
        method: method,
        path: path,
        rawBodyBytes: bodyBytes,
        prebuiltUri: prebuiltUri,
        idempotent: idempotent,
        options: options,
        expectedRevision: expectedRevision,
      );

  Future<JsonMap> requestJsonObject({
    required String method,
    required String path,
    Map<String, String?>? query,
    Object? jsonBody,
    String? encodedJsonBody,
    List<int>? rawBodyBytes,
    Uri? prebuiltUri,
    bool? idempotent,
    RequestOptions? options,
    int? expectedRevision,
  }) async {
    final decoded = await requestJson(
      method: method,
      path: path,
      query: query,
      jsonBody: jsonBody,
      encodedJsonBody: encodedJsonBody,
      rawBodyBytes: rawBodyBytes,
      prebuiltUri: prebuiltUri,
      idempotent: idempotent,
      options: options,
      expectedRevision: expectedRevision,
    );
    if (decoded is Map<String, Object?>) {
      return decoded;
    }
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
    String? encodedJsonBody,
    List<int>? rawBodyBytes,
    Uri? prebuiltUri,
    bool? idempotent,
    RequestOptions? options,
    int? expectedRevision,
  }) async {
    final extraHeaders = options?.headers;
    final hasExtraHeaders = extraHeaders != null && extraHeaders.isNotEmpty;
    final requestHeaders = hasExtraHeaders ? mergeHttpHeaders(_defaultHeaders, extraHeaders) : _defaultHeaders;
    final hasAuthOverride = hasExtraHeaders ? hasHttpHeader(requestHeaders, 'authorization') : _hasDefaultAuth;
    final hasAccept = hasExtraHeaders ? hasHttpHeader(requestHeaders, 'accept') : _hasDefaultAccept;
    final hasContentType = hasExtraHeaders ? hasHttpHeader(requestHeaders, 'content-type') : _hasDefaultContentType;
    final hasBookmarkHeader = hasExtraHeaders ? hasHttpHeader(requestHeaders, bookmarkHeader) : _hasDefaultBookmark;
    final bodyBytes = rawBodyBytes ??
        ((encodedJsonBody ?? (jsonBody == null ? null : _encodeJsonBody(jsonBody))) == null
            ? null
            : utf8.encode(encodedJsonBody ?? _encodeJsonBody(jsonBody!)));
    final isIdempotent = idempotent ?? (method == 'GET' || method == 'HEAD');
    final scope = bookmarkScope(path);
    final inferredProject = isInferredProjectPath(path);
    final configuredAttempts = options?.maxAttempts ?? _maxAttempts;
    final maxAttempts = configuredAttempts < 1 ? 1 : configuredAttempts;
    final timeout = options?.timeout ?? _timeout;
    final stopwatch = timeout == null || timeout <= Duration.zero ? null : (Stopwatch()..start());
    final startRevision = expectedRevision ?? _sessionRevision;

    var edgeTokenFailed = false;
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
      final currentBookmark = _forwardBookmarks && !hasBookmarkHeader ? _bookmarks.forScope(scope) : null;
      final effectiveHasBookmark = hasBookmarkHeader || currentBookmark != null;
      final readProjectKey = (hasAuthOverride || effectiveHasBookmark) ? null : eligibleReadProjectKey(method, path);
      String? usedEdgeToken;
      var attemptPath = path;
      if (!edgeTokenFailed && readProjectKey != null) {
        final cached = _readTokens.get(readProjectKey, credential: resolvedAuth.token);
        if (cached != null) {
          usedEdgeToken = cached.token;
          if (inferredProject) {
            attemptPath = '/projects/${encodePathSegment(cached.projectId)}$path';
          }
        }
      }
      final uri = (prebuiltUri != null && attemptPath == path && (query == null || query.isEmpty))
          ? prebuiltUri
          : Uri.parse(buildRequestUrl(baseUrl, attemptPath, query));
      final remaining = _remainingTimeout(stopwatch, timeout);
      final headers = <String, String>{...requestHeaders};
      if (!hasAccept) {
        headers['accept'] = 'application/json';
      }
      if (bodyBytes != null && !hasContentType) {
        headers['content-type'] = 'application/json';
      }
      final bearer = usedEdgeToken ?? resolvedAuth.token;
      if (!hasAuthOverride && bearer != null) {
        headers['authorization'] = 'Bearer $bearer';
      }
      if (currentBookmark != null) {
        headers[bookmarkHeader] = currentBookmark;
      }

      try {
        final response = await _sendOnce(
          method: method,
          uri: uri,
          followRedirects: !isWrite(method, path),
          headers: headers,
          bodyBytes: bodyBytes,
          remaining: remaining,
          configuredTimeout: timeout,
        );
        final redirected = redirectError(
          method: method,
          path: path,
          uri: uri,
          status: response.statusCode,
          headers: response.headers,
        );
        if (redirected != null) {
          throw redirected;
        }
        final observedBookmark = findHeaderValue(response.headers, bookmarkHeader)?.trim();
        if (_sessionRevision == startRevision) {
          if (observedBookmark != null && observedBookmark.isNotEmpty) {
            _bookmarks.observe(observedBookmark, scope);
          }
          if (!hasAuthOverride) {
            if ((response.statusCode >= 200 && response.statusCode < 300) || response.statusCode == 304) {
              _readTokens.observe(
                findHeaderValue(response.headers, readTokenHeader),
                credential: resolvedAuth.token,
                inferredProject: inferredProject,
              );
            } else if (response.statusCode == 401 || response.statusCode == 403) {
              if (response.statusCode == 401 && usedEdgeToken != null && readProjectKey != null) {
                _readTokens.evict(readProjectKey, usedEdgeToken);
              } else {
                _readTokens.clear();
              }
            }
          }
        }
        if (response.statusCode >= 200 && response.statusCode < 300) {
          return _parseJsonBytes(response.bodyBytes, response.statusCode);
        }
        final text = utf8.decode(response.bodyBytes, allowMalformed: true);
        throw parseHttpError(
          status: response.statusCode,
          reasonPhrase: response.reasonPhrase,
          headers: response.headers,
          bodyText: text,
        );
      } on TerraScaleError catch (error) {
        if (error.kind == TerraScaleErrorKind.http &&
            error.status == 401 &&
            usedEdgeToken != null &&
            readProjectKey != null) {
          _readTokens.evict(readProjectKey, usedEdgeToken);
          edgeTokenFailed = true;
          attempt--;
          continue;
        }
        if (error.kind == TerraScaleErrorKind.http &&
            error.status == 401 &&
            resolvedAuth.fromProvider &&
            !hasAuthOverride &&
            !refreshed) {
          refreshed = true;
          final next = await _renewToken(resolvedAuth.token);
          if (next != null) {
            renewedToken = next;
            attempt--;
            continue;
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
        if (stopwatch != null && timeout != null && stopwatch.elapsed + Duration(milliseconds: delayMs) > timeout) {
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

  Duration? _remainingTimeout(Stopwatch? stopwatch, Duration? configuredTimeout) {
    if (stopwatch == null || configuredTimeout == null) {
      return null;
    }
    final diff = configuredTimeout - stopwatch.elapsed;
    if (diff <= Duration.zero) {
      final ms = configuredTimeout.inMilliseconds;
      throw TerraScaleError(
        kind: TerraScaleErrorKind.timeout,
        code: 'timeout',
        message: 'Request timed out after ${ms}ms.',
        retryable: false,
      );
    }
    return diff;
  }

  Future<http.Response> _sendOnce({
    required String method,
    required Uri uri,
    required bool followRedirects,
    required Map<String, String> headers,
    required List<int>? bodyBytes,
    required Duration? remaining,
    required Duration? configuredTimeout,
  }) async {
    final request = http.Request(method, uri)..followRedirects = followRedirects;
    request.headers.addAll(headers);
    if (bodyBytes != null) {
      request.bodyBytes = bodyBytes;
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

  Object? _parseJsonBytes(List<int> bytes, int status) {
    if (bytes.isEmpty) {
      throw TerraScaleError(
        kind: TerraScaleErrorKind.parse,
        code: 'empty_response',
        message: 'Expected a JSON response body but the body was empty.',
        status: status,
      );
    }
    try {
      return _utf8JsonDecoder.convert(bytes);
    } on FormatException catch (cause) {
      final text = utf8.decode(bytes, allowMalformed: true);
      if (text.trim().isEmpty) {
        throw TerraScaleError(
          kind: TerraScaleErrorKind.parse,
          code: 'empty_response',
          message: 'Expected a JSON response body but the body was empty.',
          status: status,
        );
      }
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
