import 'dart:convert';
import 'dart:typed_data';

import 'errors.dart';

const int defaultMaxSseEventBytes = 32 * 1024 * 1024;

final Uint8List _eventBytes = Uint8List.fromList('event'.codeUnits);
final Uint8List _dataBytes = Uint8List.fromList('data'.codeUnits);
final Uint8List _retryBytes = Uint8List.fromList('retry'.codeUnits);
final Uint8List _liveBytes = Uint8List.fromList('live'.codeUnits);
final Uint8List _errorBytes = Uint8List.fromList('error'.codeUnits);
final Uint8List _revokedBytes = Uint8List.fromList('revoked'.codeUnits);
final Uint8List _closedBytes = Uint8List.fromList('closed'.codeUnits);
final Uint8List _shutdownBytes = Uint8List.fromList('shutdown'.codeUnits);

enum _SseEventKind { none, live, error, revoked, closed, shutdown, other }

bool _bytesEqual(Uint8List buf, int start, int len, Uint8List expected) {
  if (len != expected.length) {
    return false;
  }
  for (var i = 0; i < len; i++) {
    if (buf[start + i] != expected[i]) {
      return false;
    }
  }
  return true;
}

_SseEventKind _classifyEvent(Uint8List buf, int start, int len) {
  if (len == 4 && _bytesEqual(buf, start, len, _liveBytes)) {
    return _SseEventKind.live;
  }
  if (len == 5 && _bytesEqual(buf, start, len, _errorBytes)) {
    return _SseEventKind.error;
  }
  if (len == 7 && _bytesEqual(buf, start, len, _revokedBytes)) {
    return _SseEventKind.revoked;
  }
  if (len == 6 && _bytesEqual(buf, start, len, _closedBytes)) {
    return _SseEventKind.closed;
  }
  if (len == 8 && _bytesEqual(buf, start, len, _shutdownBytes)) {
    return _SseEventKind.shutdown;
  }
  return _SseEventKind.other;
}

int? _parseAsciiNonNegInt(Uint8List buf, int start, int end) {
  if (start >= end) {
    return null;
  }
  if (end - start <= 15) {
    var result = 0;
    for (var i = start; i < end; i++) {
      final d = buf[i] - 0x30;
      if (d < 0 || d > 9) {
        return null;
      }
      result = result * 10 + d;
    }
    return result;
  }
  for (var i = start; i < end; i++) {
    final d = buf[i] - 0x30;
    if (d < 0 || d > 9) {
      return null;
    }
  }
  final parsed = int.tryParse(ascii.decode(buf.sublist(start, end)));
  return parsed != null && parsed >= 0 ? parsed : null;
}

final class SseByteParser {
  SseByteParser({this.maxEventBytes = defaultMaxSseEventBytes});

  final int maxEventBytes;
  final BytesBuilder _lineBuf = BytesBuilder(copy: false);
  final BytesBuilder _dataBuf = BytesBuilder(copy: false);
  Uint8List? _singleChunk;
  int _singleStart = 0;
  int _singleEnd = 0;
  bool _hasSingle = false;
  bool _hasMulti = false;
  bool _sawCr = false;
  _SseEventKind _event = _SseEventKind.none;
  int _dataSize = 0;
  int? _retryMs;

  TerraScaleError? addChunk(
    List<int> chunk,
    void Function(String event, Uint8List data, int? retryMs) onEvent,
  ) {
    final Uint8List bytes = chunk is Uint8List ? chunk : Uint8List.fromList(chunk);
    final len = bytes.length;
    var start = 0;
    if (_sawCr) {
      _sawCr = false;
      if (len > 0 && bytes[0] == 0x0A) {
        start = 1;
      }
    }
    while (start < len) {
      var lineEnd = -1;
      var sep = 0;
      for (var i = start; i < len; i++) {
        final b = bytes[i];
        if (b == 0x0A || b == 0x0D) {
          lineEnd = i;
          sep = b;
          break;
        }
      }
      if (lineEnd < 0) {
        _lineBuf.add(Uint8List.sublistView(bytes, start, len));
        _detachSingle();
        return null;
      }
      final int nextStart;
      if (sep == 0x0D) {
        if (lineEnd + 1 < len && bytes[lineEnd + 1] == 0x0A) {
          nextStart = lineEnd + 2;
        } else {
          if (lineEnd + 1 == len) {
            _sawCr = true;
          }
          nextStart = lineEnd + 1;
        }
      } else {
        nextStart = lineEnd + 1;
      }
      if (_lineBuf.isEmpty) {
        final err = _handleLine(bytes, start, lineEnd, onEvent);
        if (err != null) {
          return err;
        }
      } else {
        if (lineEnd > start) {
          _lineBuf.add(Uint8List.sublistView(bytes, start, lineEnd));
        }
        final full = _lineBuf.takeBytes();
        final err = _handleLine(full, 0, full.length, onEvent);
        if (err != null) {
          return err;
        }
      }
      start = nextStart;
    }
    _detachSingle();
    return null;
  }

  void _detachSingle() {
    if (_hasSingle && !_hasMulti) {
      final chunk = _singleChunk!;
      if (_singleEnd > _singleStart) {
        _dataBuf.add(Uint8List.sublistView(chunk, _singleStart, _singleEnd));
      }
      _singleChunk = null;
      _hasSingle = false;
      _hasMulti = true;
    }
  }

  TerraScaleError? flush(void Function(String event, Uint8List data, int? retryMs) onEvent) {
    if (_lineBuf.isNotEmpty) {
      final full = _lineBuf.takeBytes();
      return _handleLine(full, 0, full.length, onEvent);
    }
    return null;
  }

  TerraScaleError? _handleLine(
    Uint8List buf,
    int start,
    int end,
    void Function(String event, Uint8List data, int? retryMs) onEvent,
  ) {
    if (end == start) {
      if (_hasSingle || _hasMulti) {
        final eventName = _eventName(_event);
        final Uint8List payload = (_hasSingle && !_hasMulti)
            ? Uint8List.sublistView(_singleChunk!, _singleStart, _singleEnd)
            : _dataBuf.takeBytes();
        final retry = _retryMs;
        _resetEvent();
        onEvent(eventName, payload, retry);
      } else {
        _event = _SseEventKind.none;
        _dataSize = 0;
      }
      return null;
    }
    if (buf[start] == 0x3A) {
      return null;
    }
    var colon = -1;
    for (var i = start; i < end; i++) {
      if (buf[i] == 0x3A) {
        colon = i;
        break;
      }
    }
    final int fieldEnd;
    int valStart;
    if (colon < 0) {
      fieldEnd = end;
      valStart = end;
    } else {
      fieldEnd = colon;
      valStart = colon + 1;
      if (valStart < end && buf[valStart] == 0x20) {
        valStart++;
      }
    }
    final fieldLen = fieldEnd - start;
    final valLen = end - valStart;
    if (fieldLen == 4 && _bytesEqual(buf, start, 4, _dataBytes)) {
      final limit = maxEventBytes < 1 ? 1 : maxEventBytes;
      _dataSize += valLen + 1;
      if (_dataSize > limit) {
        return TerraScaleError(
          kind: TerraScaleErrorKind.parse,
          code: 'live_event_too_large',
          message: 'A live query event exceeded $limit bytes.',
        );
      }
      if (!_hasSingle && !_hasMulti) {
        _singleChunk = buf;
        _singleStart = valStart;
        _singleEnd = end;
        _hasSingle = true;
      } else {
        if (_hasSingle && !_hasMulti) {
          _dataBuf.add(Uint8List.sublistView(_singleChunk!, _singleStart, _singleEnd));
          _singleChunk = null;
          _hasSingle = false;
          _hasMulti = true;
        }
        _dataBuf.addByte(0x0A);
        if (valLen > 0) {
          _dataBuf.add(Uint8List.sublistView(buf, valStart, end));
        }
      }
    } else if (fieldLen == 5 && _bytesEqual(buf, start, 5, _eventBytes)) {
      _event = _classifyEvent(buf, valStart, valLen);
    } else if (fieldLen == 5 && _bytesEqual(buf, start, 5, _retryBytes)) {
      final parsed = _parseAsciiNonNegInt(buf, valStart, end);
      if (parsed != null) {
        _retryMs = parsed;
      }
    }
    return null;
  }

  void _resetEvent() {
    _event = _SseEventKind.none;
    _singleChunk = null;
    _singleStart = 0;
    _singleEnd = 0;
    _hasSingle = false;
    _hasMulti = false;
    _dataSize = 0;
    _dataBuf.clear();
  }

  static String _eventName(_SseEventKind kind) => switch (kind) {
        _SseEventKind.live => 'live',
        _SseEventKind.error => 'error',
        _SseEventKind.revoked => 'revoked',
        _SseEventKind.closed => 'closed',
        _SseEventKind.shutdown => 'shutdown',
        _SseEventKind.none || _SseEventKind.other => '',
      };
}
