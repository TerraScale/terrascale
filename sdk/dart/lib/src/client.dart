import 'package:http/http.dart' as http;

import 'database.dart';
import 'functions.dart';
import 'models.dart';
import 'queue_admin.dart';
import 'queue_extra_models.dart';
import 'token.dart';
import 'transport.dart';

final class TerraScaleClient {
  TerraScaleClient({
    required String url,
    TokenProvider? getToken,
    String? token,
    Map<String, String>? headers,
    Duration? timeout = defaultRequestTimeout,
    int maxAttempts = defaultMaxAttempts,
    String? bookmark,
    bool forwardBookmarks = true,
    http.Client? httpClient,
    bool autoBatch = true,
  }) : _transport = TerraScaleTransport(
          baseUrl: url,
          token: token,
          tokenSource: getToken == null ? null : TokenSource(getToken),
          headers: headers,
          timeout: timeout,
          maxAttempts: maxAttempts,
          bookmark: bookmark,
          forwardBookmarks: forwardBookmarks,
          httpClient: httpClient,
          autoBatch: autoBatch,
        );

  TerraScaleClient._(this._transport);

  final TerraScaleTransport _transport;

  String get url => _transport.baseUrl;

  String? get token => _transport.token;

  String? get bookmark => _transport.bookmark;

  void setBookmark(String? bookmark) {
    _transport.setBookmark(bookmark);
  }

  void setToken(String? token) {
    _transport.setToken(token);
  }

  TerraScaleClient withToken(String? token) => TerraScaleClient._(_transport.withToken(token));

  TerraScaleClient withHeaders(Map<String, String> headers) => TerraScaleClient._(_transport.withHeaders(headers));

  DatabaseClient db(String database, {String? projectId}) {
    return DatabaseClient(
      transport: _transport,
      projectId: projectId,
      name: database,
    );
  }

  Future<ProjectQueuesResponse> listProjectQueues({
    String? projectId,
    ProjectQueueListOptions? options,
  }) {
    return listProjectQueuesRequest(
      transport: _transport,
      projectId: projectId,
      options: options,
    );
  }

  Future<ProjectQueueMetricsResponse> getProjectQueueMetrics({
    String? projectId,
    required String range,
    String? database,
    RequestOptions? options,
  }) {
    return getProjectQueueMetricsRequest(
      transport: _transport,
      projectId: projectId,
      range: range,
      database: database,
      options: options,
    );
  }

  Future<Object?> callFunction(
    String function,
    String handler, {
    Object? args,
    String? projectId,
    String? environment,
    String? idempotencyKey,
    RequestOptions? options,
  }) {
    return callFunctionRequest(
      transport: _transport,
      projectId: projectId,
      function: function,
      handler: handler,
      args: args,
      environment: environment,
      idempotencyKey: idempotencyKey,
      options: options,
    );
  }

  void close() {
    _transport.close();
  }

  @override
  String toString() => 'TerraScaleClient(url: $url)';
}
