import 'dart:io';

import 'package:http/http.dart' as http;
import 'package:http/io_client.dart';

http.Client createDefaultHttpClient() {
  final inner = HttpClient()
    ..maxConnectionsPerHost = 64
    ..idleTimeout = const Duration(seconds: 100);
  return IOClient(inner);
}
