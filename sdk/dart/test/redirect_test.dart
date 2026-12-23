import 'dart:io';

import 'package:terrascale/terrascale.dart';
import 'package:test/test.dart';

const _document = '{"id":"a","createdAt":"2026-01-01T00:00:00Z","updatedAt":"2026-01-01T00:00:00Z","data":{"n":1},"deleted":true}';

Future<HttpServer> _serve(void Function(HttpRequest request) answer) async {
  final server = await HttpServer.bind(InternetAddress.loopbackIPv4, 0);
  server.listen((request) async {
    await request.drain<void>();
    answer(request);
    await request.response.close();
  });
  addTearDown(() => server.close(force: true));
  return server;
}

void main() {
  test('writes do not follow redirects', () async {
    final arrivals = <String>[];
    final landing = await _serve((request) {
      arrivals.add('${request.method} ${request.headers.value('authorization')}');
      request.response
        ..headers.contentType = ContentType.json
        ..write(_document);
    });
    final address = 'http://localhost:${landing.port}';
    final writes = <String, Future<Object?> Function(CollectionHandle<JsonMap>)>{
      'insert': (things) => things.insert({'n': 1}),
      'update': (things) => things.update('a', {'n': 1}),
      'upsert': (things) => things.upsert('a', {'n': 1}),
      'delete': (things) => things.delete('a'),
    };
    for (final status in [301, 302, 303, 307, 308]) {
      final source = await _serve((request) {
        request.response
          ..statusCode = status
          ..headers.set('location', '$address${request.uri}');
      });
      final client = TerraScaleClient(url: 'http://127.0.0.1:${source.port}', token: 'secret');
      final things = client.db('main').collection('things');
      for (final MapEntry(key: name, value: write) in writes.entries) {
        await expectLater(
          write(things),
          throwsA(isA<TerraScaleError>()
              .having((error) => error.code, 'code', 'redirected')
              .having((error) => error.status, 'status', status)
              .having((error) => error.outcomeUnknown, 'outcomeUnknown', false)
              .having((error) => error.message, 'message', 'This address redirects to $address. Use that as the base URL.')),
          reason: '$status $name',
        );
      }
      expect(arrivals, isEmpty, reason: '$status: a write reached the other address');
      expect((await things.get('a')).id, 'a');
      expect(arrivals, ['GET null'], reason: '$status');
      arrivals.clear();
      client.close();
    }
  });
}
