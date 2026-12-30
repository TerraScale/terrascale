import 'dart:async';
import 'dart:convert';
import 'dart:io';

import 'package:terrascale/terrascale.dart';

final List<String> failures = <String>[];
final List<JsonMap> bodies = <JsonMap>[];

void expect(bool condition, String what) {
  if (!condition) {
    failures.add(what);
  }
}

Future<void> answer(HttpRequest request) async {
  final text = await utf8.decoder.bind(request).join();
  if (text.isNotEmpty) {
    bodies.add((jsonDecode(text) as Map<String, Object?>));
  }
  final path = request.uri.path;
  final JsonMap payload;
  var status = 200;
  if (path == '/databases/main/collections/current/aggregate') {
    payload = <String, Object?>{
      'rows': <Object?>[
        <String, Object?>{'location': 'north', 'quantity': '9007199254740995'},
      ],
      'numbers': 'Text',
      'plan': <String, Object?>{
        'access': 'indexSearch',
        'index': 'by_location',
        'covering': true,
        'sorted': false,
        'warning': null,
        'summary': 'This aggregate reads only the index, which holds every field it uses.',
      },
    };
  } else if (path == '/databases/main/collections/older/aggregate') {
    payload = <String, Object?>{
      'rows': <Object?>[
        <String, Object?>{'location': 'north', 'quantity': 9007199254740996},
      ],
    };
  } else if (path == '/databases/main/collections/current/documents/d1') {
    payload = <String, Object?>{
      'id': 'd1',
      'createdAt': '2026-12-01T10:00:00+00:00',
      'updatedAt': '2026-12-01T10:00:00+00:00',
      'data': <String, Object?>{'title': 'first'},
    };
  } else if (path == '/databases/main/transactions') {
    payload = <String, Object?>{
      'results': <Object?>[
        <String, Object?>{'op': 'Check', 'collection': 'rules', 'id': 'tax', 'document': null},
      ],
    };
  } else if (path == '/databases/main/collections/current/search') {
    payload = <String, Object?>{
      'items': <Object?>[
        <String, Object?>{'id': 'd1', 'score': 1.5},
      ],
      'total': 1,
      'limit': 20,
      'offset': 0,
    };
  } else {
    status = 404;
    payload = <String, Object?>{'error': 'not_found', 'message': 'No such document.'};
  }
  request.response
    ..statusCode = status
    ..headers.contentType = ContentType.json
    ..write(jsonEncode(payload));
  await request.response.close();
}

Future<String?> errorCode(Future<Object?> Function() call) async {
  try {
    await call();
    return null;
  } on TerraScaleError catch (error) {
    return error.code;
  }
}

Future<void> main() async {
  final server = await HttpServer.bind(InternetAddress.loopbackIPv4, 0);
  final serving = server.listen((request) => unawaited(answer(request)));
  final client = TerraScaleClient(url: 'http://127.0.0.1:${server.port}', token: 'test-token', maxAttempts: 1);
  try {
    final db = client.db('main');
    const metrics = <AggregateMetric>[AggregateMetric('quantity', AggregateFunction.sum, field: 'quantity')];
    final groups = Filter.inGroups(<String>['location', 'variant'], <List<Object?>>[
      <Object?>['north', 'red'],
      <Object?>['south', 'blue'],
    ]);
    final exact = await db.collection('current').aggregate(
          options: AggregateOptions(
            where: groups,
            groupBy: const <String>['location'],
            metrics: metrics,
            explain: true,
            numbers: AggregateNumbers.text,
          ),
        );
    expect(exact.rows.single['quantity'] == '9007199254740995', 'a whole sum stays exact text');
    expect(exact.numbers == AggregateNumbers.text, 'the answer says its numbers are text');
    expect(exact.plan?.access == 'indexSearch' && exact.plan?.index == 'by_location', 'the plan names the index');
    final sent = bodies.last;
    final where = sent['where'] as Map<String, Object?>?;
    expect(where?['op'] == 'In' && jsonEncode(where?['fields']) == '["location","variant"]', 'the filter over groups is sent');
    expect(jsonEncode(where?['value']) == '[["north","red"],["south","blue"]]', 'the groups are sent in order');
    expect(sent['explain'] == true && sent['numbers'] == 'Text', 'explain and numbers are sent');
    final older = db.collection('older');
    final ignoredNumbers = await errorCode(
      () => older.aggregate(options: const AggregateOptions(metrics: metrics, numbers: AggregateNumbers.text)),
    );
    expect(ignoredNumbers == 'aggregate_option_ignored', 'an older server that ignores numbers is refused');
    final ignoredExplain = await errorCode(
      () => older.aggregate(options: const AggregateOptions(metrics: metrics, explain: true)),
    );
    expect(ignoredExplain == 'aggregate_option_ignored', 'an older server that ignores explain is refused');
    final plain = await older.aggregate(options: const AggregateOptions(metrics: metrics));
    expect(plain.rows.single['quantity'] == 9007199254740996 && plain.plan == null, 'a plain aggregate reads rows');
    final document = await db.collection('current').get('d1');
    expect(document.id == 'd1' && document.data['title'] == 'first', 'a document is read');
    final checked = await db.transaction(<TransactionOperation>[
      TransactionOperation.check(collection: 'rules', id: 'tax', ifUpdatedAt: '2026-12-01T10:00:00.1234567Z'),
    ]);
    expect(checked.results.single.op == 'Check' && checked.results.single.document == null, 'a check has no document');
    expect(
      jsonEncode(bodies.last['operations']) ==
          '[{"op":"Check","collection":"rules","id":"tax","ifUpdatedAt":"2026-12-01T10:00:00.1234567Z"}]',
      'a check sends the version unchanged',
    );
    final hits = await db.collection('current').searchIds('casa');
    expect(hits.items.single.id == 'd1' && hits.items.single.score == 1.5, 'an id search reads ids and scores');
    final missing = await errorCode(() => db.collection('current').get('d2'));
    expect(missing != null, 'a missing document is an error');
  } finally {
    client.close();
    await serving.cancel();
    await server.close(force: true);
  }
  if (failures.isEmpty) {
    stdout.writeln('fake server check passed');
    return;
  }
  for (final failure in failures) {
    stderr.writeln('failed: $failure');
  }
  exitCode = 1;
}
