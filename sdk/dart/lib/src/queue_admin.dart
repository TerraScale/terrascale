import 'models.dart';
import 'path.dart';
import 'queue.dart' show queueInvalid, requireQueueIntInRange;
import 'queue_extra_models.dart';
import 'queue_models.dart';
import 'transport.dart';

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

Future<ProjectQueuesResponse> listProjectQueuesRequest({
  required TerraScaleTransport transport,
  required String? projectId,
  ProjectQueueListOptions? options,
}) async {
  requireQueueIntInRange('limit', options?.limit, 1, maxQueueReceive);
  final query = <String, String?>{
    if (options?.limit != null) 'limit': options!.limit!.toString(),
    if (options?.cursor != null && options!.cursor!.isNotEmpty) 'cursor': options.cursor,
    if (options?.database != null && options!.database!.isNotEmpty) 'database': options.database,
    if (options?.search != null && options!.search!.isNotEmpty) 'search': options.search,
    if (options?.sort != null) 'sort': options!.sort!.wireValue,
  };
  final path = buildScopedPath(projectId, <String>['queues']);
  final json = await transport.requestJsonObject(
    method: 'GET',
    path: path,
    query: query.isEmpty ? null : query,
    options: options?.request,
  );
  return ProjectQueuesResponse.fromJson(json);
}

Future<ProjectQueueMetricsResponse> getProjectQueueMetricsRequest({
  required TerraScaleTransport transport,
  required String? projectId,
  required String range,
  String? database,
  RequestOptions? options,
}) async {
  if (range.trim().isEmpty) {
    throw queueInvalid('range must not be empty.');
  }
  final query = <String, String?>{
    'range': range,
    if (database != null && database.isNotEmpty) 'database': database,
  };
  final path = buildScopedPath(projectId, <String>['queue-metrics']);
  final json = await transport.requestJsonObject(
    method: 'GET',
    path: path,
    query: query,
    options: options,
  );
  return ProjectQueueMetricsResponse.fromJson(json);
}

Future<TransactionResponse> executeTransactionRequest({
  required TerraScaleTransport transport,
  required String? projectId,
  required String database,
  required List<TransactionOperation> operations,
  bool returnDocuments = true,
  RequestOptions? options,
}) async {
  if (operations.isEmpty) {
    throw queueInvalid('Transaction operations must not be empty.');
  }
  final path = buildScopedPath(projectId, <String>['databases', database, 'transactions']);
  final json = await transport.requestJsonObject(
    method: 'POST',
    path: path,
    jsonBody: <String, Object?>{
      'operations': <JsonMap>[for (final op in operations) op.toJson()],
      'returnDocuments': returnDocuments,
    },
    idempotent: false,
    options: options,
  );
  return TransactionResponse.fromJson(json);
}
