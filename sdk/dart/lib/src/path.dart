import 'dart:convert';
import 'dart:typed_data';

import 'errors.dart';

final Uint8List _headerNameTable = _buildHeaderNameTable();
final Uint8List _unreservedTable = _buildUnreservedTable();

Uint8List _buildHeaderNameTable() {
  final table = Uint8List(128);
  const chars = r"!#$%&'*+-.^_`|~0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";
  for (var i = 0; i < chars.length; i++) {
    table[chars.codeUnitAt(i)] = 1;
  }
  return table;
}

Uint8List _buildUnreservedTable() {
  final table = Uint8List(128);
  for (var c = 0x41; c <= 0x5A; c++) {
    table[c] = 1;
  }
  for (var c = 0x61; c <= 0x7A; c++) {
    table[c] = 1;
  }
  for (var c = 0x30; c <= 0x39; c++) {
    table[c] = 1;
  }
  table[0x2D] = 1;
  table[0x2E] = 1;
  table[0x5F] = 1;
  table[0x7E] = 1;
  return table;
}

bool isValidHeaderName(String name) {
  final len = name.length;
  if (len == 0) {
    return false;
  }
  final table = _headerNameTable;
  for (var i = 0; i < len; i++) {
    final code = name.codeUnitAt(i);
    if (code >= 128 || table[code] == 0) {
      return false;
    }
  }
  return true;
}

bool isValidHeaderValue(String value) {
  final len = value.length;
  for (var i = 0; i < len; i++) {
    final code = value.codeUnitAt(i);
    if (code < 0x20) {
      if (code != 0x09) {
        return false;
      }
    } else if (code == 0x7F || code > 0xFF) {
      return false;
    }
  }
  return true;
}

String trimTrailingSlashes(String value) {
  var end = value.length;
  while (end > 0 && value.codeUnitAt(end - 1) == 0x2F) {
    end--;
  }
  return end == value.length ? value : value.substring(0, end);
}

String validateAndNormalizeBaseUrl(String rawUrl) {
  final trimmed = trimTrailingSlashes(rawUrl.trim());
  final parsed = Uri.tryParse(trimmed);
  if (parsed == null || !parsed.hasScheme || (parsed.scheme != 'http' && parsed.scheme != 'https') || parsed.host.isEmpty) {
    throw TerraScaleError(
      kind: TerraScaleErrorKind.invalid,
      code: 'invalid_request',
      message: 'Base URL must be a valid http or https URL.',
    );
  }
  return trimmed;
}

String? pathSegmentProblem(String segment) {
  final len = segment.length;
  if (len == 0) {
    return 'empty path segments are not allowed.';
  }
  if (segment.codeUnitAt(0) == 0x2E) {
    if (len == 1 || (len == 2 && segment.codeUnitAt(1) == 0x2E)) {
      return "'.' and '..' path segments are not allowed.";
    }
  }
  for (var i = 0; i < len; i++) {
    final code = segment.codeUnitAt(i);
    if (code == 0x5C) {
      return 'backslashes are not allowed.';
    }
    if (code <= 0x1F || code == 0x7F) {
      return 'control characters are not allowed.';
    }
    if (code >= 0xD800 && code <= 0xDFFF) {
      final hasTrail = code <= 0xDBFF && i + 1 < len;
      final trail = hasTrail ? segment.codeUnitAt(i + 1) : 0;
      if (trail < 0xDC00 || trail > 0xDFFF) {
        return 'lone UTF-16 surrogates are not allowed.';
      }
      i++;
    }
  }
  return null;
}

String encodePathSegment(String segment) {
  final len = segment.length;
  if (len == 0) {
    _throwInvalidSegment(segment, 'empty path segments are not allowed.');
  }
  if (segment.codeUnitAt(0) == 0x2E) {
    if (len == 1 || (len == 2 && segment.codeUnitAt(1) == 0x2E)) {
      _throwInvalidSegment(segment, "'.' and '..' path segments are not allowed.");
    }
  }
  final table = _unreservedTable;
  var allUnreserved = true;
  for (var i = 0; i < len; i++) {
    final code = segment.codeUnitAt(i);
    if (code < 128) {
      if (table[code] != 0) {
        continue;
      }
      if (code == 0x5C) {
        _throwInvalidSegment(segment, 'backslashes are not allowed.');
      }
      if (code <= 0x1F || code == 0x7F) {
        _throwInvalidSegment(segment, 'control characters are not allowed.');
      }
      allUnreserved = false;
    } else {
      if (code >= 0xD800 && code <= 0xDFFF) {
        final hasTrail = code <= 0xDBFF && i + 1 < len;
        final trail = hasTrail ? segment.codeUnitAt(i + 1) : 0;
        if (trail < 0xDC00 || trail > 0xDFFF) {
          _throwInvalidSegment(segment, 'lone UTF-16 surrogates are not allowed.');
        }
        i++;
      }
      allUnreserved = false;
    }
  }
  if (allUnreserved) {
    return segment;
  }
  final buffer = StringBuffer();
  _writePercentEncodedBytes(buffer, utf8.encode(segment));
  return buffer.toString();
}

Never _throwInvalidSegment(String segment, String problem) {
  throw TerraScaleError(
    kind: TerraScaleErrorKind.invalid,
    code: 'validation_error',
    message: 'Invalid path segment ${jsonEncode(segment)}: $problem',
  );
}

String buildScopedPath(String? projectId, List<String> segments) {
  final buffer = StringBuffer();
  if (projectId != null && projectId.isNotEmpty) {
    buffer.write('/projects/');
    _writeValidatedSegment(buffer, projectId);
  }
  for (var i = 0; i < segments.length; i++) {
    buffer.write('/');
    _writeValidatedSegment(buffer, segments[i]);
  }
  return buffer.toString();
}

void _writeValidatedSegment(StringBuffer buffer, String segment) {
  final len = segment.length;
  if (len == 0) {
    _throwInvalidSegment(segment, 'empty path segments are not allowed.');
  }
  if (segment.codeUnitAt(0) == 0x2E) {
    if (len == 1 || (len == 2 && segment.codeUnitAt(1) == 0x2E)) {
      _throwInvalidSegment(segment, "'.' and '..' path segments are not allowed.");
    }
  }
  final table = _unreservedTable;
  var allUnreserved = true;
  for (var i = 0; i < len; i++) {
    final code = segment.codeUnitAt(i);
    if (code < 128) {
      if (table[code] != 0) {
        continue;
      }
      if (code == 0x5C) {
        _throwInvalidSegment(segment, 'backslashes are not allowed.');
      }
      if (code <= 0x1F || code == 0x7F) {
        _throwInvalidSegment(segment, 'control characters are not allowed.');
      }
      allUnreserved = false;
    } else {
      if (code >= 0xD800 && code <= 0xDFFF) {
        final hasTrail = code <= 0xDBFF && i + 1 < len;
        final trail = hasTrail ? segment.codeUnitAt(i + 1) : 0;
        if (trail < 0xDC00 || trail > 0xDFFF) {
          _throwInvalidSegment(segment, 'lone UTF-16 surrogates are not allowed.');
        }
        i++;
      }
      allUnreserved = false;
    }
  }
  if (allUnreserved) {
    buffer.write(segment);
    return;
  }
  _writePercentEncodedBytes(buffer, utf8.encode(segment));
}

String appendPathSegment(String basePath, String segment) {
  return '$basePath/${encodePathSegment(segment)}';
}

String encodeQueryString(Map<String, String?>? params) {
  if (params == null || params.isEmpty) {
    return '';
  }
  StringBuffer? buffer;
  for (final entry in params.entries) {
    final value = entry.value;
    if (value == null) {
      continue;
    }
    if (buffer == null) {
      buffer = StringBuffer('?');
    } else {
      buffer.write('&');
    }
    writePercentEncodedQuery(buffer, entry.key);
    buffer.write('=');
    writePercentEncodedQuery(buffer, value);
  }
  return buffer == null ? '' : buffer.toString();
}

String encodeQueryPairs(List<String> pairs) {
  if (pairs.isEmpty) {
    return '';
  }
  final buffer = StringBuffer('?');
  for (var i = 0; i < pairs.length; i += 2) {
    if (i > 0) {
      buffer.write('&');
    }
    writePercentEncodedQuery(buffer, pairs[i]);
    buffer.write('=');
    writePercentEncodedQuery(buffer, pairs[i + 1]);
  }
  return buffer.toString();
}

void writePercentEncodedQuery(StringBuffer buffer, String value) {
  final len = value.length;
  final table = _unreservedTable;
  var allUnreserved = true;
  for (var i = 0; i < len; i++) {
    final code = value.codeUnitAt(i);
    if (code >= 128 || table[code] == 0) {
      allUnreserved = false;
      break;
    }
  }
  if (allUnreserved) {
    buffer.write(value);
    return;
  }
  for (var i = 0; i < len; i++) {
    final code = value.codeUnitAt(i);
    if (code < 128) {
      if (table[code] != 0) {
        buffer.writeCharCode(code);
      } else {
        buffer.writeCharCode(0x25);
        _writeHexByte(buffer, code);
      }
    } else {
      _writePercentEncodedBytes(buffer, utf8.encode(value.substring(i)));
      return;
    }
  }
}

int encodedQueryComponentLength(String value) {
  final len = value.length;
  final table = _unreservedTable;
  var total = 0;
  for (var i = 0; i < len; i++) {
    final code = value.codeUnitAt(i);
    if (code < 128) {
      total += table[code] != 0 ? 1 : 3;
    } else {
      return total + utf8.encode(value.substring(i)).length * 3;
    }
  }
  return total;
}

String buildRequestUrl(String baseUrl, String path, Map<String, String?>? query) {
  if (query == null || query.isEmpty) {
    return '$baseUrl$path';
  }
  final qs = encodeQueryString(query);
  return qs.isEmpty ? '$baseUrl$path' : '$baseUrl$path$qs';
}

void _writePercentEncodedBytes(StringBuffer buffer, List<int> bytes) {
  final table = _unreservedTable;
  final len = bytes.length;
  for (var i = 0; i < len; i++) {
    final byte = bytes[i];
    if (byte < 128 && table[byte] != 0) {
      buffer.writeCharCode(byte);
    } else {
      buffer.write('%');
      _writeHexByte(buffer, byte);
    }
  }
}

void _writeHexByte(StringBuffer buffer, int byte) {
  final hi = (byte >> 4) & 0xF;
  final lo = byte & 0xF;
  buffer.writeCharCode(hi < 10 ? 0x30 + hi : 0x37 + hi);
  buffer.writeCharCode(lo < 10 ? 0x30 + lo : 0x37 + lo);
}

Map<String, String> validateAndCopyHeaders(Map<String, String>? headers) {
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
    final lower = entry.key.toLowerCase();
    copy.removeWhere((key, _) => key.toLowerCase() == lower);
    copy[entry.key] = entry.value;
  }
  return Map<String, String>.unmodifiable(copy);
}

Map<String, String> mergeHttpHeaders(Map<String, String> base, Map<String, String>? extra) {
  if (extra == null || extra.isEmpty) {
    return base;
  }
  final validated = validateAndCopyHeaders(extra);
  if (base.isEmpty) {
    return validated;
  }
  final merged = <String, String>{...base};
  for (final entry in validated.entries) {
    final lower = entry.key.toLowerCase();
    merged.removeWhere((key, _) => key.toLowerCase() == lower);
    merged[entry.key] = entry.value;
  }
  return merged;
}

bool hasHttpHeader(Map<String, String> headers, String lowerName) {
  if (headers.containsKey(lowerName)) {
    return true;
  }
  for (final key in headers.keys) {
    if (key.toLowerCase() == lowerName) {
      return true;
    }
  }
  return false;
}

String? findHeaderValue(Map<String, String> headers, String lowerName) {
  final direct = headers[lowerName];
  if (direct != null) {
    return direct;
  }
  for (final entry in headers.entries) {
    if (entry.key.toLowerCase() == lowerName) {
      return entry.value;
    }
  }
  return null;
}
