import 'dart:async';
import 'dart:collection';
import 'dart:convert';
import 'dart:math' as math;
import 'dart:typed_data';

import 'package:http/http.dart' as http;

import 'errors.dart';
import 'models.dart';
import 'path.dart';
import 'query.dart';
import 'sse.dart';
import 'transport.dart';

export 'sse.dart' show SseByteParser;

const Duration defaultLiveIdleTimeout = Duration(seconds: 60);
const Duration defaultLiveReconnectDelay = Duration(seconds: 1);
const Duration maxLiveReconnectDelay = Duration(seconds: 30);
const Duration _defaultShutdownRetry = Duration(seconds: 5);
const int maxLiveEventBytes = 32 * 1024 * 1024;
const String _queryName = 'watch';

final Converter<List<int>, Object?> _utf8JsonDecoder = utf8.decoder.fuse(json.decoder);

final class LiveSnapshot<T> {
  LiveSnapshot({required List<StoredDocument<T>> items, this.total})
      : _items = List<StoredDocument<T>>.unmodifiable(items),
        _materialize = null;

  LiveSnapshot._lazy({required this.total, required List<StoredDocument<T>> Function() materialize})
      : _items = null,
        _materialize = materialize;

  List<StoredDocument<T>>? _items;
  List<StoredDocument<T>> Function()? _materialize;
  final int? total;

  List<StoredDocument<T>> get items {
    final cached = _items;
    if (cached != null) {
      return cached;
    }
    final fn = _materialize!;
    _materialize = null;
    final built = fn();
    _items = built;
    return built;
  }
}

final class WatchOptions {
  const WatchOptions({
    this.request,
    this.reconnectDelay = defaultLiveReconnectDelay,
    this.maxReconnectDelay = maxLiveReconnectDelay,
    this.maxReconnectAttempts,
    this.idleTimeout = defaultLiveIdleTimeout,
    this.maxEventBytes = maxLiveEventBytes,
  });

  final RequestOptions? request;
  final Duration reconnectDelay;
  final Duration maxReconnectDelay;
  final int? maxReconnectAttempts;
  final Duration idleTimeout;
  final int maxEventBytes;
}

Stream<LiveSnapshot<T>> watchLiveQuery<T>({
  required TerraScaleTransport transport,
  required String? projectId,
  required String database,
  required String collection,
  required QueryRequest request,
  required DocumentDecoder<T> decode,
  WatchOptions? options,
  String? livePath,
}) {
  final body = <String, Object?>{
    'snapshots': true,
    'queries': <String, Object?>{
      _queryName: <String, Object?>{
        'collection': collection,
        ...request.toJson(),
      },
    },
  };
  final canReuse = request.include == null || request.include!.isEmpty;
  return _LiveWatch<T>(
    transport: transport,
    path: livePath ?? buildScopedPath(projectId, <String>['databases', database, 'live']),
    body: body,
    decode: decode,
    options: options,
    canReuseRows: canReuse,
  ).stream;
}

final class _Outcome {
  const _Outcome({this.terminal, this.retry, this.reconnectError, this.receivedSnapshot = false});

  final TerraScaleError? terminal;
  final Duration? retry;
  final TerraScaleError? reconnectError;
  final bool receivedSnapshot;
}

final class _LiveWatch<T> {
  _LiveWatch({
    required TerraScaleTransport transport,
    required String path,
    required JsonMap body,
    required DocumentDecoder<T> decode,
    required WatchOptions? options,
    required bool canReuseRows,
  })  : _transport = transport,
        _revision = transport.sessionRevision,
        _path = path,
        _body = body,
        _decode = decode,
        _settings = options ?? const WatchOptions(),
        _canReuseRows = canReuseRows {
    _controller = StreamController<LiveSnapshot<T>>(onListen: _start, onCancel: _stop);
  }

  final TerraScaleTransport _transport;
  final int _revision;
  final String _path;
  final JsonMap _body;
  final DocumentDecoder<T> _decode;
  final WatchOptions _settings;
  final bool _canReuseRows;
  final math.Random _random = math.Random();
  final Completer<void> _stopped = Completer<void>();
  late final StreamController<LiveSnapshot<T>> _controller;
  Map<String, StoredDocument<T>>? _prevById;
  StreamIterator<List<int>>? _chunks;
  StreamSubscription<void>? _session;
  Timer? _timer;
  Completer<void>? _sleeper;

  Stream<LiveSnapshot<T>> get stream => _controller.stream;

  bool get _active => !_stopped.isCompleted;

  void _start() {
    _session = _transport.sessionChanges.listen((_) => _abortForSession());
    if (_transport.sessionRevision != _revision) {
      _abortForSession();
      return;
    }
    unawaited(_run());
  }

  void _abortForSession() {
    _fail(
      TerraScaleError(
        kind: TerraScaleErrorKind.aborted,
        code: 'aborted',
        message: 'The live query was stopped because the session token changed.',
      ),
      StackTrace.current,
    );
  }

  void _stop() {
    if (!_stopped.isCompleted) {
      _stopped.complete();
    }
    final chunks = _chunks;
    _chunks = null;
    if (chunks != null) {
      unawaited(chunks.cancel().catchError((Object _) {}));
    }
    unawaited(_session?.cancel());
    _session = null;
    _timer?.cancel();
    _timer = null;
    final sleeper = _sleeper;
    _sleeper = null;
    if (sleeper != null && !sleeper.isCompleted) {
      sleeper.complete();
    }
  }

  void _fail(Object error, StackTrace stackTrace) {
    if (!_active) {
      return;
    }
    _stop();
    _controller.addError(error, stackTrace);
    unawaited(_controller.close());
  }

  void _finish() {
    if (!_active) {
      return;
    }
    _stop();
    unawaited(_controller.close());
  }

  Future<void> _run() async {
    var failures = 0;
    while (_active) {
      Duration delay;
      TerraScaleError? lastError;
      try {
        final outcome = await _connect();
        if (outcome == null || !_active) {
          return;
        }
        final terminal = outcome.terminal;
        if (terminal != null) {
          _fail(terminal, StackTrace.current);
          return;
        }
        if (outcome.receivedSnapshot) {
          failures = 0;
        }
        failures++;
        lastError = outcome.reconnectError ??
            TerraScaleError(
              kind: TerraScaleErrorKind.network,
              code: 'stream_ended',
              message: 'The live stream ended.',
              retryable: true,
            );
        final limit = _settings.maxReconnectAttempts;
        if (limit != null && failures > (limit < 0 ? 0 : limit)) {
          _fail(lastError, StackTrace.current);
          return;
        }
        delay = outcome.retry ?? _backoff(failures - 1);
      } on TerraScaleError catch (error, stackTrace) {
        if (!_active) {
          return;
        }
        if (!error.isRetryable || error.code == 'token_unavailable') {
          _fail(error, stackTrace);
          return;
        }
        failures++;
        final limit = _settings.maxReconnectAttempts;
        if (limit != null && failures > (limit < 0 ? 0 : limit)) {
          _fail(error, stackTrace);
          return;
        }
        final hinted = error.retryAfterSeconds;
        delay = hinted != null && hinted >= 0 ? _cap(Duration(seconds: hinted)) : _backoff(failures - 1);
      } catch (error, stackTrace) {
        _fail(error, stackTrace);
        return;
      }
      await _sleep(delay);
    }
    _finish();
  }

  Duration _backoff(int attempt) {
    final baseMs = _settings.reconnectDelay.inMilliseconds < 0 ? 0 : _settings.reconnectDelay.inMilliseconds;
    final capMs = _settings.maxReconnectDelay.inMilliseconds < baseMs
        ? baseMs
        : _settings.maxReconnectDelay.inMilliseconds;
    final shift = attempt > 16 ? 16 : (attempt < 0 ? 0 : attempt);
    final ceiling = math.min(capMs, baseMs * (1 << shift));
    final half = ceiling ~/ 2;
    return Duration(milliseconds: half + _random.nextInt(ceiling - half + 1));
  }

  Duration _cap(Duration value) {
    final maxDelay = _settings.maxReconnectDelay < Duration.zero ? Duration.zero : _settings.maxReconnectDelay;
    if (value < Duration.zero) {
      return Duration.zero;
    }
    return value > maxDelay ? maxDelay : value;
  }

  Future<void> _sleep(Duration delay) {
    if (!_active || delay <= Duration.zero) {
      return Future<void>.value();
    }
    final sleeper = Completer<void>();
    _sleeper = sleeper;
    _timer = Timer(delay, () {
      _timer = null;
      if (!sleeper.isCompleted) {
        sleeper.complete();
      }
    });
    return sleeper.future;
  }

  Future<_Outcome?> _connect() async {
    final pending = _transport.openEventStream(path: _path, jsonBody: _body, options: _settings.request);
    final response = await Future.any<http.StreamedResponse?>(<Future<http.StreamedResponse?>>[
      pending,
      _stopped.future.then((_) => null),
    ]);
    if (response == null || !_active) {
      if (response != null) {
        unawaited(response.stream.listen(null, onError: (Object _) {}).cancel().catchError((Object _) {}));
      } else {
        unawaited(
          pending.then<void>(
            (orphan) => orphan.stream.listen(null, onError: (Object _) {}).cancel().catchError((Object _) {}),
            onError: (Object _) {},
          ),
        );
      }
      return null;
    }
    final contentType = (findHeaderValue(response.headers, 'content-type') ?? '').toLowerCase();
    if (!contentType.startsWith('text/event-stream')) {
      unawaited(response.stream.listen(null, onError: (Object _) {}).cancel().catchError((Object _) {}));
      return _Outcome(
        terminal: TerraScaleError(
          kind: TerraScaleErrorKind.parse,
          code: 'parse_error',
          message: 'Expected a text/event-stream response for the live query.',
          status: response.statusCode,
        ),
      );
    }
    final byteStream = _settings.idleTimeout > Duration.zero
        ? response.stream.timeout(_settings.idleTimeout)
        : response.stream;
    final chunks = StreamIterator<List<int>>(byteStream);
    _chunks = chunks;
    try {
      return await _consume(chunks);
    } finally {
      if (identical(_chunks, chunks)) {
        _chunks = null;
      }
      unawaited(chunks.cancel().catchError((Object _) {}));
    }
  }

  Future<_Outcome?> _consume(StreamIterator<List<int>> chunks) async {
    final parser = SseByteParser(maxEventBytes: _settings.maxEventBytes);
    var receivedSnapshot = false;
    _Outcome? exitOutcome;
    void onEvent(String event, Uint8List data, int? retryMs) {
      if (exitOutcome != null || !_active) {
        return;
      }
      final retry = retryMs == null ? null : _cap(Duration(milliseconds: retryMs));
      final action = _dispatch(event, data, retry);
      if (identical(action, _snapshotDelivered)) {
        receivedSnapshot = true;
      } else if (action != null) {
        exitOutcome = _Outcome(
          terminal: action.terminal,
          retry: action.retry,
          reconnectError: action.reconnectError,
          receivedSnapshot: receivedSnapshot,
        );
      }
    }

    for (;;) {
      final bool more;
      try {
        more = await chunks.moveNext();
      } catch (_) {
        if (!_active) {
          return null;
        }
        return _Outcome(receivedSnapshot: receivedSnapshot);
      }
      if (!_active) {
        return null;
      }
      if (!more) {
        return _Outcome(receivedSnapshot: receivedSnapshot);
      }
      final err = parser.addChunk(chunks.current, onEvent);
      if (err != null) {
        return _Outcome(terminal: err, receivedSnapshot: receivedSnapshot);
      }
      if (exitOutcome != null) {
        return exitOutcome;
      }
    }
  }

  static const _Outcome _snapshotDelivered = _Outcome();

  _Outcome? _dispatch(String event, Uint8List data, Duration? retry) {
    switch (event) {
      case 'live':
        final snapshot = _parseFrame(data);
        if (snapshot == null) {
          return null;
        }
        if (_active) {
          _controller.add(snapshot);
        }
        return _snapshotDelivered;
      case 'error':
        final body = _decodeObjectBytes(data);
        final code = body?['code'];
        final message = body?['message'];
        final wireError = TerraScaleError(
          kind: TerraScaleErrorKind.http,
          code: code is String && code.isNotEmpty ? code : 'live_error',
          message: message is String && message.isNotEmpty ? message : 'The live query failed.',
          retryable: body?['retryable'] == true,
          cause: body,
        );
        if (body?['retryable'] == true) {
          return _Outcome(retry: retry, reconnectError: wireError);
        }
        return _Outcome(terminal: wireError);
      case 'revoked':
        final reason = _reasonBytes(data, 'revoked');
        return _Outcome(
          terminal: TerraScaleError(
            kind: TerraScaleErrorKind.http,
            code: reason,
            message: 'The live stream was revoked ($reason).',
            status: 401,
            retryable: false,
          ),
        );
      case 'closed':
        final reason = _reasonBytes(data, 'closed');
        return _Outcome(
          terminal: TerraScaleError(
            kind: TerraScaleErrorKind.http,
            code: reason,
            message: 'The live stream was closed ($reason).',
            status: 404,
            retryable: false,
          ),
        );
      case 'shutdown':
        final reason = _reasonBytes(data, 'shutdown');
        return _Outcome(
          retry: retry ?? _defaultShutdownRetry,
          reconnectError: TerraScaleError(
            kind: TerraScaleErrorKind.network,
            code: 'server_shutting_down',
            message: 'The server is shutting down ($reason).',
            retryable: true,
          ),
        );
      default:
        return null;
    }
  }

  LiveSnapshot<T>? _parseFrame(Uint8List data) {
    final frame = _decodeObjectBytes(data);
    if (frame == null) {
      throw _protocolError('Expected a JSON object in the live query frame.', data);
    }
    final queries = frame['q'];
    if (queries == null) {
      return null;
    }
    if (queries is! Map<Object?, Object?>) {
      throw _protocolError('Expected "q" in the live query frame to be an object.', frame);
    }
    if (!queries.containsKey(_queryName)) {
      return null;
    }
    final entry = queries[_queryName];
    if (entry is! Map<Object?, Object?>) {
      throw _protocolError('Expected the live query result to be an object.', frame);
    }
    if (entry['reset'] != true) {
      throw _protocolError('The live query sent an incremental change instead of a full snapshot.', frame);
    }
    final rawPut = entry['put'];
    final List<Object?>? putList;
    if (rawPut == null) {
      putList = null;
    } else if (rawPut is List<Object?>) {
      putList = rawPut;
    } else {
      throw _protocolError('Expected "put" in the live query result to be an array.', frame);
    }
    final rawTotal = entry['total'];
    if (rawTotal != null && rawTotal is! num) {
      throw _protocolError('Expected "total" in the live query result to be a number.', frame);
    }
    final total = rawTotal is num ? rawTotal.toInt() : null;
    if (putList == null || putList.isEmpty) {
      _prevById = null;
      return LiveSnapshot<T>._lazy(total: total, materialize: () => const <Never>[]);
    }
    final nonNullPut = putList;
    final prev = _canReuseRows ? _prevById : null;
    final decode = _decode;
    final canReuse = _canReuseRows;
    return LiveSnapshot<T>._lazy(
      total: total,
      materialize: () {
        final count = nonNullPut.length;
        final nextById = canReuse ? <String, StoredDocument<T>>{} : null;
        final items = List<StoredDocument<T>>.generate(
          count,
          (i) {
            final raw = nonNullPut[i];
            if (raw is! Map<Object?, Object?>) {
              throw _protocolError('Expected each live query document to be an object.', raw);
            }
            if (prev != null) {
              final id = raw['id'];
              final updatedAt = raw['updatedAt'];
              final createdAt = raw['createdAt'];
              if (id is String && updatedAt is String && createdAt is String) {
                final existing = prev[id];
                if (existing != null && existing.updatedAt == updatedAt && existing.createdAt == createdAt) {
                  nextById![id] = existing;
                  return existing;
                }
              }
            }
            final map = raw is JsonMap ? raw : coerceJsonMap(raw, 'live put[]');
            final doc = StoredDocument<T>.fromJson(map, decode);
            if (nextById != null) {
              nextById[doc.id] = doc;
            }
            return doc;
          },
          growable: false,
        );
        if (canReuse) {
          _prevById = nextById;
        }
        return UnmodifiableListView<StoredDocument<T>>(items);
      },
    );
  }

  TerraScaleError _protocolError(String message, Object? cause) {
    return TerraScaleError(
      kind: TerraScaleErrorKind.parse,
      code: 'parse_error',
      message: message,
      retryable: false,
      cause: cause,
    );
  }
}

Map<String, Object?>? _decodeObjectBytes(Uint8List data) {
  try {
    final decoded = _utf8JsonDecoder.convert(data);
    return decoded is Map<String, Object?> ? decoded : null;
  } on FormatException {
    return null;
  }
}

String _reasonBytes(Uint8List data, String fallback) {
  final reason = _decodeObjectBytes(data)?['reason'];
  return reason is String && reason.isNotEmpty ? reason : fallback;
}
