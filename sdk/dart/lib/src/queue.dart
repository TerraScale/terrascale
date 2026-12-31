import 'dart:convert';

import 'models.dart';
import 'path.dart';
import 'queue_auto_batcher.dart';
import 'queue_consume.dart';
import 'queue_extra_models.dart';
import 'queue_models.dart';
import 'queue_wire.dart';
import 'transport.dart';

export 'queue_wire.dart' show queueInvalid, requireQueueIntInRange, validateQueueName;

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
        QueueImportResult,
        QueueListResponse,
        QueueMessageInfo,
        QueueMessageState,
        QueueMessagesResponse,
        QueueMutation,
        QueuePurgeResponse,
        QueuePurgeState,
        QueueRateLimit,
        QueueReceiveOptions,
        QueueReplayRequest,
        QueueReplayResponse,
        QueueRetryOptions,
        QueueSendOptions,
        QueueSent,
        QueueStats,
        QueueSubscription,
        defaultQueueVisibilitySeconds,
        defaultQueueWaitMs,
        maxQueueAttempts,
        maxQueueBatch,
        maxQueueBodyBytes,
        maxQueueDelayMs,
        maxQueueErrorLength,
        maxQueueExpiryMs,
        maxQueuePriority,
        maxQueueReceive,
        maxQueueReplayIds,
        maxQueueResourceNameLength,
        maxQueueVisibilitySeconds,
        maxQueueWaitMs,
        maxTopicBatch,
        queueCodeLeaseLost;

const int _receiveTimeoutMarginMs = 10000;

final class QueueMessage<T> {
  const QueueMessage({
    required QueueHandle<T> queue,
    required this.id,
    required this.lease,
    required this.body,
    this.group,
    this.tenant,
    required this.attempt,
    required this.enqueuedAt,
    required this.expiresAt,
  }) : _queue = queue;

  final QueueHandle<T> _queue;
  final String id;
  final String lease;
  final T body;
  final String? group;
  final String? tenant;
  final int attempt;
  final String enqueuedAt;
  final String expiresAt;

  QueueLeaseRef get ref => QueueLeaseRef(id: id, lease: lease);

  Future<QueueMutation> ack({RequestOptions? options, Future<void>? cancelSignal}) {
    return _queue.ack(id, lease, options: options, cancelSignal: cancelSignal);
  }

  Future<QueueMutation> retry({QueueRetryOptions? options}) {
    return _queue.retry(id, lease, options: options);
  }

  Future<QueueMutation> extend({QueueExtendOptions? options}) {
    return _queue.extend(id, lease, options: options);
  }
}

final class QueueExchange<T> {
  const QueueExchange({required this.messages, required this.acknowledged, required this.lost});

  final List<QueueMessage<T>> messages;
  final int acknowledged;
  final List<String> lost;
}

final class QueueHandle<T> {
  QueueHandle({
    required TerraScaleTransport transport,
    required this.projectId,
    required this.database,
    required this.name,
    required QueueDecoder<T> fromJson,
    required QueueEncoder<T> toJson,
    bool autoBatch = true,
  })  : _transport = transport,
        _fromJson = fromJson,
        _toJson = toJson,
        _useAutoBatch = transport.autoBatch && autoBatch,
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
    _metricsPath = '$_basePath/metrics';
    _errorsPath = '$_basePath/errors';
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
    _errorsUri = Uri.parse('$origin$_errorsPath');
  }

  final TerraScaleTransport _transport;
  final String? projectId;
  final String database;
  final String name;
  final QueueDecoder<T> _fromJson;
  final QueueEncoder<T> _toJson;
  final bool _useAutoBatch;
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
  late final String _metricsPath;
  late final String _errorsPath;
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
  late final Uri _errorsUri;

  Future<QueueStats> getWithDeadReasons({RequestOptions? options}) async {
    final json = await _transport.requestJsonObject(
      method: 'GET',
      path: _basePath,
      query: const <String, String?>{'deadReasons': 'true'},
      options: options,
    );
    return QueueStats.fromJson(json);
  }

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
    writeQueueSendPayload(
      buffer,
      _toJson(body),
      delayMs: options?.delayMs,
      deliverAt: options?.deliverAt,
      deduplicationId: options?.deduplicationId,
      group: options?.group,
      tenant: options?.tenant,
      replaceDuplicate: options?.replaceDuplicate ?? false,
      priority: options?.priority,
      expiresInMs: options?.expiresInMs,
    );
    final payloadBytes = utf8.encode(buffer.toString());
    final idempotent = options?.deduplicationId != null && !options!.replaceDuplicate;
    final reqOpts = options?.request;
    if (_useAutoBatch && !_hasCustomRequestOptions(reqOpts) && payloadBytes.length <= maxAutoBatchBytes) {
      final credential = await _transport.resolveBatchCredential();
      return _transport.queueBatchers.enqueueSend(
        transport: _transport,
        queuePath: _basePath,
        sendUri: _sendUri,
        batchUri: _batchUri,
        payloadBytes: payloadBytes,
        idempotent: idempotent,
        credential: credential,
        cancelSignal: options?.cancelSignal,
      );
    }
    final json = await _transport.requestJsonObjectBytes(
      method: 'POST',
      path: _sendPath,
      prebuiltUri: _sendUri,
      bodyBytes: payloadBytes,
      idempotent: idempotent,
      options: reqOpts,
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
      if (message.deduplicationId == null || message.replaceDuplicate) {
        idempotent = false;
      }
      writeQueueSendPayload(
        buffer,
        _toJson(message.body),
        delayMs: message.delayMs,
        deliverAt: message.deliverAt,
        deduplicationId: message.deduplicationId,
        group: message.group,
        tenant: message.tenant,
        replaceDuplicate: message.replaceDuplicate,
        priority: message.priority,
        expiresInMs: message.expiresInMs,
      );
    }
    buffer.write(']}');
    final json = await _transport.requestJsonObjectBytes(
      method: 'POST',
      path: _batchPath,
      prebuiltUri: _batchUri,
      bodyBytes: utf8.encode(buffer.toString()),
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
    return (await ackAndReceive(const <QueueLeaseRef>[], options: options)).messages;
  }

  Future<QueueExchange<T>> ackAndReceive(List<QueueLeaseRef> messages, {QueueReceiveOptions? options}) async {
    if (messages.length > maxQueueBatch) {
      throw queueInvalid('ackAndReceive takes at most $maxQueueBatch messages.');
    }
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
    final encodedBody = encodeQueueReceiveBody(limit, waitMs, visibilitySeconds, messages);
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
    return QueueExchange<T>(
      messages: List<QueueMessage<T>>.generate(
        raw.length,
        (i) => _decodeDelivery(requireQueueMap(raw[i], 'receive.messages[]')),
        growable: false,
      ),
      acknowledged: (json['acknowledged'] as num?)?.toInt() ?? 0,
      lost: <String>[
        for (final id in (json['lost'] as List<Object?>?) ?? const <Object?>[]) id.toString(),
      ],
    );
  }

  Future<QueueMutation> ackRef(
    QueueLeaseRef message, {
    RequestOptions? options,
    Future<void>? cancelSignal,
  }) {
    return ack(message.id, message.lease, options: options, cancelSignal: cancelSignal);
  }

  Future<QueueMutation> ack(
    String id,
    String lease, {
    RequestOptions? options,
    Future<void>? cancelSignal,
  }) async {
    requireQueueLease(id, lease);
    final payloadBytes = utf8.encode('{"id":${jsonString(id)},"lease":${jsonString(lease)}}');
    if (_useAutoBatch && !_hasCustomRequestOptions(options) && payloadBytes.length <= maxAutoBatchBytes) {
      final credential = await _transport.resolveBatchCredential();
      return _transport.queueBatchers.enqueueAck(
        transport: _transport,
        queuePath: _basePath,
        ackUri: _ackUri,
        ackBatchUri: _ackBatchUri,
        id: id,
        lease: lease,
        payloadBytes: payloadBytes,
        credential: credential,
        cancelSignal: cancelSignal,
      );
    }
    final json = await _transport.requestJsonObjectBytes(
      method: 'POST',
      path: _ackPath,
      prebuiltUri: _ackUri,
      bodyBytes: payloadBytes,
      options: options,
    );
    return QueueMutation.fromJson(json);
  }

  Future<QueueAckBatchResponse> ackBatch(List<QueueLeaseRef> messages, {RequestOptions? options}) async {
    return QueueAckBatchResponse.fromJson(await _settleMany(_ackBatchPath, _ackBatchUri, messages, options));
  }

  Future<QueueReleaseResponse> release(List<QueueLeaseRef> messages, {RequestOptions? options}) async {
    return QueueReleaseResponse.fromJson(await _settleMany('$_basePath/release', null, messages, options));
  }

  Future<JsonMap> _settleMany(String path, Uri? uri, List<QueueLeaseRef> messages, RequestOptions? options) {
    if (messages.isEmpty || messages.length > maxQueueBatch) {
      throw queueInvalid('One call takes 1 to $maxQueueBatch messages.');
    }
    final buffer = StringBuffer('{"messages":');
    writeQueueLeases(buffer, messages);
    buffer.write('}');
    return _transport.requestJsonObjectBytes(
      method: 'POST',
      path: path,
      prebuiltUri: uri,
      bodyBytes: utf8.encode(buffer.toString()),
      options: options,
    );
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
    requireQueueLease(id, lease);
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
    requireQueueLease(id, lease);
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
        if (configuration.paused != null) 'paused': configuration.paused,
        if (configuration.deduplicationSeconds != null)
          'deduplicationSeconds': configuration.deduplicationSeconds,
        if (configuration.contentDeduplication != null)
          'contentDeduplication': configuration.contentDeduplication,
        if (configuration.dropExpired != null) 'dropExpired': configuration.dropExpired,
        if (configuration.maxInFlight != null) 'maxInFlight': configuration.maxInFlight,
        if (configuration.rateLimit != null)
          'rateLimit': <String, Object?>{
            'messages': configuration.rateLimit!.messages,
            'seconds': configuration.rateLimit!.seconds,
          },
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
    requireQueueIntInRange('limit', limit, 1, maxQueuePage);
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

  Future<QueueMutation> cancel(String id, {RequestOptions? options}) async {
    if (id.isEmpty) {
      throw queueInvalid('Message id must not be empty.');
    }
    final json = await _transport.requestJsonObject(
      method: 'DELETE',
      path: appendPathSegment(_messagesPath, id),
      options: options,
    );
    return QueueMutation.fromJson(json);
  }

  Future<QueueStats> pause({RequestOptions? options}) {
    return configure(const QueueConfiguration(paused: true), options: options);
  }

  Future<QueueStats> resume({RequestOptions? options}) {
    return configure(const QueueConfiguration(paused: false), options: options);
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

  Future<QueuePurgeResponse> purgeDead({
    required int olderThanSeconds,
    int? limit,
    RequestOptions? options,
  }) async {
    requireQueueIntInRange('olderThanSeconds', olderThanSeconds, 1, 366 * 86400);
    requireQueueIntInRange('limit', limit, 1, 100000);
    final json = await _transport.requestJsonObject(
      method: 'POST',
      path: _purgePath,
      prebuiltUri: _purgeUri,
      jsonBody: <String, Object?>{
        'state': 'dead',
        'olderThanSeconds': olderThanSeconds,
        if (limit != null) 'limit': limit,
      },
      options: options,
    );
    return QueuePurgeResponse.fromJson(json);
  }

  Future<QueueMetricsResponse> metrics({
    String range = '24h',
    RequestOptions? options,
  }) async {
    if (range.trim().isEmpty) {
      throw queueInvalid('range must not be empty.');
    }
    final json = await _transport.requestJsonObject(
      method: 'GET',
      path: _metricsPath,
      query: <String, String?>{'range': range},
      options: options,
    );
    return QueueMetricsResponse.fromJson(json);
  }

  Future<QueueErrorsResponse> errors({RequestOptions? options}) async {
    final json = await _transport.requestJsonObject(
      method: 'GET',
      path: _errorsPath,
      prebuiltUri: _errorsUri,
      options: options,
    );
    return QueueErrorsResponse.fromJson(json);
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
      tenant: optionalQueueString(json, 'tenant'),
      attempt: requireQueueInt(json, 'attempt'),
      enqueuedAt: requireQueueString(json, 'enqueuedAt'),
      expiresAt: requireQueueString(json, 'expiresAt'),
    );
  }
}

bool _hasCustomRequestOptions(RequestOptions? options) {
  if (options == null) {
    return false;
  }
  return options.timeout != null ||
      options.maxAttempts != null ||
      (options.headers != null && options.headers!.isNotEmpty);
}

String _buildQueueBasePath(String? projectId, String database, String name) {
  validateQueueName(name);
  return buildScopedPath(projectId, <String>['databases', database, 'queues', name]);
}
