import 'dart:convert';

import '../lib/terrascale.dart';

final class Note {
  final String title;
  Note(this.title);
}

void main() {
  App()
    ..get('/ping', (_) async => Response.text('pong'))
    ..get('/hello/:name', (r) => Response.text('Hello ${r.params["name"]}'))
    ..get('/auth', (r) => Response.text(r.requireUser().id))
    ..get('/hash', (_) {
      final hash = cryptoHash(algorithm: 'sha256', body: utf8.encode('abc'));
      return Response.text(
        hash.body.map((b) => b.toRadixString(16).padLeft(2, '0')).join(),
      );
    })
    ..get(
      '/session',
      (_) => Response.text(authSession().user?.id ?? 'anonymous'),
    )
    ..post('/notes', (_) {
      final notes = Collection<Note>(
        'notes',
        fromJson: (j) => Note(j['title']),
        toJson: (n) => {'title': n.title},
      );
      final note = notes.insert(Note('hello'));
      return Response.text(notes.get(note.id)!.data.title);
    })
    ..post('/files', (_) {
      filesPut(bucket: 'files', key: 'test', body: utf8.encode('abc'));
      return Response.text(
        utf8.decode(
          filesGet(bucket: 'files', key: 'test', offset: 1, length: 2).body,
        ),
      );
    })
    ..post('/queue', (_) {
      queuesSend(queue: 'notes', payload: 'hello');
      final message = queuesReceive(queue: 'notes').messages.first;
      queuesAck(queue: 'notes', id: message.id, lease: message.lease);
      return Response.text(message.payload as String);
    })
    ..post(
      '/room',
      (_) => Response.text(
        realtimePublish(room: 'notes', event: 'change').delivered,
      ),
    )
    ..post(
      '/purge',
      (_) => Response.text(realtimePurgeCache(tags: ['notes']).delivered),
    )
    ..get(
      '/instance',
      (r) => Response.text(
        instance != null && instance == r.input.instance?.id
            ? 'started'
            : 'missing',
      ),
    )
    ..get('/cookie', (r) => Response.text(r.cookie('theme') ?? ''))
    ..post('/form', (r) => Response.text(r.form('title') ?? ''))
    ..post('/escape', (r) => Response.text(escapeHtml(utf8.decode(r.body))))
    ..get(
      '/shared',
      (r) => Response.text(r.sharedAsset('theme', 'theme.css') ?? ''),
    )
    ..get(
      '/links',
      (_) => Response.text('${signInUrl("/notes")} ${signOutUrl("/notes")}'),
    )
    ..get('/cache', (_) => Response.text('cached').cachePublic(60))
    ..post('/cursor', (_) {
      final notes = Collection<Note>(
        'notes',
        fromJson: (j) => Note(j['title']),
        toJson: (n) => {'title': n.title},
      );
      notes.insert(Note('cursor'));
      notes.insert(Note('cursor'));
      String? cursor;
      var count = 0;
      do {
        final page = notes.query(
          where: Filter.eq('title', 'cursor'),
          limit: 1,
          cursor: cursor,
        );
        count += page.items.length;
        cursor = page.nextCursor;
      } while (cursor != null);
      return Response.text('$count');
    })
    ..post('/conflict', (_) {
      final d = dbInsert(collection: 'notes', data: {'title': 'original'});
      void update() => dbUpdate(
        collection: 'notes',
        id: d.id,
        data: {'title': 'updated'},
        expectedUpdatedAt: d.updatedAt,
      );
      update();
      try {
        update();
        return Response.text('missing conflict', status: 500);
      } on HostError catch (e) {
        return Response.text(e.code);
      }
    })
    ..post('/upload', (r) => Response.text(r.input.uploads.first.fileName))
    ..get('/live', (_) {
      final d = live(room: 'notes').directive!;
      return Response.text('${d["kind"]}:${d["room"]}');
    })
    ..get('/socket', (_) {
      final d = socket(rooms: ['notes']).directive!;
      return Response.text('${d["kind"]}:${d["room"][0]}');
    })
    ..get('/proxy', (_) {
      final d = proxy(
        url: 'https://example.invalid',
        body: utf8.encode(''),
        transform: 'transform',
      ).directive!;
      return Response.text('${d["kind"]}:${d["transform"]}');
    })
    ..get('/manifest', (_) {
      final item = description.menu!.first;
      return Response.text(
        [
          item['id'],
          item['path'],
          description.permissions!.first['id'],
          description.tools!.first['name'],
        ].join(':'),
      );
    })
    ..post('/quote', (r) {
      final q = quote(utf8.decode(r.body));
      return Response.text('${q.reference}:${q.amount}:${q.currency}');
    })
    ..post(
      '/confirm',
      (r) => Response.text(confirm(utf8.decode(r.body)).status.toString()),
    )
    ..post('/consumer', (r) => Response.text(consume(utf8.decode(r.body))))
    ..post('/job', (r) => Response.text(reminder(utf8.decode(r.body))))
    ..post('/cron', (r) => Response.text(tick(utf8.decode(r.body))))
    ..post('/timing-error', (_) async {
      final probe = StateError('probe');
      try {
        return await span<Response>('failure', () async {
          await Future<void>.value();
          throw probe;
        });
      } on StateError catch (error) {
        if (!identical(error, probe)) rethrow;
        return Response.text('caught');
      }
    })
    ..post(
      '/timing',
      (_) => span('notes.duration', () => Response.text('timed')),
    )
    ..post('/host/:module/:op', (r) {
      final module = r.params['module']!;
      final meta = decodeJson(utf8.decode(r.body)) as Json;
      final body =
          r.input.headers
              .where((h) => h.first.toLowerCase() == 'x-probe-body')
              .firstOrNull
              ?.last ??
          '';
      try {
        final reply = hostCall(
          module,
          r.params['op']!,
          meta,
          utf8.encode(body),
        );
        return Response.text(
          encodeJson({
            'result': module == 'ts_secrets'
                ? {'value': '[redacted]'}
                : reply.meta,
            'bytes': reply.body.length,
          }),
        );
      } on HostError catch (e) {
        return Response.text(encodeJson({'code': e.code}));
      }
    })
    ..run();
  onStart((event, _) {
    instance = event.instance.id;
    return const EventResult(ok: true);
  });
  onStop((event, _) {
    instance = null;
    return const EventResult(ok: true);
  });
  beforeUpload((_, _) => const HandleOutput(status: 200));
  handleTool((event, _) => AppCallCallResult(result: event.payload));
  describeManifest((_, _) => description);
  paymentQuote((event, _) => quote(event.reference));
  paymentConfirm((event, _) => confirm(event.receipt));
  onQueueMessage((event, _) {
    consume(event.payload as String);
    return const EventResult(ok: true);
  });
  onJob((event, _) {
    reminder(event.payload as String);
    return const EventResult(ok: true);
  });
  onCron((event, _) {
    tick(event.name);
    return const EventResult(ok: true);
  });
}

String? instance;
const description = DescribeManifestOutput(
  menu: [
    {
      'id': 'notes',
      'path': '/notes',
      'label': {'en': 'Notes', 'pt-BR': 'Notas'},
    },
  ],
  permissions: [
    {
      'id': 'read',
      'label': {'en': 'Read', 'pt-BR': 'Ler'},
    },
  ],
  tools: [
    {
      'name': 'lookup',
      'export': 'handle_tool',
      'description': {'en': 'Lookup', 'pt-BR': 'Consultar'},
      'input': {'type': 'object'},
    },
  ],
);
PaymentQuoteOutput quote(String reference) => PaymentQuoteOutput(
  reference: reference,
  amount: 125,
  currency: 'usd',
  title: 'Note',
);
PaymentConfirmOutput confirm(String receipt) =>
    PaymentConfirmOutput(status: receipt.isEmpty ? 400 : 200);
String consume(String value) => value.trim();
String reminder(String value) => value.trim();
String tick(String name) => name.trim();
