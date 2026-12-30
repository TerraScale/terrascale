import '../lib/terrascale.dart';

void main() {
  App()
    ..get('/', (_) async => Response.html('<h1>Hello from Dart</h1>'))
    ..get(
      '/hello/:name',
      (r) => Response.html('<h1>Hello ${escapeHtml(r.params["name"]!)}</h1>'),
    )
    ..run();
}
