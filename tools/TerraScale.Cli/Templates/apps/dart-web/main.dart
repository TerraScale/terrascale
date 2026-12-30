import 'vendor/guest-dart/lib/terrascale.dart';

void main() {
  final notes = Collection<String>(
    'notes',
    fromJson: (data) => data['title'] as String,
    toJson: (title) => {'title': title},
  );

  Response home(Request request) {
    final items = notes.query(limit: 50).items.map(
      (note) => '<li>${escapeHtml(note.data)}</li>',
    );
    return Response.html('''
      <!doctype html><meta charset=utf-8><title>Notes</title>${autoUpdateScript(request)}<h1>Notes</h1>
      <form method=post><label>Title <input name=title required maxlength=120></label>
      <button>Add note</button></form><ul>${items.join()}</ul>
    ''');
  }

  App()
    ..get('/', home)
    ..post('/', (request) {
      final title = request.form('title') ?? '';
      if (title.isEmpty) return Response.text('Title required', status: 400);
      notes.insert(title);
      return home(request);
    })
    ..run();
}
