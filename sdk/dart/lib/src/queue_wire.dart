import 'dart:convert';

import 'errors.dart';
import 'queue_models.dart';

void validateQueueName(String name) {
  if (name.isEmpty || name.length > maxQueueResourceNameLength) {
    throw queueInvalid(
      'Queue names must be 1 to $maxQueueResourceNameLength characters.',
      code: 'invalid_name',
    );
  }
  for (var i = 0; i < name.length; i++) {
    final code = name.codeUnitAt(i);
    final valid = (code >= 0x41 && code <= 0x5A) ||
        (code >= 0x61 && code <= 0x7A) ||
        (code >= 0x30 && code <= 0x39) ||
        code == 0x5F ||
        code == 0x3A ||
        code == 0x2D;
    if (!valid) {
      throw queueInvalid(
        "Invalid queue name '$name': use 1 to $maxQueueResourceNameLength letters, digits, '_', ':' or '-'.",
        code: 'invalid_name',
      );
    }
  }
}

String encodeQueueReceiveBody(
  int? limit,
  int? waitMs,
  int? visibilitySeconds, [
  List<QueueLeaseRef> acks = const <QueueLeaseRef>[],
]) {
  if (limit == null && waitMs == null && visibilitySeconds == null && acks.isEmpty) {
    return '{}';
  }
  final buffer = StringBuffer('{');
  var first = true;
  if (limit != null) {
    buffer
      ..write('"limit":')
      ..write(limit);
    first = false;
  }
  if (waitMs != null) {
    if (!first) {
      buffer.write(',');
    }
    buffer
      ..write('"waitMs":')
      ..write(waitMs);
    first = false;
  }
  if (visibilitySeconds != null) {
    if (!first) {
      buffer.write(',');
    }
    buffer
      ..write('"visibilitySeconds":')
      ..write(visibilitySeconds);
    first = false;
  }
  if (acks.isNotEmpty) {
    if (!first) {
      buffer.write(',');
    }
    buffer.write('"ack":');
    writeQueueLeases(buffer, acks);
  }
  buffer.write('}');
  return buffer.toString();
}

String jsonString(String text) {
  for (var i = 0; i < text.length; i++) {
    final code = text.codeUnitAt(i);
    if (code < 0x20 || code > 0x7E || code == 0x22 || code == 0x5C) {
      return jsonEncode(text);
    }
  }
  return '"$text"';
}

void writeQueueLeases(StringBuffer buffer, List<QueueLeaseRef> messages) {
  buffer.write('[');
  for (var i = 0; i < messages.length; i++) {
    if (i > 0) {
      buffer.write(',');
    }
    final message = messages[i];
    requireQueueLease(message.id, message.lease);
    buffer
      ..write('{"id":')
      ..write(jsonString(message.id))
      ..write(',"lease":')
      ..write(jsonString(message.lease))
      ..write('}');
  }
  buffer.write(']');
}

void writeQueueSendPayload(
  StringBuffer buffer,
  Object? body, {
  int? delayMs,
  Object? deliverAt,
  String? deduplicationId,
  String? group,
  String? tenant,
  bool replaceDuplicate = false,
  int? priority,
  int? expiresInMs,
}) {
  final String encoded;
  try {
    encoded = jsonEncode(body);
  } catch (cause) {
    throw queueInvalid('Queue message body must be JSON-serializable.', code: 'invalid_document', cause: cause);
  }
  final size = encoded.length * 3 <= maxQueueBodyBytes ? encoded.length : _utf8Length(encoded);
  if (size > maxQueueBodyBytes) {
    throw TerraScaleError(
      kind: TerraScaleErrorKind.invalid,
      code: 'payload_too_large',
      message: 'Queue message body is $size bytes; the limit is $maxQueueBodyBytes.',
    );
  }
  if (delayMs != null && (delayMs < 0 || delayMs > maxQueueDelayMs)) {
    throw queueInvalid('delayMs must be an integer from 0 to $maxQueueDelayMs.');
  }
  if (delayMs != null && deliverAt != null) {
    throw queueInvalid('Pass delayMs or deliverAt, not both.');
  }
  String? normalizedDeliverAt;
  if (deliverAt != null) {
    if (deliverAt is DateTime) {
      normalizedDeliverAt = deliverAt.toUtc().toIso8601String();
    } else if (deliverAt is String) {
      final parsed = DateTime.tryParse(deliverAt);
      if (parsed == null) {
        throw queueInvalid('deliverAt must be a valid ISO-8601 timestamp.');
      }
      normalizedDeliverAt = parsed.toUtc().toIso8601String();
    } else {
      throw queueInvalid('deliverAt must be a DateTime or ISO-8601 string.');
    }
  }
  if (deduplicationId != null && deduplicationId.isEmpty) {
    throw queueInvalid('deduplicationId must not be empty.');
  }
  if (group != null && group.isEmpty) {
    throw queueInvalid('group must not be empty.');
  }
  if (tenant != null && tenant.isEmpty) {
    throw queueInvalid('tenant must not be empty.');
  }
  requireQueueIntInRange('priority', priority, 0, maxQueuePriority);
  requireQueueIntInRange('expiresInMs', expiresInMs, 1000, maxQueueExpiryMs);
  if ((group != null || tenant != null) && priority != null && priority > 0) {
    throw queueInvalid('A message with a group or tenant cannot have a priority.');
  }
  if (replaceDuplicate && deduplicationId == null) {
    throw queueInvalid('replaceDuplicate needs a deduplicationId.');
  }
  buffer
    ..write('{"body":')
    ..write(encoded);
  if (delayMs != null) {
    buffer
      ..write(',"delayMs":')
      ..write(delayMs);
  }
  if (normalizedDeliverAt != null) {
    buffer
      ..write(',"deliverAt":')
      ..write(jsonEncode(normalizedDeliverAt));
  }
  if (deduplicationId != null) {
    buffer
      ..write(',"deduplicationId":')
      ..write(jsonEncode(deduplicationId));
  }
  if (group != null) {
    buffer
      ..write(',"group":')
      ..write(jsonEncode(group));
  }
  if (tenant != null) {
    buffer
      ..write(',"tenant":')
      ..write(jsonEncode(tenant));
  }
  if (replaceDuplicate) {
    buffer.write(',"onDuplicate":"replace"');
  }
  if (priority != null) {
    buffer
      ..write(',"priority":')
      ..write(priority);
  }
  if (expiresInMs != null) {
    buffer
      ..write(',"expiresInMs":')
      ..write(expiresInMs);
  }
  buffer.write('}');
}

int _utf8Length(String text) {
  var bytes = 0;
  final length = text.length;
  for (var i = 0; i < length; i++) {
    final code = text.codeUnitAt(i);
    if (code < 0x80) {
      bytes += 1;
    } else if (code < 0x800) {
      bytes += 2;
    } else if (code >= 0xD800 &&
        code <= 0xDBFF &&
        i + 1 < length &&
        text.codeUnitAt(i + 1) >= 0xDC00 &&
        text.codeUnitAt(i + 1) <= 0xDFFF) {
      bytes += 4;
      i++;
    } else {
      bytes += 3;
    }
  }
  return bytes;
}

void requireQueueLease(String id, String lease) {
  if (id.isEmpty || lease.isEmpty) {
    throw queueInvalid('A queue message id and lease are required.');
  }
}

void requireQueueIntInRange(String name, int? value, int min, int max) {
  if (value != null && (value < min || value > max)) {
    throw queueInvalid('$name must be an integer from $min to $max.');
  }
}

TerraScaleError queueInvalid(String message, {String code = 'validation_error', Object? cause}) {
  return TerraScaleError(
    kind: TerraScaleErrorKind.invalid,
    code: code,
    message: message,
    cause: cause,
  );
}

Map<String, Object?> queueTransactionPayload(
  Object? body,
  int? delayMs,
  String? deliverAt,
  String? deduplicationId,
  String? group,
  String? tenant,
  bool replaceDuplicate,
  int? priority,
  int? expiresInMs,
) => <String, Object?>{
      'body': body,
      if (delayMs != null) 'delayMs': delayMs,
      if (deliverAt != null) 'deliverAt': deliverAt,
      if (deduplicationId != null) 'deduplicationId': deduplicationId,
      if (group != null) 'group': group,
      if (tenant != null) 'tenant': tenant,
      if (replaceDuplicate) 'onDuplicate': 'replace',
      if (priority != null) 'priority': priority,
      if (expiresInMs != null) 'expiresInMs': expiresInMs,
    };
