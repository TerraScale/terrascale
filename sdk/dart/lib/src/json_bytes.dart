import 'dart:convert';
import 'dart:typed_data';

const int _maxPlainDepth = 64;
const int _initialSize = 512;
const String _hexDigits = '0123456789abcdef';
final Converter<Object?, List<int>> _anyValueEncoder = JsonUtf8Encoder();

Uint8List encodeJsonBytes(Object? value) {
  final writer = _PlainJsonWriter();
  if (writer.write(value, 0)) {
    return writer.takeBytes();
  }
  final encoded = _anyValueEncoder.convert(value);
  return encoded is Uint8List ? encoded : Uint8List.fromList(encoded);
}

final class _PlainJsonWriter {
  Uint8List _bytes = Uint8List(_initialSize);
  int _length = 0;

  Uint8List takeBytes() => Uint8List.sublistView(_bytes, 0, _length);

  void _reserve(int extra) {
    final needed = _length + extra;
    if (needed <= _bytes.length) {
      return;
    }
    final doubled = _bytes.length * 2;
    final grown = Uint8List(needed > doubled ? needed : doubled);
    grown.setRange(0, _length, _bytes);
    _bytes = grown;
  }

  bool write(Object? value, int depth) {
    if (value is String) {
      return _writeString(value);
    }
    if (value is num) {
      if (!value.isFinite) {
        return false;
      }
      _writeAscii(value.toString());
      return true;
    }
    if (value == null) {
      _writeAscii('null');
      return true;
    }
    if (value is bool) {
      _writeAscii(value ? 'true' : 'false');
      return true;
    }
    if (depth >= _maxPlainDepth) {
      return false;
    }
    if (value is Map<String, Object?>) {
      return _writeMap(value, depth);
    }
    if (value is List<Object?>) {
      return _writeList(value, depth);
    }
    return false;
  }

  bool _writeMap(Map<String, Object?> map, int depth) {
    _writeByte(0x7B);
    var first = true;
    for (final entry in map.entries) {
      if (!first) {
        _writeByte(0x2C);
      }
      first = false;
      if (!_writeString(entry.key)) {
        return false;
      }
      _writeByte(0x3A);
      if (!write(entry.value, depth + 1)) {
        return false;
      }
    }
    _writeByte(0x7D);
    return true;
  }

  bool _writeList(List<Object?> list, int depth) {
    _writeByte(0x5B);
    for (var i = 0; i < list.length; i++) {
      if (i > 0) {
        _writeByte(0x2C);
      }
      if (!write(list[i], depth + 1)) {
        return false;
      }
    }
    _writeByte(0x5D);
    return true;
  }

  void _writeByte(int byte) {
    if (_length == _bytes.length) {
      _reserve(1);
    }
    _bytes[_length++] = byte;
  }

  void _writeAscii(String text) {
    final count = text.length;
    _reserve(count);
    final bytes = _bytes;
    final start = _length;
    for (var i = 0; i < count; i++) {
      bytes[start + i] = text.codeUnitAt(i);
    }
    _length = start + count;
  }

  bool _writeString(String text) {
    final count = text.length;
    _reserve(count + 2);
    final bytes = _bytes;
    var at = _length;
    bytes[at++] = 0x22;
    for (var i = 0; i < count; i++) {
      final code = text.codeUnitAt(i);
      if (code >= 0x80 || code < 0x20 || code == 0x22 || code == 0x5C) {
        _length = at;
        return _writeStringRest(text, i);
      }
      bytes[at++] = code;
    }
    bytes[at++] = 0x22;
    _length = at;
    return true;
  }

  bool _writeStringRest(String text, int from) {
    final count = text.length;
    _reserve((count - from) * 6 + 1);
    final bytes = _bytes;
    var at = _length;
    for (var i = from; i < count; i++) {
      final code = text.codeUnitAt(i);
      if (code < 0x80) {
        if (code >= 0x20 && code != 0x22 && code != 0x5C) {
          bytes[at++] = code;
          continue;
        }
        bytes[at++] = 0x5C;
        final short = switch (code) {
          0x22 || 0x5C => code,
          0x08 => 0x62,
          0x09 => 0x74,
          0x0A => 0x6E,
          0x0C => 0x66,
          0x0D => 0x72,
          _ => 0,
        };
        if (short != 0) {
          bytes[at++] = short;
          continue;
        }
        bytes[at++] = 0x75;
        bytes[at++] = 0x30;
        bytes[at++] = 0x30;
        bytes[at++] = _hexDigits.codeUnitAt(code >> 4);
        bytes[at++] = _hexDigits.codeUnitAt(code & 0xF);
      } else if (code < 0x800) {
        bytes[at++] = 0xC0 | (code >> 6);
        bytes[at++] = 0x80 | (code & 0x3F);
      } else if (code < 0xD800 || code > 0xDFFF) {
        bytes[at++] = 0xE0 | (code >> 12);
        bytes[at++] = 0x80 | ((code >> 6) & 0x3F);
        bytes[at++] = 0x80 | (code & 0x3F);
      } else {
        final next = code <= 0xDBFF && i + 1 < count ? text.codeUnitAt(i + 1) : 0;
        if (next < 0xDC00 || next > 0xDFFF) {
          return false;
        }
        i++;
        final point = 0x10000 + ((code - 0xD800) << 10) + (next - 0xDC00);
        bytes[at++] = 0xF0 | (point >> 18);
        bytes[at++] = 0x80 | ((point >> 12) & 0x3F);
        bytes[at++] = 0x80 | ((point >> 6) & 0x3F);
        bytes[at++] = 0x80 | (point & 0x3F);
      }
    }
    bytes[at++] = 0x22;
    _length = at;
    return true;
  }
}
