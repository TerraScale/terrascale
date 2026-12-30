import 'channels.dart';
import 'collection.dart';
import 'models.dart';
import 'path.dart';
import 'queue.dart';
import 'queue_admin.dart';
import 'queue_extra_models.dart';
import 'topic.dart';
import 'transport.dart';

final class DatabaseClient {
  DatabaseClient({
    required TerraScaleTransport transport,
    required this.name,
    this.projectId,
  }) : _transport = transport;

  final TerraScaleTransport _transport;
  final String? projectId;
  final String name;

  bool get projectInferred => projectId == null || projectId!.isEmpty;

  Future<JsonMap> runTransaction(
    List<JsonMap> operations, {
    bool returnDocuments = true,
    RequestOptions? options,
  }) =>
      _transport.requestJsonObject(
        method: 'POST',
        path: buildScopedPath(projectId, <String>['databases', name, 'transactions']),
        jsonBody: <String, dynamic>{'operations': operations, if (!returnDocuments) 'returnDocuments': false},
        idempotent: false,
        options: options,
      );

  CollectionHandle<JsonMap> collection(String collectionName) {
    return CollectionHandle<JsonMap>(
      transport: _transport,
      projectId: projectId,
      database: name,
      name: collectionName,
      fromJson: (json) => json,
      toJson: (json) => json,
    );
  }

  CollectionHandle<T> typedCollection<T>(
    String collectionName, {
    required DocumentDecoder<T> fromJson,
    required DocumentEncoder<T> toJson,
  }) {
    return CollectionHandle<T>(
      transport: _transport,
      projectId: projectId,
      database: name,
      name: collectionName,
      fromJson: fromJson,
      toJson: toJson,
    );
  }

  TopicHandle topic(String topicName) {
    return TopicHandle(transport: _transport, projectId: projectId, database: name, name: topicName);
  }

  Future<List<QueueTopic>> listTopics({RequestOptions? options}) {
    return listTopicsRequest(transport: _transport, projectId: projectId, database: name, options: options);
  }

  QueueHandle<Object?> queue(String queueName, {bool autoBatch = true}) {
    return QueueHandle<Object?>(
      transport: _transport,
      projectId: projectId,
      database: name,
      name: queueName,
      fromJson: (Object? json) => json,
      toJson: (Object? value) => value,
      autoBatch: autoBatch,
    );
  }

  QueueHandle<T> typedQueue<T>(
    String queueName, {
    required QueueDecoder<T> fromJson,
    required QueueEncoder<T> toJson,
    bool autoBatch = true,
  }) {
    return QueueHandle<T>(
      transport: _transport,
      projectId: projectId,
      database: name,
      name: queueName,
      fromJson: fromJson,
      toJson: toJson,
      autoBatch: autoBatch,
    );
  }

  Stream<List<int>> exportQueues({RequestOptions? options}) async* {
    final response = await _transport.openExportStream(
      path: buildScopedPath(projectId, <String>['databases', name, 'export', 'queues']),
      options: options,
    );
    yield* response.stream;
  }

  Future<QueueImportResult> importQueues(List<int> ndjson, {RequestOptions? options}) async {
    final result = await _transport.requestJsonObjectBytes(
      method: 'POST',
      path: buildScopedPath(projectId, <String>['databases', name, 'queues', 'import']),
      bodyBytes: ndjson,
      options: options,
    );
    return QueueImportResult.fromJson(result);
  }

  Future<QueueListResponse> listQueues({QueueListOptions? options}) {
    return listQueuesRequest(
      transport: _transport,
      projectId: projectId,
      database: name,
      options: options,
    );
  }

  Future<ChannelSocket> connectChannels({ChannelSocketOptions options = const ChannelSocketOptions()}) {
    return ChannelSocket.connect(
      transport: _transport,
      projectId: projectId,
      database: name,
      options: options,
    );
  }

  Future<TransactionResponse> transaction(
    List<TransactionOperation> operations, {
    bool returnDocuments = true,
    RequestOptions? options,
  }) {
    return executeTransactionRequest(
      transport: _transport,
      projectId: projectId,
      database: name,
      operations: operations,
      returnDocuments: returnDocuments,
      options: options,
    );
  }
}
