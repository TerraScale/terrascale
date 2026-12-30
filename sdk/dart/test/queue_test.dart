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
  test('send omits absent fields and puts body first', () async {
    final requests = <({String method, String path, String body})>[];
    final server = await _startServer((request, body) async {
      requests.add((method: request.method, path: request.uri.toString(), body: body));
      _json(request, '{"id":"m1","duplicate":false}');
    });
    final client = TerraScaleClient(url: 'http://127.0.0.1:${server.port}', token: 't');
    addTearDown(client.close);

    final q = client.db('main').queue('jobs');
    final sent = await q.send(<String, Object?>{'task': 'email'});
    expect(sent.id, 'm1');
    expect(sent.duplicate, isFalse);
    expect(requests.single.method, 'POST');
    expect(requests.single.path, '/databases/main/queues/jobs/send');
    expect(requests.single.body, startsWith('{"body":'));
    expect(requests.single.body, isNot(contains('delayMs')));
    expect(requests.single.body, isNot(contains('deliverAt')));
    expect(requests.single.body, isNot(contains('deduplicationId')));
    expect(requests.single.body, isNot(contains('group')));
  });

  test('a send without a deduplication id is repeated only when nothing was stored', () async {
    for (final (code, want) in <(String, int)>[('queue_moving', 2), ('queue_owner_unavailable', 1)]) {
      var calls = 0;
      final server = await _startServer((request, body) async {
        calls++;
        if (calls == 1) {
          request.response.headers.set('retry-after', '0');
          _json(request, '{"code":"$code","message":"x"}', status: 503);
        } else {
          _json(request, '{"id":"m1","duplicate":false}');
        }
      });
      final client = TerraScaleClient(url: 'http://127.0.0.1:${server.port}', token: 't');
      addTearDown(client.close);
      final send = client.db('main').queue('jobs').send(<String, Object?>{'n': 1});
      if (want == 2) {
        expect((await send).id, 'm1');
      } else {
        await expectLater(send, throwsA(isA<TerraScaleError>().having((e) => e.outcomeUnknown, 'outcomeUnknown', isTrue)));
      }
      expect(calls, want);
    }
  });

  test('a create is repeated only when nothing was written', () async {
    for (final (code, want) in <(String, int)>[('strong_owner_unavailable', 2), ('strong_outcome_unknown', 1)]) {
      var calls = 0;
      final server = await _startServer((request, body) async {
        calls++;
        if (calls == 1) {
          request.response.headers.set('retry-after', '0');
          _json(request, '{"code":"$code","message":"x"}', status: 503);
        } else {
          _json(request, '{"id":"a","createdAt":"2026-01-01T00:00:00Z","updatedAt":"2026-01-01T00:00:00Z","data":{"n":1}}', status: 201);
        }
      });
      final client = TerraScaleClient(url: 'http://127.0.0.1:${server.port}', token: 't');
      addTearDown(client.close);
      final create = client.db('main').collection('things').insert({'n': 1});
      if (want == 2) {
        expect((await create).id, 'a');
      } else {
        await expectLater(create, throwsA(isA<TerraScaleError>().having((e) => e.outcomeUnknown, 'outcomeUnknown', isTrue)));
      }
      expect(calls, want);
    }
  });

  test('all queue operations hit expected routes and omit nulls', () async {
    final calls = <({String method, String path, String body})>[];
    final server = await _startServer((request, body) async {
      final path = request.uri.toString();
      calls.add((method: request.method, path: path, body: body));
      if (request.method == 'GET' && path == '/databases/main/queues?limit=10') {
        _json(request, '{"queues":[{"name":"jobs","ready":1,"delayed":0,"inFlight":0,"dead":0,"expiredLeases":0,"maxAttempts":5,"visibilitySeconds":30,"enqueued":1,"acknowledged":0}]}');
      } else if (request.method == 'GET' && path == '/databases/main/queues/jobs') {
        _json(request, '{"name":"jobs","ready":1,"delayed":0,"inFlight":0,"dead":0,"expiredLeases":0,"maxAttempts":5,"visibilitySeconds":30,"enqueued":1,"acknowledged":0}');
      } else if (request.method == 'POST' && path == '/databases/main/queues/jobs/batch') {
        _json(request, '{"messages":[{"id":"m1","duplicate":false},{"id":"m2","duplicate":true}]}');
      } else if (request.method == 'POST' && path == '/databases/main/queues/jobs/receive') {
        _json(request, '{"messages":[{"id":"m1","body":{"task":"a"},"attempt":1,"enqueuedAt":"2026-01-01T00:00:00Z","lease":"l1","expiresAt":"2026-01-01T00:00:30Z"}]}');
      } else if (request.method == 'POST' && path == '/databases/main/queues/jobs/ack') {
        _json(request, '{"id":"m1"}');
      } else if (request.method == 'POST' && path == '/databases/main/queues/jobs/ack/batch') {
        _json(request, '{"acknowledged":1,"lost":["m2"]}');
      } else if (request.method == 'POST' && path == '/databases/main/queues/jobs/extend') {
        _json(request, '{"id":"m1","expiresAt":"2026-01-01T00:01:00Z"}');
      } else if (request.method == 'POST' && path == '/databases/main/queues/jobs/retry') {
        _json(request, '{"id":"m1","expiresAt":"2026-01-01T00:00:10Z"}');
      } else if (request.method == 'PATCH' && path == '/databases/main/queues/jobs') {
        _json(request, '{"name":"jobs","ready":1,"delayed":0,"inFlight":0,"dead":0,"expiredLeases":0,"maxAttempts":7,"visibilitySeconds":45,"enqueued":1,"acknowledged":0}');
      } else if (request.method == 'GET' && path == '/databases/main/queues/jobs/messages?state=dead&limit=5&cursor=c1') {
        _json(request, '{"messages":[{"id":"m1","body":{"task":"a"},"state":"dead","attempt":5,"enqueuedAt":"2026-01-01T00:00:00Z","lastError":"boom"}],"nextCursor":"c2"}');
      } else if (request.method == 'GET' && path == '/databases/main/queues/jobs/messages/m1') {
        _json(request, '{"id":"m1","body":{"task":"a"},"state":"ready","attempt":0,"enqueuedAt":"2026-01-01T00:00:00Z"}');
      } else if (request.method == 'POST' && path == '/databases/main/queues/jobs/replay') {
        _json(request, '{"replayed":1,"notFound":[]}');
      } else if (request.method == 'POST' && path == '/databases/main/queues/jobs/purge') {
        _json(request, '{"purged":3}');
      } else if (request.method == 'DELETE' && path == '/databases/main/queues/jobs?force=true') {
        _json(request, '{"name":"jobs","deleted":true,"deletedMessages":4}');
      } else {
        _json(request, '{"code":"not_found","message":"unexpected"}', status: 404);
      }
    });

    final client = TerraScaleClient(url: 'http://127.0.0.1:${server.port}', token: 't');
    addTearDown(client.close);
    final db = client.db('main');
    final q = db.typedQueue<Map<String, Object?>>(
      'jobs',
      fromJson: (Object? json) => (json! as Map<Object?, Object?>).cast<String, Object?>(),
      toJson: (Map<String, Object?> value) => value,
    );

    expect((await db.listQueues(options: const QueueListOptions(limit: 10))).queues.length, 1);
    expect((await q.get()).name, 'jobs');
    final batch = await q.sendBatch(const <QueueBatchMessage<Map<String, Object?>>>[
      QueueBatchMessage<Map<String, Object?>>(body: <String, Object?>{'task': 'a'}),
      QueueBatchMessage<Map<String, Object?>>(body: <String, Object?>{'task': 'b'}, deduplicationId: 'd2', group: 'g1'),
    ]);
    expect(batch.length, 2);
    expect(batch[1].duplicate, isTrue);

    final msgs = await q.receive(options: const QueueReceiveOptions(limit: 5, waitMs: 1000, visibilitySeconds: 30));
    expect(msgs.single.body['task'], 'a');
    expect((await msgs.single.ack()).id, 'm1');
    final ackBatch = await q.ackBatch(<QueueLeaseRef>[msgs.single.ref, const QueueLeaseRef(id: 'm2', lease: 'l2')]);
    expect(ackBatch.acknowledged, 1);
    expect(ackBatch.lost, <String>['m2']);
    expect((await msgs.single.extend(options: const QueueExtendOptions(visibilitySeconds: 60))).expiresAt, '2026-01-01T00:01:00Z');
    expect((await msgs.single.retry(options: const QueueRetryOptions(delayMs: 1000, error: 'boom'))).id, 'm1');

    final configured = await q.configure(const QueueConfiguration(maxAttempts: 7));
    expect(configured.maxAttempts, 7);
    final patch = calls.lastWhere((call) => call.method == 'PATCH');
    expect(patch.body, '{"maxAttempts":7}');

    final browsed = await q.listMessages(options: const QueueBrowseOptions(state: QueueMessageState.dead, limit: 5, cursor: 'c1'));
    expect(browsed.nextCursor, 'c2');
    expect(browsed.messages.single.state, QueueMessageState.dead);
    expect((await q.getMessage('m1')).id, 'm1');
    expect((await q.replay(const QueueReplayRequest.single('m1'))).replayed, 1);
    expect((await q.replay(QueueReplayRequest.batch(const <String>['m1']))).replayed, 1);
    expect((await q.replay(const QueueReplayRequest.all())).replayed, 1);
    expect((await q.purge(QueuePurgeState.dead)).purged, 3);
    expect((await q.delete(options: const QueueDeleteOptions(force: true))).deleted, isTrue);
  });

  test('consume batches acks, retries errors with text, and drains on cancel', () async {
    var receiveCount = 0;
    final ackedIds = <String>[];
    final retried = <Map<String, Object?>>[];
    final server = await _startServer((request, body) async {
      final path = request.uri.path;
      if (path.endsWith('/receive')) {
        receiveCount++;
        if (receiveCount == 1) {
          _json(request, '{"messages":[{"id":"ok1","body":{"n":1},"attempt":1,"enqueuedAt":"2026-01-01T00:00:00Z","lease":"l1","expiresAt":"2099-01-01T00:00:00Z"},{"id":"bad1","body":{"n":2},"attempt":1,"enqueuedAt":"2026-01-01T00:00:00Z","lease":"l2","expiresAt":"2099-01-01T00:00:00Z"}]}');
        } else {
          await Future<void>.delayed(const Duration(milliseconds: 30));
          _json(request, '{"messages":[]}');
        }
      } else if (path.endsWith('/ack/batch')) {
        final decoded = jsonDecode(body) as Map<String, Object?>;
        final items = decoded['messages']! as List<Object?>;
        for (final item in items) {
          ackedIds.add((item! as Map<String, Object?>)['id']! as String);
        }
        _json(request, '{"acknowledged":${items.length},"lost":[]}');
      } else if (path.endsWith('/retry')) {
        retried.add(jsonDecode(body) as Map<String, Object?>);
        _json(request, '{"id":"bad1"}');
      } else {
        _json(request, '{"code":"not_found","message":"nope"}', status: 404);
      }
    });

    final client = TerraScaleClient(url: 'http://127.0.0.1:${server.port}', token: 't');
    addTearDown(client.close);
    final cancel = QueueCancelToken();
    final q = client.db('main').queue('jobs');

    final summary = await q.consume(
      (message) async {
        if (message.id == 'bad1') {
          throw StateError('handler boom');
        }
        await Future<void>.delayed(const Duration(milliseconds: 20));
        cancel.cancel();
        return QueueDecision.ack;
      },
      options: QueueConsumeOptions(
        cancelToken: cancel,
        concurrency: 2,
        waitMs: 50,
        autoExtend: false,
        fixedRetryDelayMs: 10,
      ),
    );

    expect(summary.received, 2);
    expect(summary.acknowledged, 1);
    expect(summary.retried, 1);
    expect(summary.failed, 1);
    expect(ackedIds, <String>['ok1']);
    expect(retried.single['id'], 'bad1');
    expect(retried.single['error'], contains('handler boom'));
  });
}
