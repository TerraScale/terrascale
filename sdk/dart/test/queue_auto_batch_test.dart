import 'dart:async';
import 'dart:convert';
import 'dart:io';

import 'package:terrascale/terrascale.dart';
import 'package:test/test.dart';

Future<HttpServer> _startServer(
  Future<void> Function(HttpRequest request, String body) handler,
) async {
  final server = await HttpServer.bind(InternetAddress.loopbackIPv4, 0);
  server.listen((request) async {
    final body = await utf8.decoder.bind(request).join();
    await handler(request, body);
    await request.response.close();
  });
  addTearDown(() => server.close(force: true));
  return server;
}

void _json(HttpRequest request, String body, {int status = 200}) {
  request.response
    ..statusCode = status
    ..headers.contentType = ContentType.json
    ..write(body);
}

void main() {
  test('overlapping sends coalesce into batch and respect autoBatch off', () async {
    final gate = Completer<void>();
    var started = 0;
    var sendCount = 0;
    var batchCount = 0;
    final server = await _startServer((request, body) async {
      final path = request.uri.path;
      if (path.endsWith('/send')) {
        final sid = ++sendCount;
        if (++started <= 16) {
          await gate.future;
        }
        _json(request, '{"id":"s_$sid","duplicate":false}');
      } else if (path.endsWith('/batch')) {
        final bid = ++batchCount;
        final decoded = jsonDecode(body) as Map<String, Object?>;
        final n = (decoded['messages']! as List<Object?>).length;
        final items = List<String>.generate(n, (i) => '{"id":"b_${bid}_$i","duplicate":false}').join(',');
        _json(request, '{"messages":[$items]}');
      } else {
        _json(request, '{"code":"not_found","message":"nope"}', status: 404);
      }
    });

    final client = TerraScaleClient(url: 'http://127.0.0.1:${server.port}', token: 't');
    addTearDown(client.close);
    final q = client.db('main').queue('jobs');
    final futures = <Future<QueueSent>>[
      for (var i = 0; i < 40; i++) q.send(<String, Object?>{'i': i}),
    ];
    await Future<void>.delayed(const Duration(milliseconds: 30));
    gate.complete();
    final results = await Future.wait<QueueSent>(futures);
    expect(results.length, 40);
    expect(results.map((r) => r.id).toSet().length, 40);
    expect(sendCount, 16);
    expect(batchCount, greaterThanOrEqualTo(1));

    sendCount = 0;
    batchCount = 0;
    final noBatchClient = TerraScaleClient(
      url: 'http://127.0.0.1:${server.port}',
      token: 't',
      autoBatch: false,
    );
    addTearDown(noBatchClient.close);
    final q2 = noBatchClient.db('main').queue('jobs');
    await Future.wait<QueueSent>(<Future<QueueSent>>[
      for (var i = 0; i < 10; i++) q2.send(<String, Object?>{'i': i}),
    ]);
    expect(sendCount, 10);
    expect(batchCount, 0);
  });

  test('batch 400 falls back to individual sends so only bad fails', () async {
    final gate = Completer<void>();
    var firstFour = 0;
    final server = await _startServer((request, body) async {
      final path = request.uri.path;
      final decoded = jsonDecode(body) as Map<String, Object?>;
      if (path.endsWith('/send')) {
        final msgBody = decoded['body'] as Map<String, Object?>?;
        if (msgBody?['bad'] == true) {
          _json(request, '{"code":"validation_error","message":"bad body"}', status: 400);
          return;
        }
        final idx = ++firstFour;
        if (idx <= 16) {
          await gate.future;
        }
        _json(request, '{"id":"ok_$idx","duplicate":false}');
      } else if (path.endsWith('/batch')) {
        final msgs = decoded['messages']! as List<Object?>;
        final hasBad = msgs.any((m) {
          final map = m! as Map<String, Object?>;
          final b = map['body'] as Map<String, Object?>?;
          return b?['bad'] == true;
        });
        if (hasBad) {
          _json(request, '{"code":"validation_error","message":"one bad"}', status: 400);
        } else {
          final items = List<String>.generate(msgs.length, (i) => '{"id":"b_$i","duplicate":false}').join(',');
          _json(request, '{"messages":[$items]}');
        }
      } else {
        _json(request, '{"code":"not_found","message":"nope"}', status: 404);
      }
    });

    final client = TerraScaleClient(url: 'http://127.0.0.1:${server.port}', token: 't');
    addTearDown(client.close);
    final q = client.db('main').queue('jobs');
    final futures = <Future<({int i, Object? err})>>[
      for (var i = 0; i < 40; i++)
        () async {
          try {
            await q.send(<String, Object?>{'i': i, if (i == 30) 'bad': true});
            return (i: i, err: null);
          } on TerraScaleError catch (e) {
            return (i: i, err: e);
          }
        }(),
    ];
    await Future<void>.delayed(const Duration(milliseconds: 30));
    gate.complete();
    final outcomes = await Future.wait(futures);
    final failed = outcomes.where((o) => o.err != null).toList();
    expect(failed.length, 1);
    expect(failed.single.i, 30);
    expect((failed.single.err! as TerraScaleError).status, 400);
  });

  test('dedup separation, ack lost 409, cancelSignal, close, and extra endpoints', () async {
    final gate = Completer<void>();
    var sendStarted = 0;
    var ackStarted = 0;
    var mixedBatch = 0;
    var customSeen = 0;
    final server = await _startServer((request, body) async {
      final path = request.uri.toString();
      if (request.headers.value('x-custom') == '1') {
        customSeen++;
      }
      if (request.method == 'GET' && path == '/databases/main/queues/jobs/metrics?range=1h') {
        _json(request, '{"projectId":"p1","database":"main","queue":"jobs","range":"1h","totals":{},"previousTotals":{},"series":[]}');
      } else if (request.method == 'GET' && path == '/databases/main/queues/jobs/errors') {
        _json(request, '{"projectId":"p1","database":"main","queue":"jobs","scanned":0,"truncated":false,"groups":[]}');
      } else if (request.method == 'GET' && path == '/projects/p1/queues?limit=10&sort=name') {
        _json(request, '{"projectId":"p1","queues":[]}');
      } else if (request.method == 'GET' && path == '/projects/p1/queue-metrics?range=1h') {
        _json(request, '{"projectId":"p1","range":"1h","totals":{},"previousTotals":{},"series":[],"topByVolume":[],"topByFailures":[],"topByWaitingTime":[]}');
      } else if (request.method == 'POST' && path == '/databases/main/transactions') {
        _json(request, '{"results":[{"op":"Enqueue","collection":"jobs","id":"m9"}]}');
      } else if (request.uri.path.endsWith('/send')) {
        final sid = ++sendStarted;
        if (sid <= 16 && request.headers.value('x-custom') == null) {
          await gate.future;
        }
        _json(request, '{"id":"s_$sid","duplicate":false}');
      } else if (request.uri.path.endsWith('/ack/batch')) {
        final decoded = jsonDecode(body) as Map<String, Object?>;
        final msgs = decoded['messages']! as List<Object?>;
        final hasLost = msgs.any((m) => (m! as Map<String, Object?>)['id'] == 'lost1');
        final acked = msgs.length - (hasLost ? 1 : 0);
        final lostJson = hasLost ? '["lost1"]' : '[]';
        _json(request, '{"acknowledged":$acked,"lost":$lostJson}');
      } else if (request.uri.path.endsWith('/batch')) {
        final decoded = jsonDecode(body) as Map<String, Object?>;
        final msgs = decoded['messages']! as List<Object?>;
        final withDedup = msgs.where((m) => (m! as Map<String, Object?>).containsKey('deduplicationId')).length;
        if (withDedup > 0 && withDedup < msgs.length) {
          mixedBatch++;
        }
        final items = List<String>.generate(msgs.length, (i) => '{"id":"b_$i","duplicate":false}').join(',');
        _json(request, '{"messages":[$items]}');
      } else if (request.uri.path.endsWith('/ack')) {
        final aid = ++ackStarted;
        if (aid <= 16) {
          await gate.future;
        }
        final decoded = jsonDecode(body) as Map<String, Object?>;
        final id = decoded['id']! as String;
        if (id == 'lost1') {
          _json(request, '{"code":"lease_lost","message":"The message lease is no longer active."}', status: 409);
        } else {
          _json(request, '{"id":"$id"}');
        }
      } else {
        _json(request, '{"code":"not_found","message":"$path"}', status: 404);
      }
    });

    final client = TerraScaleClient(url: 'http://127.0.0.1:${server.port}', token: 't');
    final db = client.db('main');
    final q = db.queue('jobs');
    expect((await q.metrics(range: '1h')).range, '1h');
    expect((await q.errors()).scanned, 0);
    expect((await client.listProjectQueues(projectId: 'p1', options: const ProjectQueueListOptions(limit: 10, sort: ProjectQueueSort.name))).projectId, 'p1');
    expect((await client.getProjectQueueMetrics(projectId: 'p1', range: '1h')).range, '1h');
    final tx = await db.transaction(<TransactionOperation>[
      TransactionOperation.enqueue(queue: 'jobs', body: <String, Object?>{'x': 1}),
    ]);
    expect(tx.results.single.id, 'm9');

    final f1 = <Future<QueueSent>>[
      for (var i = 0; i < 20; i++) q.send(<String, Object?>{'i': i}),
    ];
    final f2 = <Future<QueueSent>>[
      for (var i = 0; i < 8; i++) q.send(<String, Object?>{'i': i}, options: QueueSendOptions(deduplicationId: 'd$i')),
    ];
    final cancel = QueueCancelToken();
    final fCancel = q.send(<String, Object?>{'c': 1}, options: QueueSendOptions(cancelSignal: cancel.onCancel)).then<String>(
      (_) => 'ok',
      onError: (Object e) => e is TerraScaleError ? e.code : 'other',
    );
    final fCustom = q.send(
      <String, Object?>{'custom': true},
      options: const QueueSendOptions(request: RequestOptions(headers: <String, String>{'x-custom': '1'})),
    );
    final aF = <Future<String>>[
      for (var i = 0; i < 30; i++)
        () async {
          final id = i == 28 ? 'lost1' : 'm$i';
          try {
            await q.ack(id, 'l$i');
            return 'ok';
          } on TerraScaleError catch (e) {
            expect(e.status, 409, reason: 'unexpected error: $e');
            return e.code;
          }
        }(),
    ];
    await Future<void>.delayed(const Duration(milliseconds: 30));
    cancel.cancel();
    gate.complete();
    await Future.wait<QueueSent>(f1);
    await Future.wait<QueueSent>(f2);
    await fCustom;
    expect(await fCancel, 'aborted');
    final ackResults = await Future.wait<String>(aF);
    expect(ackResults.where((r) => r == queueCodeLeaseLost).length, 1);
    expect(mixedBatch, 0);
    expect(customSeen, 1);
    client.close();

    final closeGate = Completer<void>();
    var closeStarted = 0;
    final closeServer = await _startServer((request, body) async {
      if (++closeStarted <= 16) {
        await closeGate.future;
      }
      _json(request, '{"id":"x","duplicate":false}');
    });
    final closeClient = TerraScaleClient(url: 'http://127.0.0.1:${closeServer.port}', token: 't');
    final cq = closeClient.db('main').queue('jobs');
    final waiters = <Future<String>>[
      for (var i = 0; i < 24; i++)
        cq.send(<String, Object?>{'i': i}).then<String>(
          (_) => 'ok',
          onError: (Object e) => e is TerraScaleError ? e.code : 'other',
        ),
    ];
    await Future<void>.delayed(const Duration(milliseconds: 30));
    closeClient.close();
    closeGate.complete();
    final waitOutcomes = await Future.wait<String>(waiters);
    expect(waitOutcomes, contains('aborted'));
  });
}
