import 'dart:convert';

import 'models.dart';
import 'path.dart';
import 'queue_models.dart';
import 'queue_wire.dart';
import 'transport.dart';

final class TopicDelivery {
  const TopicDelivery({required this.queue, required this.id, required this.duplicate});

  factory TopicDelivery.fromJson(JsonMap json) {
    return TopicDelivery(
      queue: requireQueueString(json, 'queue'),
      id: requireQueueString(json, 'id'),
      duplicate: requireQueueBool(json, 'duplicate'),
    );
  }

  final String queue;
  final String id;
  final bool duplicate;
}

final class QueueTopic {
  const QueueTopic({required this.topic, required this.queues});

  factory QueueTopic.fromJson(JsonMap json) {
    return QueueTopic(
      topic: requireQueueString(json, 'topic'),
      queues: <String, JsonMap?>{
        for (final item in _list(json, 'queues'))
          requireQueueString(item, 'queue'):
              item['filter'] is Map ? requireQueueMap(item['filter'], 'QueueTopic.filter') : null,
      },
    );
  }

  final String topic;
  final Map<String, JsonMap?> queues;
}

final class TopicHandle {
  TopicHandle({required TerraScaleTransport transport, String? projectId, required String database, required this.name})
      : _transport = transport,
        _path = _topicPath(projectId, database, name);

  final TerraScaleTransport _transport;
  final String name;
  final String _path;

  Future<QueueTopic> get({RequestOptions? options}) async {
    return QueueTopic.fromJson(await _transport.requestJsonObject(method: 'GET', path: _path, options: options));
  }

  Future<List<TopicDelivery>> publish(Object? body, {QueueSendOptions? options}) async {
    final buffer = StringBuffer();
    writeQueueSendPayload(
      buffer,
      body,
      delayMs: options?.delayMs,
      deliverAt: options?.deliverAt,
      deduplicationId: options?.deduplicationId,
      group: options?.group,
      tenant: options?.tenant,
      replaceDuplicate: options?.replaceDuplicate ?? false,
      priority: options?.priority,
      expiresInMs: options?.expiresInMs,
    );
    final json = await _transport.requestJsonObjectBytes(
      method: 'POST',
      path: '$_path/publish',
      bodyBytes: utf8.encode(buffer.toString()),
      idempotent: options?.deduplicationId != null && !options!.replaceDuplicate,
      options: options?.request,
    );
    return _deliveries(json);
  }

  Future<List<List<TopicDelivery>>> publishBatch(List<QueueBatchMessage<Object?>> messages, {RequestOptions? options}) async {
    if (messages.isEmpty || messages.length > maxTopicBatch) {
      throw queueInvalid('A topic batch holds 1 to $maxTopicBatch messages.');
    }
    final buffer = StringBuffer('{"messages":[');
    for (var i = 0; i < messages.length; i++) {
      if (i > 0) {
        buffer.write(',');
      }
      final message = messages[i];
      writeQueueSendPayload(
        buffer,
        message.body,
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
      path: '$_path/batch',
      bodyBytes: utf8.encode(buffer.toString()),
      idempotent: false,
      options: options,
    );
    return <List<TopicDelivery>>[for (final item in _list(json, 'messages')) _deliveries(item)];
  }

  Future<QueueStats> subscribe(String queue, {JsonMap? filter, RequestOptions? options}) async {
    final json = await _transport.requestJsonObject(
      method: 'PUT',
      path: _queuePath(queue),
      jsonBody: <String, Object?>{if (filter != null) 'filter': filter},
      idempotent: true,
      options: options,
    );
    return QueueStats.fromJson(json);
  }

  Future<QueueStats> unsubscribe(String queue, {RequestOptions? options}) async {
    return QueueStats.fromJson(
      await _transport.requestJsonObject(method: 'DELETE', path: _queuePath(queue), options: options),
    );
  }

  String _queuePath(String queue) {
    validateQueueName(queue);
    return '$_path/queues/$queue';
  }
}

Future<List<QueueTopic>> listTopicsRequest({
  required TerraScaleTransport transport,
  required String? projectId,
  required String database,
  RequestOptions? options,
}) async {
  final json = await transport.requestJsonObject(
    method: 'GET',
    path: buildScopedPath(projectId, <String>['databases', database, 'topics']),
    options: options,
  );
  return <QueueTopic>[for (final item in _list(json, 'topics')) QueueTopic.fromJson(item)];
}

String _topicPath(String? projectId, String database, String name) {
  validateQueueName(name);
  return buildScopedPath(projectId, <String>['databases', database, 'topics', name]);
}

List<TopicDelivery> _deliveries(JsonMap json) {
  return <TopicDelivery>[for (final item in _list(json, 'queues')) TopicDelivery.fromJson(item)];
}

List<JsonMap> _list(JsonMap json, String field) {
  final raw = json[field];
  if (raw is! List<Object?>) {
    throw queueParseError('Expected a "$field" array.', json);
  }
  return <JsonMap>[for (final item in raw) requireQueueMap(item, field)];
}
