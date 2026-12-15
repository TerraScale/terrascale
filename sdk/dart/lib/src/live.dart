import 'dart:async';
import 'dart:convert';
import 'dart:math' as math;

import 'package:http/http.dart' as http;

import 'errors.dart';
import 'models.dart';
import 'path.dart';
import 'query.dart';
import 'transport.dart';

const Duration defaultLiveIdleTimeout = Duration(seconds: 60);
const Duration defaultLiveReconnectDelay = Duration(seconds: 1);
const Duration maxLiveReconnectDelay = Duration(seconds: 30);
const Duration _defaultShutdownRetry = Duration(seconds: 5);
const int maxLiveEventBytes = 32 * 1024 * 1024;
const String _queryName = 'watch';

final class LiveSnapshot<T> {
  LiveSnapshot({required List<StoredDocument<T>> items, this.total})
      : items = List<StoredDocument<T>>.unmodifiable(items);

  final List<StoredDocument<T>> items;
  final int? total;
}

Stream<LiveSnapshot<T>> watchLiveQuery<T>({
  required TerraScaleTransport transport,
  required String? projectId,
  required String database,
  required String collection,
  required QueryRequest request,
  required DocumentDecoder<T> decode,
  RequestOptions? options,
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
  return _LiveWatch<T>(
    transport: transport,
    path: buildScopedPath(projectId, <String>['databases', database, 'live']),
    body: body,
    decode: decode,
    options: options,
  ).stream;
}

final class _Outcome {
  const _Outcome({this.terminal, this.retry, this.receivedSnapshot = false});

  final TerraScaleError? terminal;
  final Duration? retry;
  final bool receivedSnapshot;
}

final class _LiveWatch<T> {
  _LiveWatch({
    required TerraScaleTransport transport,
    required String path,
    required JsonMap body,
    required DocumentDecoder<T> decode,
    required RequestOptions? options,
  })  : _transport = transport,
        _revision = transport.sessionRevision,
        _path = path,
        _body = body,
        _decode = decode,
        _options = options {
    _controller = StreamController<LiveSnapshot<T>>(onListen: _start, onCancel: _stop);
  }

  final TerraScaleTransport _transport;
  final int _revision;
  final String _path;
  final JsonMap _body;
  final DocumentDecoder<T> _decode;
  final RequestOptions? _options;
  final math.Random _random = math.Random();
  final Completer<void> _stopped = Completer<void>();
  late final StreamController<LiveSnapshot<T>> _controller;
  StreamIterator<String>? _lines;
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
    final lines = _lines;
    _lines = null;
    if (lines != null) {
      unawaited(lines.cancel().catchError((Object _) {}));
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
    var attempt = 0;
    while (_active) {
      Duration delay;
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
          attempt = 0;
        }
        delay = outcome.retry ?? _backoff(attempt++);
      } on TerraScaleError catch (error, stackTrace) {
        if (!_active) {
          return;
        }
        if (!error.isRetryable) {
          _fail(error, stackTrace);
          return;
        }
        final hinted = error.retryAfterSeconds;
        delay = hinted != null && hinted >= 0 ? _cap(Duration(seconds: hinted)) : _backoff(attempt++);
      } catch (error, stackTrace) {
        _fail(error, stackTrace);
        return;
      }
      await _sleep(delay);
    }
    _finish();
  }

  Duration _backoff(int attempt) {
    final shift = attempt > 16 ? 16 : attempt;
    final ceiling = math.min(
      maxLiveReconnectDelay.inMilliseconds,
      defaultLiveReconnectDelay.inMilliseconds * (1 << shift),
    );
    final half = ceiling ~/ 2;
    return Duration(milliseconds: half + _random.nextInt(ceiling - half + 1));
  }

  Duration _cap(Duration value) => value > maxLiveReconnectDelay ? maxLiveReconnectDelay : value;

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
    final pending = _transport.openEventStream(path: _path, jsonBody: _body, options: _options);
    final response = await Future.any<http.StreamedResponse?>(<Future<http.StreamedResponse?>>[
      pending,
      _stopped.future.then((_) => null),
    ]);
    if (response == null || !_active) {
      unawaited(
        pending.then<void>(
          (orphan) => orphan.stream.listen(null, onError: (Object _) {}).cancel(),
          onError: (Object _) {},
        ),
      );
      if (response != null) {
        unawaited(response.stream.listen(null, onError: (Object _) {}).cancel());
      }
      return null;
    }
    final contentType = response.headers['content-type']?.toLowerCase() ?? '';
    if (!contentType.startsWith('text/event-stream')) {
      unawaited(response.stream.listen(null, onError: (Object _) {}).cancel());
      return _Outcome(
        terminal: TerraScaleError(
          kind: TerraScaleErrorKind.parse,
          code: 'parse_error',
          message: 'Expected a text/event-stream response for the live query.',
          status: response.statusCode,
        ),
      );
    }
    final lines = StreamIterator<String>(
      response.stream.timeout(defaultLiveIdleTimeout).transform(utf8.decoder).transform(const LineSplitter()),
    );
    _lines = lines;
    try {
      return await _consume(lines);
    } finally {
      if (identical(_lines, lines)) {
        _lines = null;
      }
      unawaited(lines.cancel().catchError((Object _) {}));
    }
  }

  Future<_Outcome?> _consume(StreamIterator<String> lines) async {
    var event = '';
    final data = StringBuffer();
    var hasData = false;
    var size = 0;
    Duration? retry;
    var receivedSnapshot = false;
    for (;;) {
      bool more;
      try {
        more = await lines.moveNext();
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
      final line = lines.current;
      if (line.isEmpty) {
        if (hasData) {
          final action = _dispatch(event, data.toString(), retry);
          if (identical(action, _snapshotDelivered)) {
            receivedSnapshot = true;
          } else if (action != null) {
            return _Outcome(terminal: action.terminal, retry: action.retry, receivedSnapshot: receivedSnapshot);
          }
        }
        event = '';
        data.clear();
        hasData = false;
        size = 0;
        continue;
      }
      if (line.startsWith(':')) {
        continue;
      }
      final colon = line.indexOf(':');
      final field = colon < 0 ? line : line.substring(0, colon);
      var value = colon < 0 ? '' : line.substring(colon + 1);
      if (value.startsWith(' ')) {
        value = value.substring(1);
      }
      switch (field) {
        case 'event':
          event = value;
        case 'data':
          size += value.length + 1;
          if (size > maxLiveEventBytes) {
            return _Outcome(
              terminal: TerraScaleError(
                kind: TerraScaleErrorKind.parse,
                code: 'live_event_too_large',
                message: 'A live query event exceeded $maxLiveEventBytes bytes.',
              ),
            );
          }
          if (hasData) {
            data.write('\n');
          }
          data.write(value);
          hasData = true;
        case 'retry':
          final parsed = int.tryParse(value);
          if (parsed != null && parsed >= 0) {
            retry = _cap(Duration(milliseconds: parsed));
          }
      }
    }
  }

  static const _Outcome _snapshotDelivered = _Outcome();

  _Outcome? _dispatch(String event, String data, Duration? retry) {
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
        final body = _decodeObject(data);
        final code = body?['code'];
        final message = body?['message'];
        return _Outcome(
          terminal: TerraScaleError(
            kind: TerraScaleErrorKind.http,
            code: code is String && code.isNotEmpty ? code : 'live_error',
            message: message is String && message.isNotEmpty ? message : 'The live query failed.',
            retryable: false,
            cause: body,
          ),
        );
      case 'revoked':
        final reason = _reason(data, 'revoked');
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
        final reason = _reason(data, 'closed');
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
        return _Outcome(retry: retry ?? _defaultShutdownRetry);
      default:
        return null;
    }
  }

  LiveSnapshot<T>? _parseFrame(String data) {
    final frame = _decodeObject(data);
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
    final items = <StoredDocument<T>>[];
    if (rawPut != null) {
      if (rawPut is! List<Object?>) {
        throw _protocolError('Expected "put" in the live query result to be an array.', frame);
      }
      for (final raw in rawPut) {
        if (raw is! Map<Object?, Object?>) {
          throw _protocolError('Expected each live query document to be an object.', raw);
        }
        items.add(StoredDocument<T>.fromJson(coerceJsonMap(raw, 'live put[]'), _decode));
      }
    }
    final rawTotal = entry['total'];
    if (rawTotal != null && rawTotal is! num) {
      throw _protocolError('Expected "total" in the live query result to be a number.', frame);
    }
    return LiveSnapshot<T>(items: items, total: rawTotal is num ? rawTotal.toInt() : null);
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

Map<String, Object?>? _decodeObject(String data) {
  try {
    final decoded = jsonDecode(data);
    return decoded is Map<String, Object?> ? decoded : null;
  } on FormatException {
    return null;
  }
}

String _reason(String data, String fallback) {
  final reason = _decodeObject(data)?['reason'];
  return reason is String && reason.isNotEmpty ? reason : fallback;
}
