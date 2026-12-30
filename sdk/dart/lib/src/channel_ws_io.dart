import 'dart:async';
import 'dart:io';

import 'channel_ws.dart';

final class _IoChannelSocket implements PlatformChannelSocket {
  _IoChannelSocket(this._socket) {
    _socket.listen(
      (dynamic data) {
        if (data is String && !_messages.isClosed) {
          _messages.add(data);
        }
      },
      onError: (_) => _finish(),
      onDone: _finish,
      cancelOnError: true,
    );
  }

  final WebSocket _socket;
  final StreamController<String> _messages = StreamController<String>.broadcast();
  final Completer<String?> _closed = Completer<String?>();
  int? _closedCode;

  @override
  Stream<String> get messages => _messages.stream;

  @override
  Future<String?> get closedReason => _closed.future;

  @override
  int? get closedCode => _closedCode;

  @override
  void send(String text) {
    if (_socket.readyState == WebSocket.open) {
      _socket.add(text);
    }
  }

  @override
  Future<void> close([int code = 1000, String reason = '']) async {
    try {
      await _socket.close(code, reason);
    } catch (_) {}
    _finish();
  }

  void _finish() {
    _closedCode ??= _socket.closeCode;
    if (!_closed.isCompleted) {
      _closed.complete(_socket.closeReason);
    }
    if (!_messages.isClosed) {
      unawaited(_messages.close());
    }
  }
}

const bool isWebChannelPlatform = false;

Future<PlatformChannelSocket> connectPlatformChannelSocket(
  String url,
  Map<String, String> headers, {
  List<String> protocols = const <String>[],
}) async {
  return _IoChannelSocket(
    await WebSocket.connect(
      url,
      headers: headers,
      protocols: protocols.isEmpty ? null : protocols,
    ),
  );
}
