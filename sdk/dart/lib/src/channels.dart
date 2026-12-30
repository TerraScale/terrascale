import 'dart:async';
import 'dart:convert';
import 'dart:math';

import 'channel_ws.dart';
import 'channel_ws_stub.dart'
    if (dart.library.io) 'channel_ws_io.dart'
    if (dart.library.js_interop) 'channel_ws_web.dart';
import 'errors.dart';
import 'path.dart';
import 'transport.dart';

const int maxChannelFrameBytes = 64 * 1024;

const Set<String> fatalChannelCloseReasons = <String>{
  'api_key_revoked',
  'session_revoked',
  'unauthorized',
  'forbidden',
  'insufficient_scope',
  'insufficient_role',
  'project_deleted',
  'database_deleted',
  'quota_exceeded',
};

final RegExp _channelNamePattern = RegExp(r'^[A-Za-z0-9_:-]{1,96}$');

enum ChannelSocketStatus { connecting, open, reconnecting, closed }

enum ChannelEventOp { subscribed, unsubscribed, broadcast, presence, error, unknown }

final class PresenceMember {
  const PresenceMember({required this.id, this.data});

  final String id;
  final Object? data;

  factory PresenceMember.fromJson(Map<String, Object?> json) {
    return PresenceMember(
      id: (json['id'] as String?) ?? '',
      data: json['data'],
    );
  }
}

final class ChannelEvent {
  const ChannelEvent({
    required this.op,
    required this.channel,
    this.event,
    this.data,
    this.code,
    this.message,
    this.retryAfterMs,
  });

  final ChannelEventOp op;
  final String channel;
  final String? event;
  final Object? data;
  final String? code;
  final String? message;
  final int? retryAfterMs;

  factory ChannelEvent.fromJson(Map<String, Object?> json) {
    final opStr = (json['op'] as String?) ?? '';
    final op = switch (opStr) {
      'subscribed' => ChannelEventOp.subscribed,
      'unsubscribed' => ChannelEventOp.unsubscribed,
      'broadcast' => ChannelEventOp.broadcast,
      'presence' => ChannelEventOp.presence,
      'error' => ChannelEventOp.error,
      _ => ChannelEventOp.unknown,
    };
    final rawRetry = json['retryAfterMs'];
    final retry = rawRetry is num && rawRetry > 0 ? rawRetry.toInt() : null;
    return ChannelEvent(
      op: op,
      channel: (json['channel'] as String?) ?? '',
      event: json['event'] as String?,
      data: json['data'],
      code: json['code'] as String?,
      message: json['message'] as String?,
      retryAfterMs: retry,
    );
  }

  List<PresenceMember> presence() {
    final raw = data;
    if (raw is! List) {
      return const <PresenceMember>[];
    }
    final result = <PresenceMember>[];
    for (final item in raw) {
      if (item is Map<String, Object?>) {
        result.add(PresenceMember.fromJson(item));
      } else if (item is Map) {
        result.add(PresenceMember.fromJson(item.cast<String, Object?>()));
      }
    }
    return result;
  }

  TerraScaleError? get error {
    if (op != ChannelEventOp.error) {
      return null;
    }
    return TerraScaleError(
      kind: TerraScaleErrorKind.http,
      code: (code != null && code!.isNotEmpty) ? code! : 'internal_error',
      message: (message != null && message!.isNotEmpty) ? message! : 'Channel request failed.',
    );
  }
}

final class ChannelSocketOptions {
  const ChannelSocketOptions({
    this.reconnect = true,
    this.minReconnectDelay = const Duration(milliseconds: 500),
    this.maxReconnectDelay = const Duration(seconds: 30),
    this.maxReconnectAttempts,
    this.joinTimeout = const Duration(seconds: 30),
  });

  final bool reconnect;
  final Duration minReconnectDelay;
  final Duration maxReconnectDelay;
  final int? maxReconnectAttempts;
  final Duration joinTimeout;
}

final class Channel {
  Channel._(this._socket, this.name);

  final ChannelSocket _socket;
  final String name;
  final StreamController<ChannelEvent> _events = StreamController<ChannelEvent>.broadcast();
  Completer<void> _joined = Completer<void>();
  List<PresenceMember> _members = const <PresenceMember>[];
  Object? _tracked;
  bool _hasTracked = false;
  bool _left = false;

  Stream<ChannelEvent> get events => _events.stream;

  List<PresenceMember> get presence => List<PresenceMember>.unmodifiable(_members);

  void broadcast(String event, [Object? data]) {
    if (event.isEmpty) {
      throw TerraScaleError(
        kind: TerraScaleErrorKind.invalid,
        code: 'invalid_event',
        message: 'Channel event name must not be empty.',
      );
    }
    _socket._send(<String, Object?>{'op': 'broadcast', 'channel': name, 'event': event, 'data': data});
  }

  void track([Object? data]) {
    _tracked = data;
    _hasTracked = true;
    _socket._send(<String, Object?>{'op': 'track', 'channel': name, 'data': data});
  }

  void untrack() {
    _tracked = null;
    _hasTracked = false;
    _socket._send(<String, Object?>{'op': 'untrack', 'channel': name});
  }

  Future<void> leave() async {
    if (_left) {
      return;
    }
    _left = true;
    _socket._leave(name);
    if (!_events.isClosed) {
      await _events.close();
    }
  }
}

final class ChannelSocket {
  ChannelSocket._(this._transport, this._path, this._options);

  final TerraScaleTransport _transport;
  final String _path;
  final ChannelSocketOptions _options;
  final Random _random = Random();
  final Map<String, Channel> _channels = <String, Channel>{};
  final StreamController<ChannelSocketStatus> _statusStream = StreamController<ChannelSocketStatus>.broadcast();
  PlatformChannelSocket? _conn;
  StreamSubscription<String>? _sub;
  ChannelSocketStatus _status = ChannelSocketStatus.connecting;
  TerraScaleError? _error;
  String? _fatalReason;
  int? _retryAfterMs;
  bool _closed = false;

  static Future<ChannelSocket> connect({
    required TerraScaleTransport transport,
    required String? projectId,
    required String database,
    ChannelSocketOptions options = const ChannelSocketOptions(),
  }) async {
    final path = buildScopedPath(projectId, <String>['databases', database, 'channels', 'socket']);
    final socket = ChannelSocket._(transport, path, options);
    await socket._open();
    return socket;
  }

  ChannelSocketStatus get status => _status;

  Stream<ChannelSocketStatus> get statuses => _statusStream.stream;

  TerraScaleError? get error => _error;

  Future<Channel> join(String name) async {
    if (!_channelNamePattern.hasMatch(name)) {
      throw TerraScaleError(
        kind: TerraScaleErrorKind.invalid,
        code: 'invalid_channel',
        message: 'Channel name must match ^[A-Za-z0-9_:-]{1,96}\$.',
      );
    }
    if (_closed) {
      throw _error ?? TerraScaleError(kind: TerraScaleErrorKind.aborted, code: 'socket_closed', message: 'The channel socket is closed.');
    }
    final channel = Channel._(this, name);
    _channels[name] = channel;
    _send(<String, Object?>{'op': 'subscribe', 'channel': name});
    try {
      await channel._joined.future.timeout(_options.joinTimeout);
    } catch (_) {
      _leave(name);
      rethrow;
    }
    return channel;
  }

  Future<void> close() async {
    if (_closed) {
      return;
    }
    _closed = true;
    _setStatus(ChannelSocketStatus.closed);
    await _sub?.cancel();
    _sub = null;
    final conn = _conn;
    _conn = null;
    if (conn != null) {
      await conn.close(1000, 'closed');
    }
    for (final ch in _channels.values) {
      if (!ch._joined.isCompleted) {
        ch._joined.completeError(
          TerraScaleError(kind: TerraScaleErrorKind.aborted, code: 'socket_closed', message: 'The channel socket is closed.'),
        );
      }
      if (!ch._events.isClosed) {
        unawaited(ch._events.close());
      }
    }
    _channels.clear();
    if (!_statusStream.isClosed) {
      await _statusStream.close();
    }
  }

  void _send(Map<String, Object?> frame) {
    final text = jsonEncode(frame);
    if (utf8.encode(text).length > maxChannelFrameBytes) {
      throw TerraScaleError(
        kind: TerraScaleErrorKind.invalid,
        code: 'frame_too_large',
        message: 'Channel frames are limited to 64 KiB.',
      );
    }
    if (_closed) {
      throw _error ?? TerraScaleError(kind: TerraScaleErrorKind.aborted, code: 'socket_closed', message: 'The channel socket is closed.');
    }
    final conn = _conn;
    if (conn == null) {
      throw TerraScaleError(kind: TerraScaleErrorKind.network, code: 'socket_closed', message: 'The channel socket is reconnecting.');
    }
    conn.send(text);
  }

  void _leave(String name) {
    final removed = _channels.remove(name);
    if (removed != null && !_closed) {
      final conn = _conn;
      if (conn != null) {
        conn.send(jsonEncode(<String, Object?>{'op': 'unsubscribe', 'channel': name}));
      }
    }
  }

  Future<void> _open() async {
    final base = _transport.baseUrl.replaceAll(RegExp(r'/+$'), '');
    final wsBase = base.startsWith('https://')
        ? 'wss://${base.substring(8)}'
        : base.startsWith('http://')
            ? 'ws://${base.substring(7)}'
            : base;
    final cred = await _transport.resolveBatchCredential();
    final hasToken = cred.token != null && cred.token!.isNotEmpty;
    final headers = <String, String>{};
    var protocols = const <String>[];
    if (isWebChannelPlatform && hasToken) {
      final ticketPath = _path.replaceFirst(RegExp(r'/socket$'), '/ticket');
      final response = await _transport.requestJsonObject(
        method: 'POST',
        path: ticketPath,
      );
      final ticket = response['ticket'];
      if (ticket is! String || ticket.isEmpty) {
        throw TerraScaleError(
          kind: TerraScaleErrorKind.parse,
          code: 'parse_error',
          message: 'Channel ticket response is missing a ticket.',
        );
      }
      final rawProtocol = response['protocol'];
      final protocol = (rawProtocol is String && rawProtocol.isNotEmpty) ? rawProtocol : 'terrascale.v1';
      protocols = <String>[protocol, 'terrascale.ticket.$ticket'];
    } else if (hasToken) {
      headers['authorization'] = 'Bearer ${cred.token}';
    }
    final conn = await connectPlatformChannelSocket('$wsBase$_path', headers, protocols: protocols);
    if (_closed) {
      await conn.close(1000, 'closed');
      return;
    }
    _conn = conn;
    _setStatus(ChannelSocketStatus.open);
    _sub = conn.messages.listen(_onMessage);
    unawaited(_watchClose(conn));
    for (final ch in _channels.values) {
      ch._joined = Completer<void>();
      conn.send(jsonEncode(<String, Object?>{'op': 'subscribe', 'channel': ch.name}));
      if (ch._hasTracked) {
        conn.send(jsonEncode(<String, Object?>{'op': 'track', 'channel': ch.name, 'data': ch._tracked}));
      }
    }
  }

  void _onMessage(String text) {
    Object? decoded;
    try {
      decoded = jsonDecode(text);
    } catch (_) {
      return;
    }
    if (decoded is! Map) {
      return;
    }
    final event = ChannelEvent.fromJson(decoded.cast<String, Object?>());
    if (event.retryAfterMs != null) {
      _retryAfterMs = event.retryAfterMs;
    }
    if (event.op == ChannelEventOp.error && event.channel.isEmpty && event.code != null && fatalChannelCloseReasons.contains(event.code)) {
      _fatalReason = event.code;
    }
    final ch = _channels[event.channel];
    if (ch == null) {
      return;
    }
    if (event.op == ChannelEventOp.subscribed && !ch._joined.isCompleted) {
      ch._joined.complete();
    } else if (event.op == ChannelEventOp.presence) {
      ch._members = event.presence();
    } else if (event.op == ChannelEventOp.error && !ch._joined.isCompleted) {
      ch._joined.completeError(event.error!);
    }
    if (!ch._events.isClosed) {
      ch._events.add(event);
    }
  }

  Future<void> _watchClose(PlatformChannelSocket conn) async {
    final reason = (await conn.closedReason) ?? '';
    if (_closed || !identical(_conn, conn)) {
      return;
    }
    _conn = null;
    await _sub?.cancel();
    _sub = null;
    final fatal = _fatalReason ?? (fatalChannelCloseReasons.contains(reason) ? reason : null);
    if (fatal != null) {
      _fail(TerraScaleError(kind: TerraScaleErrorKind.http, code: fatal, message: 'The connection was closed: $fatal.'));
      return;
    }
    if (!_options.reconnect) {
      _fail(TerraScaleError(kind: TerraScaleErrorKind.network, code: 'socket_closed', message: 'The channel socket closed.'));
      return;
    }
    await _reconnectLoop();
  }

  Future<void> _reconnectLoop() async {
    var attempt = 0;
    while (!_closed) {
      if (_options.maxReconnectAttempts != null && attempt >= _options.maxReconnectAttempts!) {
        _fail(TerraScaleError(kind: TerraScaleErrorKind.network, code: 'socket_closed', message: 'Channel reconnect limit reached.'));
        return;
      }
      _setStatus(ChannelSocketStatus.reconnecting);
      final retryMs = _retryAfterMs;
      _retryAfterMs = null;
      final delayMs = retryMs != null && retryMs > 0
          ? min(retryMs, 60000)
          : () {
              final cap = min(
                _options.maxReconnectDelay.inMilliseconds,
                _options.minReconnectDelay.inMilliseconds * (1 << min(attempt, 10)),
              );
              return (cap * 0.25 + _random.nextDouble() * cap * 0.75).toInt();
            }();
      attempt++;
      await Future<void>.delayed(Duration(milliseconds: delayMs));
      if (_closed) {
        return;
      }
      try {
        await _open();
        return;
      } on TerraScaleError catch (err) {
        if (err.status == 401 || err.status == 403) {
          _fail(err);
          return;
        }
      } catch (_) {}
    }
  }

  void _fail(TerraScaleError error) {
    _closed = true;
    _error = error;
    _setStatus(ChannelSocketStatus.closed);
    for (final ch in _channels.values) {
      if (!ch._joined.isCompleted) {
        ch._joined.completeError(error);
      }
      if (!ch._events.isClosed) {
        ch._events.add(ChannelEvent(op: ChannelEventOp.error, channel: ch.name, code: error.code, message: error.message));
        unawaited(ch._events.close());
      }
    }
    _channels.clear();
    if (!_statusStream.isClosed) {
      unawaited(_statusStream.close());
    }
  }

  void _setStatus(ChannelSocketStatus next) {
    if (_status == next) {
      return;
    }
    _status = next;
    if (!_statusStream.isClosed) {
      _statusStream.add(next);
    }
  }
}
