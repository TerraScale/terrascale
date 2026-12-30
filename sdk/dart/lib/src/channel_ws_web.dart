import 'dart:async';
import 'dart:js_interop';

import 'channel_ws.dart';
import 'errors.dart';

@JS('WebSocket')
extension type _JsWebSocket._(JSObject _) implements JSObject {
  external factory _JsWebSocket(String url, [JSAny? protocols]);
  external int get readyState;
  external void send(String data);
  external void close([int code, String reason]);
  external void addEventListener(String type, JSFunction listener);
}

extension type _JsEvent._(JSObject _) implements JSObject {
  external JSAny? get data;
  external int? get code;
  external String? get reason;
}

final class _WebChannelSocket implements PlatformChannelSocket {
  _WebChannelSocket(this._ws) {
    _ws.addEventListener(
      'message',
      ((_JsEvent event) {
        final raw = event.data;
        if (raw != null && raw.isA<JSString>() && !_messages.isClosed) {
          _messages.add((raw as JSString).toDart);
        }
      }).toJS,
    );
    _ws.addEventListener(
      'close',
      ((_JsEvent event) {
        _closedCode ??= event.code;
        if (!_closed.isCompleted) {
          _closed.complete(event.reason);
        }
        if (!_messages.isClosed) {
          unawaited(_messages.close());
        }
      }).toJS,
    );
    _ws.addEventListener(
      'error',
      ((_JsEvent _) {
        if (!_open.isCompleted) {
          _open.completeError(
            TerraScaleError(
              kind: TerraScaleErrorKind.network,
              code: 'socket_closed',
              message: 'Failed to open WebSocket connection.',
            ),
          );
        }
      }).toJS,
    );
    _ws.addEventListener(
      'open',
      ((_JsEvent _) {
        if (!_open.isCompleted) {
          _open.complete();
        }
      }).toJS,
    );
  }

  final _JsWebSocket _ws;
  final Completer<void> _open = Completer<void>();
  final StreamController<String> _messages = StreamController<String>.broadcast();
  final Completer<String?> _closed = Completer<String?>();
  int? _closedCode;

  Future<void> get opened => _open.future;

  @override
  Stream<String> get messages => _messages.stream;

  @override
  Future<String?> get closedReason => _closed.future;

  @override
  int? get closedCode => _closedCode;

  @override
  void send(String text) {
    if (_ws.readyState == 1) {
      _ws.send(text);
    }
  }

  @override
  Future<void> close([int code = 1000, String reason = '']) async {
    try {
      _ws.close(code, reason);
    } catch (_) {}
  }
}

const bool isWebChannelPlatform = true;

Future<PlatformChannelSocket> connectPlatformChannelSocket(
  String url,
  Map<String, String> headers, {
  List<String> protocols = const <String>[],
}) async {
  final jsProtocols = protocols.isEmpty
      ? null
      : protocols.map((p) => p.toJS).toList(growable: false).toJS;
  final ws = _WebChannelSocket(
    jsProtocols == null ? _JsWebSocket(url) : _JsWebSocket(url, jsProtocols),
  );
  await ws.opened;
  return ws;
}
