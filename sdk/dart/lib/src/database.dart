import 'collection.dart';
import 'models.dart';
import 'queue.dart';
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

  QueueHandle<Object?> queue(String queueName) {
    return QueueHandle<Object?>(
      transport: _transport,
      projectId: projectId,
      database: name,
      name: queueName,
      fromJson: (Object? json) => json,
      toJson: (Object? value) => value,
    );
  }

  QueueHandle<T> typedQueue<T>(
    String queueName, {
    required QueueDecoder<T> fromJson,
    required QueueEncoder<T> toJson,
  }) {
    return QueueHandle<T>(
      transport: _transport,
      projectId: projectId,
      database: name,
      name: queueName,
      fromJson: fromJson,
      toJson: toJson,
    );
  }

  Future<QueueListResponse> listQueues({QueueListOptions? options}) {
    return listQueuesRequest(
      transport: _transport,
      projectId: projectId,
      database: name,
      options: options,
    );
  }
}
