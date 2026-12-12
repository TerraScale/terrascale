import 'collection.dart';
import 'models.dart';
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
}
