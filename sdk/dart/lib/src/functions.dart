import 'models.dart';
import 'path.dart';
import 'transport.dart';

Future<Object?> callFunctionRequest({
  required TerraScaleTransport transport,
  required String? projectId,
  required String function,
  required String handler,
  Object? args,
  String? environment,
  String? idempotencyKey,
  RequestOptions? options,
}) async {
  final path = buildScopedPath(projectId, <String>['functions', function, 'handlers', handler, 'call']);
  final query = environment != null && environment.isNotEmpty
      ? <String, String?>{'environment': environment}
      : null;
  final mergedHeaders = <String, String>{
    if (options?.headers != null) ...options!.headers!,
    if (idempotencyKey != null && idempotencyKey.isNotEmpty) 'Idempotency-Key': idempotencyKey,
  };
  final mergedOptions = options == null && mergedHeaders.isEmpty
      ? null
      : RequestOptions(
          headers: mergedHeaders.isEmpty ? null : mergedHeaders,
          timeout: options?.timeout,
          maxAttempts: options?.maxAttempts,
        );
  return transport.requestJson(
    method: 'POST',
    path: path,
    query: query,
    jsonBody: args,
    options: mergedOptions,
  );
}
