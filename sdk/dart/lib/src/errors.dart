import 'dart:convert';

enum TerraScaleErrorKind {
  http,
  network,
  timeout,
  aborted,
  parse,
  invalid,
}

enum TerraScaleErrorCategory {
  validation,
  unauthorized,
  planLimitExceeded,
  forbidden,
  notFound,
  conflict,
  payloadTooLarge,
  rateLimited,
  serviceUnavailable,
  server,
  unexpected,
  network,
  timeout,
  aborted,
  parse,
  invalid,
}

const Set<String> nonRetryableErrorCodes = <String>{
  'feature_unavailable',
  'billing_not_configured',
  'provider_not_configured',
  'tiering_disabled',
  'query_timeout',
  'transaction_timeout',
};

const String requestIdHeader = 'x-request-id';
const String regionHeader = 'x-terrascale-region';
const String failoverHeader = 'x-terrascale-failover';

final class ErrorOperation {
  const ErrorOperation({
    required this.index,
    this.collection,
    this.id,
  });

  final int index;
  final String? collection;
  final String? id;
}

final class TerraScaleError implements Exception {
  TerraScaleError({
    required this.kind,
    required this.code,
    required this.message,
    this.status,
    this.requestId,
    this.retryAfterSeconds,
    bool? retryable,
    this.outcomeUnknown = false,
    this.region,
    List<String>? failover,
    this.operation,
    this.cause,
  })  : category = categorizeError(kind, status),
        _retryableOverride = retryable,
        failover = failover == null ? null : List<String>.unmodifiable(failover);

  final TerraScaleErrorKind kind;
  final TerraScaleErrorCategory category;
  final String code;
  final String message;
  final int? status;
  final String? requestId;
  final int? retryAfterSeconds;
  final bool? _retryableOverride;
  final bool outcomeUnknown;
  final String? region;
  final List<String>? failover;
  final ErrorOperation? operation;
  final Object? cause;

  bool get isRetryable {
    final override = _retryableOverride;
    if (override != null) {
      return override;
    }
    if (outcomeUnknown || nonRetryableErrorCodes.contains(code)) {
      return false;
    }
    return switch (category) {
      TerraScaleErrorCategory.rateLimited ||
      TerraScaleErrorCategory.serviceUnavailable ||
      TerraScaleErrorCategory.network ||
      TerraScaleErrorCategory.timeout =>
        true,
      TerraScaleErrorCategory.server => status == 502 || status == 504,
      TerraScaleErrorCategory.validation ||
      TerraScaleErrorCategory.unauthorized ||
      TerraScaleErrorCategory.planLimitExceeded ||
      TerraScaleErrorCategory.forbidden ||
      TerraScaleErrorCategory.notFound ||
      TerraScaleErrorCategory.conflict ||
      TerraScaleErrorCategory.payloadTooLarge ||
      TerraScaleErrorCategory.unexpected ||
      TerraScaleErrorCategory.aborted ||
      TerraScaleErrorCategory.parse ||
      TerraScaleErrorCategory.invalid =>
        false,
    };
  }

  bool get isNotFound => category == TerraScaleErrorCategory.notFound;
  bool get isUnauthorized => category == TerraScaleErrorCategory.unauthorized;
  bool get isForbidden => category == TerraScaleErrorCategory.forbidden;
  bool get isConflict => category == TerraScaleErrorCategory.conflict;
  bool get isPreconditionFailed => status == 412 || code == 'precondition_failed';
  bool get isValidation => category == TerraScaleErrorCategory.validation;
  bool get isRateLimited => category == TerraScaleErrorCategory.rateLimited;

  TerraScaleError withRetryInfo({
    required bool retryable,
    required bool outcomeUnknown,
  }) {
    return TerraScaleError(
      kind: kind,
      code: code,
      message: message,
      status: status,
      requestId: requestId,
      retryAfterSeconds: retryAfterSeconds,
      retryable: retryable,
      outcomeUnknown: outcomeUnknown,
      region: region,
      failover: failover,
      operation: operation,
      cause: cause,
    );
  }

  @override
  String toString() {
    final buffer = StringBuffer('TerraScaleError($code');
    if (status != null) {
      buffer.write(', status: $status');
    }
    if (requestId != null && requestId!.isNotEmpty) {
      buffer.write(', requestId: $requestId');
    }
    buffer.write('): $message');
    return buffer.toString();
  }
}

TerraScaleErrorCategory categorizeError(TerraScaleErrorKind kind, int? status) {
  return switch (kind) {
    TerraScaleErrorKind.network => TerraScaleErrorCategory.network,
    TerraScaleErrorKind.timeout => TerraScaleErrorCategory.timeout,
    TerraScaleErrorKind.aborted => TerraScaleErrorCategory.aborted,
    TerraScaleErrorKind.parse => TerraScaleErrorCategory.parse,
    TerraScaleErrorKind.invalid => TerraScaleErrorCategory.invalid,
    TerraScaleErrorKind.http => categorizeHttpStatus(status ?? 0),
  };
}

TerraScaleErrorCategory categorizeHttpStatus(int status) {
  return switch (status) {
    400 || 416 || 422 => TerraScaleErrorCategory.validation,
    401 => TerraScaleErrorCategory.unauthorized,
    402 => TerraScaleErrorCategory.planLimitExceeded,
    403 => TerraScaleErrorCategory.forbidden,
    404 => TerraScaleErrorCategory.notFound,
    409 || 412 => TerraScaleErrorCategory.conflict,
    413 => TerraScaleErrorCategory.payloadTooLarge,
    429 => TerraScaleErrorCategory.rateLimited,
    503 => TerraScaleErrorCategory.serviceUnavailable,
    _ => status >= 500
        ? TerraScaleErrorCategory.server
        : TerraScaleErrorCategory.unexpected,
  };
}

String fallbackHttpCode(int status) {
  return switch (status) {
    400 => 'bad_request',
    401 => 'unauthorized',
    402 => 'plan_limit_exceeded',
    403 => 'forbidden',
    404 => 'not_found',
    409 => 'conflict',
    412 => 'precondition_failed',
    413 => 'payload_too_large',
    416 => 'invalid_range',
    429 => 'rate_limited',
    503 => 'service_unavailable',
    _ => status >= 500 ? 'server_error' : 'http_error',
  };
}

TerraScaleError parseHttpError({
  required int status,
  required String? reasonPhrase,
  required Map<String, String> headers,
  required String bodyText,
}) {
  final normalizedHeaders = <String, String>{};
  for (final entry in headers.entries) {
    normalizedHeaders[entry.key.toLowerCase()] = entry.value;
  }
  final parsed = _tryDecodeJson(bodyText);
  final outer = parsed is Map<String, Object?> ? parsed : null;
  final nested = outer?['error'];
  final body = nested is Map<String, Object?> ? nested : outer;
  final code = _pickString(body, const ['code', 'error']) ?? fallbackHttpCode(status);
  final message = _pickString(body, const ['message', 'error_description', 'detail', 'title']) ??
      (body == null ? _plainMessage(status, reasonPhrase, normalizedHeaders['content-type'], bodyText) : null) ??
      _statusMessage(status, reasonPhrase);
  final headerRequestId = normalizedHeaders[requestIdHeader]?.trim();
  final requestId = _pickString(body, const ['requestId']) ??
      (headerRequestId != null && headerRequestId.isNotEmpty ? headerRequestId : null);
  final rawRegion = normalizedHeaders[regionHeader]?.trim();
  final region = rawRegion != null && rawRegion.isNotEmpty ? rawRegion : null;
  final failover = _parseFailoverRegions(normalizedHeaders[failoverHeader]);
  return TerraScaleError(
    kind: TerraScaleErrorKind.http,
    code: code,
    message: message,
    status: status,
    requestId: requestId,
    retryAfterSeconds: _parseRetryAfter(normalizedHeaders['retry-after']),
    region: region,
    failover: failover,
    operation: _pickOperation(body) ?? _pickOperation(outer),
    cause: parsed,
  );
}

ErrorOperation? _pickOperation(Map<String, Object?>? body) {
  final raw = body?['operation'];
  if (raw is! Map<String, Object?>) {
    return null;
  }
  final index = raw['index'];
  final collection = raw['collection'];
  final id = raw['id'];
  if (index is! int) {
    return null;
  }
  return ErrorOperation(index: index, collection: collection is String ? collection : null, id: id is String ? id : null);
}

Object? _tryDecodeJson(String text) {
  if (text.trim().isEmpty) {
    return null;
  }
  try {
    return jsonDecode(text);
  } on FormatException {
    return null;
  }
}

String? _pickString(Map<String, Object?>? map, List<String> keys) {
  if (map == null) {
    return null;
  }
  for (final key in keys) {
    final value = map[key];
    if (value is String && value.isNotEmpty) {
      return value;
    }
  }
  return null;
}

String _statusMessage(int status, String? reasonPhrase) {
  if (reasonPhrase != null && reasonPhrase.trim().isNotEmpty) {
    return reasonPhrase.trim();
  }
  return 'Request failed with status $status.';
}

final RegExp _htmlTitlePattern = RegExp(r'<title[^>]*>([^<]*)</title>', caseSensitive: false);
final RegExp _whitespacePattern = RegExp(r'\s+');
final RegExp _controlCharsPattern = RegExp(r'[\x00-\x08\x0B\x0C\x0E-\x1F\x7F]');
final RegExp _digitsOnlyPattern = RegExp(r'^[0-9]+$');

String? _plainMessage(int status, String? reasonPhrase, String? contentType, String text) {
  final trimmed = text.trim();
  if (trimmed.isEmpty) {
    return null;
  }
  final lowerType = (contentType ?? '').toLowerCase();
  if (lowerType.contains('html') || lowerType.contains('xml') || trimmed.startsWith('<')) {
    final match = _htmlTitlePattern.firstMatch(trimmed);
    final rawTitle = match?.group(1)?.replaceAll(_whitespacePattern, ' ').trim() ?? '';
    final summary = rawTitle.isNotEmpty ? rawTitle : _statusMessage(status, reasonPhrase);
    final bounded = summary.length > 200 ? summary.substring(0, 200) : summary;
    return 'Upstream returned an HTML error page (HTTP $status): $bounded';
  }
  final cleaned = trimmed.replaceAll(_controlCharsPattern, '');
  return cleaned.length > 500 ? cleaned.substring(0, 500) : cleaned;
}

List<String>? _parseFailoverRegions(String? header) {
  if (header == null || header.trim().isEmpty) {
    return null;
  }
  final regions = header
      .split(',')
      .map((part) => part.trim())
      .where((part) => part.isNotEmpty)
      .toList(growable: false);
  return regions.isEmpty ? null : regions;
}

int? _parseRetryAfter(String? raw) {
  if (raw == null) {
    return null;
  }
  final trimmed = raw.trim();
  if (trimmed.isEmpty) {
    return null;
  }
  if (_digitsOnlyPattern.hasMatch(trimmed)) {
    return int.tryParse(trimmed);
  }
  final parsedDate = _parseHttpDate(trimmed);
  if (parsedDate == null) {
    return null;
  }
  final diffMs = parsedDate.difference(DateTime.now().toUtc()).inMilliseconds;
  if (diffMs <= 0) {
    return 0;
  }
  return (diffMs + 999) ~/ 1000;
}

const Map<String, int> _httpMonths = <String, int>{
  'jan': 1,
  'feb': 2,
  'mar': 3,
  'apr': 4,
  'may': 5,
  'jun': 6,
  'jul': 7,
  'aug': 8,
  'sep': 9,
  'oct': 10,
  'nov': 11,
  'dec': 12,
};

final RegExp _imfFixDatePattern = RegExp(
  r'^[A-Za-z]{3},\s+(\d{2})\s+([A-Za-z]{3})\s+(\d{4})\s+(\d{2}):(\d{2}):(\d{2})\s+GMT$',
);

DateTime? _parseHttpDate(String value) {
  final match = _imfFixDatePattern.firstMatch(value);
  if (match == null) {
    return null;
  }
  final day = int.tryParse(match.group(1)!);
  final month = _httpMonths[match.group(2)!.toLowerCase()];
  final year = int.tryParse(match.group(3)!);
  final hour = int.tryParse(match.group(4)!);
  final minute = int.tryParse(match.group(5)!);
  final second = int.tryParse(match.group(6)!);
  if (day == null || month == null || year == null || hour == null || minute == null || second == null) {
    return null;
  }
  return DateTime.utc(year, month, day, hour, minute, second);
}
