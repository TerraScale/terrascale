part of 'terrascale.dart';

final class HttpFetchFetchResult {
  final int status;
  final List<List<String>> headers;
  const HttpFetchFetchResult({required this.status, required this.headers});
  factory HttpFetchFetchResult.fromJson(Json data) => HttpFetchFetchResult(
    status: data["status"] as int,
    headers: (data["headers"] as List).map((e) => (e as List).map((e) => e as String).toList()).toList()
  );
  Json toJson() => {"status": status, "headers": headers};
}

Binary<HttpFetchFetchResult> httpFetchFetch({required String url, String? method, List<List<String>>? headers, int? timeoutMs, String? clientCertificate, List<List<String>>? secretHeaders, Uint8List? body}) {
  final reply = hostCall("ts_http_fetch", "fetch", {"url": url, if (method != null) "method": method, if (headers != null) "headers": headers, if (timeoutMs != null) "timeoutMs": timeoutMs, if (clientCertificate != null) "clientCertificate": clientCertificate, if (secretHeaders != null) "secretHeaders": secretHeaders}, body);
  return Binary(HttpFetchFetchResult.fromJson(reply.meta as Json), reply.body);
}
