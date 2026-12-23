import 'errors.dart';
import 'transport.dart' show findHeaderValue;

const Set<int> _redirectStatuses = <int>{301, 302, 303, 307, 308};

const List<String> _readPostSuffixes = <String>[
  '/query',
  '/search',
  '/vector-search',
  '/aggregate',
  '/live',
  '/database-directory/resolve',
  '/projects/invites/preview',
];

bool isWrite(String method, String path) {
  if (method == 'GET' || method == 'HEAD') {
    return false;
  }
  final route = path.split('?').first;
  return method != 'POST' || !_readPostSuffixes.any(route.endsWith);
}

TerraScaleError? redirectError({
  required String method,
  required String path,
  required Uri uri,
  required int status,
  required Map<String, String> headers,
}) {
  if (!_redirectStatuses.contains(status) || !isWrite(method, path)) {
    return null;
  }
  final location = Uri.tryParse(findHeaderValue(headers, 'location') ?? '');
  final target = location == null || location.toString().isEmpty ? null : uri.resolveUri(location);
  var message = 'This address redirects to another address. Use the final address as the base URL.';
  if (target != null && target.host.isNotEmpty) {
    final route = path.split('?').first;
    final prefix = target.path.endsWith(route) ? target.path.substring(0, target.path.length - route.length) : '';
    final base = Uri(scheme: target.scheme, host: target.host, port: target.hasPort ? target.port : null);
    message = 'This address redirects to $base$prefix. Use that as the base URL.';
  }
  return TerraScaleError(kind: TerraScaleErrorKind.http, code: 'redirected', message: message, status: status);
}
