import 'dart:convert';

import '../lib/terrascale.dart';

EventResult record(String kind, String value) {
  dbInsert(collection: 'notes', data: {'kind': kind, 'value': value});
  return const EventResult(ok: true);
}

void main() {
  onQueueMessage((event, _) => record('queue', event.payload as String));
  onJob((event, _) => record('job', event.payload as String));
  onCron((event, _) => record('cron', event.name));
  App()
    ..post('/enqueue', (request) {
      final marker = utf8.decode(request.body);
      queuesSend(queue: 'inbox', payload: marker);
      jobsSchedule(export: 'on_job', payload: marker, delaySeconds: 1);
      return Response.text('scheduled');
    })
    ..get('/deliveries', (_) {
      final notes = dbQuery(collection: 'notes');
      return Response.text(
        notes.items
            .map((doc) => '${doc.data["kind"]}:${doc.data["value"]}')
            .join('\n'),
      );
    })
    ..run();
}
