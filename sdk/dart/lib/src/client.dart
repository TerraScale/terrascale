import 'package:http/http.dart' as http;

import 'database.dart';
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

  void close() {
    _transport.close();
  }

  @override
  String toString() => 'TerraScaleClient(url: $url)';
}
