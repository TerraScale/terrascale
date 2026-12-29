import 'dart:convert';

import 'errors.dart';
import 'models.dart';
import 'path.dart';
import 'queue_consume.dart';
import 'queue_models.dart';
import 'transport.dart';

export 'queue_models.dart'
    show
        QueueAckBatchResponse,
        QueueBatchMessage,
        QueueBrowseOptions,
        QueueConfiguration,
        QueueDecoder,
        QueueDeleteOptions,
        QueueDeletedResponse,
        QueueEncoder,
        QueueExtendOptions,
        QueueLeaseRef,
        QueueListOptions,
        QueueListResponse,
        QueueMessageInfo,
        QueueMessageState,
        QueueMessagesResponse,
        QueueMutation,
        QueuePurgeResponse,
        QueuePurgeState,
        QueueReceiveOptions,
        QueueReplayRequest,
        QueueReplayResponse,
        QueueRetryOptions,
        QueueSendOptions,
        QueueSent,
        QueueStats,
        defaultQueueVisibilitySeconds,
        defaultQueueWaitMs,
        maxQueueAttempts,
        maxQueueBatch,
        maxQueueBodyBytes,
        maxQueueDelayMs,
        maxQueueErrorLength,
        maxQueueReceive,
        maxQueueReplayIds,
        maxQueueResourceNameLength,
        maxQueueVisibilitySeconds,
        maxQueueWaitMs,
        queueCodeLeaseLost;

const int _receiveTimeoutMarginMs = 10000;

final class QueueMessage<T> {
  const QueueMessage({
    required QueueHandle<T> queue,
    required this.id,
    required this.lease,
    required this.body,
    this.group,
    required this.attempt,
    required this.enqueuedAt,
    required this.expiresAt,
  }) : _queue = queue;

  final QueueHandle<T> _queue;
  final String id;
  final String lease;
  final T body;
  final String? group;
  final int attempt;
  final String enqueuedAt;
  final String expiresAt;

  QueueLeaseRef get ref => QueueLeaseRef(id: id, lease: lease);

  Future<QueueMutation> ack({RequestOptions? options}) {
    return _queue.ack(id, lease, options: options);
  }

  Future<QueueMutation> retry({QueueRetryOptions? options}) {
    return _queue.retry(id, lease, options: options);
  }

  Future<QueueMutation> extend({QueueExtendOptions? options}) {
    return _queue.extend(id, lease, options: options);
  }
}

final class QueueHandle<T> {
  QueueHandle({
    required TerraScaleTransport transport,
    required this.projectId,
    required this.database,
    required this.name,
    required QueueDecoder<T> fromJson,
    required QueueEncoder<T> toJson,
  })  : _transport = transport,
        _fromJson = fromJson,
        _toJson = toJson,
        _basePath = _buildQueueBasePath(projectId, database, name) {
    _sendPath = '$_basePath/send';
    _batchPath = '$_basePath/batch';
    _receivePath = '$_basePath/receive';
    _ackPath = '$_basePath/ack';
    _ackBatchPath = '$_basePath/ack/batch';
    _retryPath = '$_basePath/retry';
    _extendPath = '$_basePath/extend';
    _messagesPath = '$_basePath/messages';
    _replayPath = '$_basePath/replay';
    _purgePath = '$_basePath/purge';
    final origin = _transport.baseUrl;
    _baseUri = Uri.parse('$origin$_basePath');
    _sendUri = Uri.parse('$origin$_sendPath');
    _batchUri = Uri.parse('$origin$_batchPath');
    _receiveUri = Uri.parse('$origin$_receivePath');
    _ackUri = Uri.parse('$origin$_ackPath');
    _ackBatchUri = Uri.parse('$origin$_ackBatchPath');
    _retryUri = Uri.parse('$origin$_retryPath');
    _extendUri = Uri.parse('$origin$_extendPath');
    _replayUri = Uri.parse('$origin$_replayPath');
    _purgeUri = Uri.parse('$origin$_purgePath');
  }

  final TerraScaleTransport _transport;
  final String? projectId;
  final String database;
  final String name;
  final QueueDecoder<T> _fromJson;
  final QueueEncoder<T> _toJson;
  final String _basePath;
  late final String _sendPath;
  late final String _batchPath;
  late final String _receivePath;
  late final String _ackPath;
  late final String _ackBatchPath;
  late final String _retryPath;
  late final String _extendPath;
  late final String _messagesPath;
  late final String _replayPath;
  late final String _purgePath;
  late final Uri _baseUri;
  late final Uri _sendUri;
  late final Uri _batchUri;
  late final Uri _receiveUri;
  late final Uri _ackUri;
  late final Uri _ackBatchUri;
  late final Uri _retryUri;
  late final Uri _extendUri;
  late final Uri _replayUri;
  late final Uri _purgeUri;

  Future<QueueStats> get({RequestOptions? options}) async {
    final json = await _transport.requestJsonObject(
      method: 'GET',
      path: _basePath,
      prebuiltUri: _baseUri,
      options: options,
    );
    return QueueStats.fromJson(json);
  }

  Future<QueueSent> send(T body, {QueueSendOptions? options}) async {
    final buffer = StringBuffer();
    _writeSendPayload(
      buffer,
      _toJson(body),
      delayMs: options?.delayMs,
      deliverAt: options?.deliverAt,
      deduplicationId: options?.deduplicationId,
      group: options?.group,
    );
    final json = await _transport.requestJsonObject(
      method: 'POST',
      path: _sendPath,
      prebuiltUri: _sendUri,
      encodedJsonBody: buffer.toString(),
      idempotent: options?.deduplicationId != null,
      options: options?.request,
    );
    return QueueSent.fromJson(json);
  }

  Future<List<QueueSent>> sendBatch(
    List<QueueBatchMessage<T>> messages, {
    RequestOptions? options,
  }) async {
    if (messages.isEmpty || messages.length > maxQueueBatch) {
      throw queueInvalid('A queue batch holds 1 to $maxQueueBatch messages.');
    }
    final buffer = StringBuffer('{"messages":[');
    var idempotent = true;
    for (var i = 0; i < messages.length; i++) {
      if (i > 0) {
        buffer.write(',');
      }
      final message = messages[i];
      if (message.deduplicationId == null) {
        idempotent = false;
      }
      _writeSendPayload(
        buffer,
        _toJson(message.body),
        delayMs: message.delayMs,
        deliverAt: message.deliverAt,
        deduplicationId: message.deduplicationId,
        group: message.group,
      );
    }
    buffer.write(']}');
    final json = await _transport.requestJsonObject(
      method: 'POST',
      path: _batchPath,
      prebuiltUri: _batchUri,
      encodedJsonBody: buffer.toString(),
      idempotent: idempotent,
      options: options,
    );
    final raw = json['messages'];
    if (raw is! List<Object?>) {
      throw queueParseError('Expected messages array in sendBatch response.', json);
    }
    return List<QueueSent>.generate(
      raw.length,
      (i) => QueueSent.fromJson(requireQueueMap(raw[i], 'sendBatch.messages[]')),
      growable: false,
    );
  }

  Future<List<QueueMessage<T>>> receive({QueueReceiveOptions? options}) async {
    final limit = options?.limit;
    final waitMs = options?.waitMs;
    final visibilitySeconds = options?.visibilitySeconds;
    requireQueueIntInRange('limit', limit, 1, maxQueueReceive);
    requireQueueIntInRange('waitMs', waitMs, 0, maxQueueWaitMs);
    requireQueueIntInRange(
      'visibilitySeconds',
      visibilitySeconds,
      1,
      maxQueueVisibilitySeconds,
    );
    final encodedBody = _encodeReceiveBody(limit, waitMs, visibilitySeconds);
    final reqOpts = options?.request;
    final effectiveRequest = waitMs != null && waitMs > 0 && reqOpts?.timeout == null
        ? RequestOptions(
            timeout: Duration(milliseconds: waitMs + _receiveTimeoutMarginMs),
            maxAttempts: reqOpts?.maxAttempts,
            headers: reqOpts?.headers,
          )
        : reqOpts;
    final json = await _transport.requestJsonObject(
      method: 'POST',
      path: _receivePath,
      prebuiltUri: _receiveUri,
      encodedJsonBody: encodedBody,
      options: effectiveRequest,
    );
    final raw = json['messages'];
    if (raw is! List<Object?>) {
      throw queueParseError('Expected messages array in receive response.', json);
    }
    if (raw.isEmpty) {
      return const [];
    }
    return List<QueueMessage<T>>.generate(
      raw.length,
      (i) => _decodeDelivery(requireQueueMap(raw[i], 'receive.messages[]')),
      growable: false,
    );
  }

  Future<QueueMutation> ackRef(
    QueueLeaseRef message, {
    RequestOptions? options,
  }) {
    return ack(message.id, message.lease, options: options);
  }

  Future<QueueMutation> ack(
    String id,
    String lease, {
    RequestOptions? options,
  }) async {
    _requireLease(id, lease);
    final json = await _transport.requestJsonObject(
      method: 'POST',
      path: _ackPath,
      prebuiltUri: _ackUri,
      encodedJsonBody: '{"id":${jsonEncode(id)},"lease":${jsonEncode(lease)}}',
      options: options,
    );
    return QueueMutation.fromJson(json);
  }

  Future<QueueAckBatchResponse> ackBatch(
    List<QueueLeaseRef> messages, {
    RequestOptions? options,
  }) async {
    if (messages.isEmpty || messages.length > maxQueueBatch) {
      throw queueInvalid('ackBatch holds 1 to $maxQueueBatch messages.');
    }
    final buffer = StringBuffer('{"messages":[');
    for (var i = 0; i < messages.length; i++) {
      if (i > 0) {
        buffer.write(',');
      }
      final msg = messages[i];
      _requireLease(msg.id, msg.lease);
      buffer
        ..write('{"id":')
        ..write(jsonEncode(msg.id))
        ..write(',"lease":')
        ..write(jsonEncode(msg.lease))
        ..write('}');
    }
    buffer.write(']}');
    final json = await _transport.requestJsonObject(
      method: 'POST',
      path: _ackBatchPath,
      prebuiltUri: _ackBatchUri,
      encodedJsonBody: buffer.toString(),
      options: options,
    );
    return QueueAckBatchResponse.fromJson(json);
  }

  Future<QueueMutation> retryRef(
    QueueLeaseRef message, {
    QueueRetryOptions? options,
  }) {
    return retry(message.id, message.lease, options: options);
  }

  Future<QueueMutation> retry(
    String id,
    String lease, {
    QueueRetryOptions? options,
  }) async {
    _requireLease(id, lease);
    final delayMs = options?.delayMs;
    if (delayMs != null && delayMs < 0) {
      throw queueInvalid('delayMs must be a non-negative integer.');
    }
    final error = options?.error;
    if (error != null && error.length > maxQueueErrorLength) {
      throw queueInvalid('error must be at most $maxQueueErrorLength characters.');
    }
    final buffer = StringBuffer()
      ..write('{"id":')
      ..write(jsonEncode(id))
      ..write(',"lease":')
      ..write(jsonEncode(lease));
    if (delayMs != null) {
      buffer
        ..write(',"delayMs":')
        ..write(delayMs);
    }
    if (error != null) {
      buffer
        ..write(',"error":')
        ..write(jsonEncode(error));
    }
    buffer.write('}');
    final json = await _transport.requestJsonObject(
      method: 'POST',
      path: _retryPath,
      prebuiltUri: _retryUri,
      encodedJsonBody: buffer.toString(),
      options: options?.request,
    );
    return QueueMutation.fromJson(json);
  }

  Future<QueueMutation> extendRef(
    QueueLeaseRef message, {
    QueueExtendOptions? options,
  }) {
    return extend(message.id, message.lease, options: options);
  }

  Future<QueueMutation> extend(
    String id,
    String lease, {
    QueueExtendOptions? options,
  }) async {
    _requireLease(id, lease);
    final seconds = options?.visibilitySeconds;
    requireQueueIntInRange('visibilitySeconds', seconds, 1, maxQueueVisibilitySeconds);
    final buffer = StringBuffer()
      ..write('{"id":')
      ..write(jsonEncode(id))
      ..write(',"lease":')
      ..write(jsonEncode(lease));
    if (seconds != null) {
      buffer
        ..write(',"visibilitySeconds":')
        ..write(seconds);
    }
    buffer.write('}');
    final json = await _transport.requestJsonObject(
      method: 'POST',
      path: _extendPath,
      prebuiltUri: _extendUri,
      encodedJsonBody: buffer.toString(),
      options: options?.request,
    );
    return QueueMutation.fromJson(json);
  }

  Future<QueueStats> configure(
    QueueConfiguration configuration, {
    RequestOptions? options,
  }) async {
    requireQueueIntInRange('maxAttempts', configuration.maxAttempts, 1, maxQueueAttempts);
    requireQueueIntInRange(
      'visibilitySeconds',
      configuration.visibilitySeconds,
      1,
      maxQueueVisibilitySeconds,
    );
    final json = await _transport.requestJsonObject(
      method: 'PATCH',
      path: _basePath,
      jsonBody: <String, Object?>{
        if (configuration.maxAttempts != null) 'maxAttempts': configuration.maxAttempts,
        if (configuration.visibilitySeconds != null)
          'visibilitySeconds': configuration.visibilitySeconds,
      },
      idempotent: true,
      options: options,
    );
    return QueueStats.fromJson(json);
  }

  Future<QueueDeletedResponse> delete({QueueDeleteOptions? options}) async {
    final query = options?.force == true ? const <String, String?>{'force': 'true'} : null;
    final json = await _transport.requestJsonObject(
      method: 'DELETE',
      path: _basePath,
      query: query,
      idempotent: true,
      options: options?.request,
    );
    return QueueDeletedResponse.fromJson(json);
  }

  Future<QueueMessagesResponse<T>> listMessages({
    QueueBrowseOptions? options,
  }) async {
    final state = options?.state ?? QueueMessageState.ready;
    final limit = options?.limit;
    requireQueueIntInRange('limit', limit, 1, maxQueueReceive);
    final query = <String, String?>{
      'state': state.wireValue,
      if (limit != null) 'limit': limit.toString(),
      if (options?.cursor != null && options!.cursor!.isNotEmpty) 'cursor': options.cursor,
    };
    final json = await _transport.requestJsonObject(
      method: 'GET',
      path: _messagesPath,
      query: query,
      options: options?.request,
    );
    final raw = json['messages'];
    if (raw is! List<Object?>) {
      throw queueParseError('Expected messages array in listMessages response.', json);
    }
    final items = <QueueMessageInfo<T>>[
      for (final item in raw)
        QueueMessageInfo<T>.fromJson(requireQueueMap(item, 'listMessages.messages[]'), _fromJson),
    ];
    return QueueMessagesResponse<T>(
      messages: items,
      nextCursor: optionalQueueString(json, 'nextCursor'),
    );
  }

  Future<QueueMessageInfo<T>> getMessage(
    String id, {
    RequestOptions? options,
  }) async {
    if (id.isEmpty) {
      throw queueInvalid('Message id must not be empty.');
    }
    final json = await _transport.requestJsonObject(
      method: 'GET',
      path: appendPathSegment(_messagesPath, id),
      options: options,
    );
    return QueueMessageInfo<T>.fromJson(json, _fromJson);
  }

  Future<QueueReplayResponse> replay(
    QueueReplayRequest request, {
    RequestOptions? options,
  }) async {
    final JsonMap body;
    if (request.id != null) {
      if (request.id!.isEmpty) {
        throw queueInvalid('Message id must not be empty.');
      }
      body = <String, Object?>{'id': request.id};
    } else if (request.ids != null) {
      if (request.ids!.isEmpty || request.ids!.length > maxQueueReplayIds) {
        throw queueInvalid('ids must contain 1 to $maxQueueReplayIds message IDs.');
      }
      body = <String, Object?>{'ids': request.ids};
    } else if (request.all) {
      body = const <String, Object?>{'all': true};
    } else {
      throw queueInvalid('Supply exactly one of id, ids or all: true.');
    }
    final json = await _transport.requestJsonObject(
      method: 'POST',
      path: _replayPath,
      prebuiltUri: _replayUri,
      jsonBody: body,
      options: options,
    );
    return QueueReplayResponse.fromJson(json);
  }

  Future<QueuePurgeResponse> purge(
    QueuePurgeState state, {
    RequestOptions? options,
  }) async {
    final json = await _transport.requestJsonObject(
      method: 'POST',
      path: _purgePath,
      prebuiltUri: _purgeUri,
      encodedJsonBody: '{"state":"${state.wireValue}"}',
      options: options,
    );
    return QueuePurgeResponse.fromJson(json);
  }

  Future<QueueConsumeSummary> consume(
    QueueHandler<T> handler, {
    QueueConsumeOptions options = const QueueConsumeOptions(),
  }) {
    return consumeQueue<T>(this, handler, options);
  }

  QueueMessage<T> _decodeDelivery(JsonMap json) {
    return QueueMessage<T>(
      queue: this,
      id: requireQueueString(json, 'id'),
      lease: requireQueueString(json, 'lease'),
      body: _fromJson(json['body']),
      group: optionalQueueString(json, 'group'),
      attempt: requireQueueInt(json, 'attempt'),
      enqueuedAt: requireQueueString(json, 'enqueuedAt'),
      expiresAt: requireQueueString(json, 'expiresAt'),
    );
  }
}

Future<QueueListResponse> listQueuesRequest({
  required TerraScaleTransport transport,
  required String? projectId,
  required String database,
  QueueListOptions? options,
}) async {
  requireQueueIntInRange('limit', options?.limit, 1, maxQueueReceive);
  final query = <String, String?>{
    if (options?.limit != null) 'limit': options!.limit!.toString(),
    if (options?.cursor != null && options!.cursor!.isNotEmpty) 'cursor': options.cursor,
  };
  final path = buildScopedPath(projectId, <String>['databases', database, 'queues']);
  final json = await transport.requestJsonObject(
    method: 'GET',
    path: path,
    query: query.isEmpty ? null : query,
    options: options?.request,
  );
  return QueueListResponse.fromJson(json);
}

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

String _buildQueueBasePath(String? projectId, String database, String name) {
  validateQueueName(name);
  return buildScopedPath(projectId, <String>['databases', database, 'queues', name]);
}

String _encodeReceiveBody(int? limit, int? waitMs, int? visibilitySeconds) {
  if (limit == null && waitMs == null && visibilitySeconds == null) {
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
  }
  buffer.write('}');
  return buffer.toString();
}

void _writeSendPayload(
  StringBuffer buffer,
  Object? body, {
  int? delayMs,
  Object? deliverAt,
  String? deduplicationId,
  String? group,
}) {
  final String encoded;
  try {
    encoded = jsonEncode(body);
  } catch (cause) {
    throw queueInvalid('Queue message body must be JSON-serializable.', code: 'invalid_document', cause: cause);
  }
  final size = _utf8Length(encoded);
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
    } else if (code >= 0xD800 && code <= 0xDBFF && i + 1 < length) {
      bytes += 4;
      i++;
    } else {
      bytes += 3;
    }
  }
  return bytes;
}

void _requireLease(String id, String lease) {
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
