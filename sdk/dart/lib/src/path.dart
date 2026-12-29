import 'dart:convert';

import 'errors.dart';

final RegExp _headerNamePattern = RegExp(r"^[!#$%&'*+\-.^_`|~0-9A-Za-z]+$");

bool isValidHeaderName(String name) => _headerNamePattern.hasMatch(name);

bool isValidHeaderValue(String value) {
  for (var i = 0; i < value.length; i++) {
    final code = value.codeUnitAt(i);
    final allowed = code == 0x09 || (code >= 0x20 && code <= 0x7E) || (code >= 0x80 && code <= 0xFF);
    if (!allowed) {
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
  if (segment.isEmpty) {
    return 'empty path segments are not allowed.';
  }
  if (segment == '.' || segment == '..') {
    return "'.' and '..' path segments are not allowed.";
  }
  if (segment.contains(r'\')) {
    return 'backslashes are not allowed.';
  }
  for (var i = 0; i < segment.length; i++) {
    final code = segment.codeUnitAt(i);
    if (code <= 0x1F || code == 0x7F) {
      return 'control characters are not allowed.';
    }
    if (code >= 0xD800 && code <= 0xDFFF) {
      final hasTrail = code <= 0xDBFF && i + 1 < segment.length;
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
  final problem = pathSegmentProblem(segment);
  if (problem != null) {
    throw TerraScaleError(
      kind: TerraScaleErrorKind.invalid,
      code: 'validation_error',
      message: 'Invalid path segment ${jsonEncode(segment)}: $problem',
    );
  }
  return _percentEncodeBytes(utf8.encode(segment));
}

String buildScopedPath(String? projectId, List<String> segments) {
  final allSegments = <String>[
    if (projectId != null && projectId.isNotEmpty) ...<String>['projects', projectId],
    ...segments,
  ];
  final encoded = allSegments.map(encodePathSegment).join('/');
  return '/$encoded';
}

String appendPathSegment(String basePath, String segment) {
  return '$basePath/${encodePathSegment(segment)}';
}

String encodeQueryString(Map<String, String?>? params) {
  if (params == null || params.isEmpty) {
    return '';
  }
  final buffer = StringBuffer();
  for (final entry in params.entries) {
    final value = entry.value;
    if (value == null) {
      continue;
    }
    buffer.write(buffer.isEmpty ? '?' : '&');
    buffer.write(_percentEncodeQuery(entry.key));
    buffer.write('=');
    buffer.write(_percentEncodeQuery(value));
  }
  return buffer.toString();
}

String buildRequestUrl(String baseUrl, String path, Map<String, String?>? query) {
  return '$baseUrl$path${encodeQueryString(query)}';
}

String _percentEncodeBytes(List<int> bytes) {
  final buffer = StringBuffer();
  for (final byte in bytes) {
    if (_isUnreservedByte(byte)) {
      buffer.writeCharCode(byte);
    } else {
      buffer.write('%');
      buffer.write(_hexByte(byte));
    }
  }
  return buffer.toString();
}

String _percentEncodeQuery(String value) {
  final bytes = utf8.encode(value);
  final buffer = StringBuffer();
  for (final byte in bytes) {
    if (_isUnreservedByte(byte)) {
      buffer.writeCharCode(byte);
    } else {
      buffer.write('%');
      buffer.write(_hexByte(byte));
    }
  }
  return buffer.toString();
}

bool _isUnreservedByte(int byte) {
  return (byte >= 0x41 && byte <= 0x5A) ||
      (byte >= 0x61 && byte <= 0x7A) ||
      (byte >= 0x30 && byte <= 0x39) ||
      byte == 0x2D ||
      byte == 0x2E ||
      byte == 0x5F ||
      byte == 0x7E;
}

const String _hexDigits = '0123456789ABCDEF';

String _hexByte(int byte) {
  return '${_hexDigits[(byte >> 4) & 0xF]}${_hexDigits[byte & 0xF]}';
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
    copy.removeWhere((key, _) => key.toLowerCase() == entry.key.toLowerCase());
    copy[entry.key] = entry.value;
  }
  return Map<String, String>.unmodifiable(copy);
}

Map<String, String> mergeHttpHeaders(Map<String, String> base, Map<String, String>? extra) {
  final merged = <String, String>{...base};
  if (extra == null || extra.isEmpty) {
    return merged;
  }
  final validated = validateAndCopyHeaders(extra);
  for (final entry in validated.entries) {
    merged.removeWhere((key, _) => key.toLowerCase() == entry.key.toLowerCase());
    merged[entry.key] = entry.value;
  }
  return merged;
}

bool hasHttpHeader(Map<String, String> headers, String lowerName) {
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
