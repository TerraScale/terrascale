import 'dart:async';
import 'dart:convert';
import 'dart:math';
import 'dart:js_interop';
import 'dart:typed_data';

part 'numbers.dart';
part 'db.dart';
part 'files.dart';
part 'queues.dart';
part 'jobs.dart';
part 'auth.dart';
part 'secrets.dart';
part 'httpFetch.dart';
part 'crypto.dart';
part 'realtime.dart';
part 'log.dart';
part 'appCall.dart';
part 'telemetry.dart';
part 'events.dart';

typedef Json = Map<String, dynamic>;

@JS('tsCall')
external JSArray<JSAny> _host(
  JSString module,
  JSString meta,
  JSUint8Array body,
);
@JS('tsOutput')
external void _output(JSString meta, JSUint8Array body);
@JS('tsRegister')
external void _bind(JSString name, JSFunction handler);

final class Binary<T> {
  final T meta;
  final Uint8List body;
  const Binary(this.meta, this.body);
}

final class HostError implements Exception {
  final String code;
  final String message;
  final bool retryable;
  const HostError(this.code, this.message, this.retryable);
  @override
  String toString() => '$code: $message';
}

Binary<Object?> hostCall(
  String module,
  String op,
  Json fields, [
  Uint8List? body,
]) {
  final frame = _host(
    module.toJS,
    encodeJson({...fields, 'op': op}).toJS,
    (body ?? Uint8List(0)).toJS,
  ).toDart;
  final meta = decodeJson((frame[0] as JSString).toDart) as Json;
  if (meta['ok'] != true) {
    final e = meta['error'] as Json;
    throw HostError(e['code'], e['message'], e['retryable'] == true);
  }
  return Binary(meta['result'], (frame[1] as JSUint8Array).toDart);
}

final class Output {
  final Object meta;
  final Uint8List? body;
  const Output(this.meta, [this.body]);
}

void _register(
  String name,
  FutureOr<Output> Function(Json, Uint8List) handler,
) {
  Future<JSNumber> invoke(JSString text, JSUint8Array body) async {
    final meta = decodeJson(text.toDart) as Json;
    if (meta.containsKey('path'))
      meta.putIfAbsent('sharedAssets', () => <String, dynamic>{});
    final result = await handler(meta, body.toDart);
    _output(encodeJson(result.meta).toJS, (result.body ?? Uint8List(0)).toJS);
    return 0.toJS;
  }

  _bind(
    name.toJS,
    ((JSString text, JSUint8Array body) => invoke(text, body).toJS).toJS,
  );
}

String signInUrl([String page = '/']) =>
    '/_auth/login?page=${Uri.encodeComponent(page)}';
String signOutUrl([String page = '/']) =>
    '/_auth/logout?page=${Uri.encodeComponent(page)}';
String autoUpdateScript(Request request, {int? idle, int? every, String? nonce}) {
  final mount = request.input.mount.replaceFirst(RegExp(r'/+$'), '');
  var tag = '<script defer src="${escapeHtml(mount)}/_ts/u.js"';
  if (idle != null) tag += ' data-idle="$idle"';
  if (every != null) tag += ' data-every="$every"';
  if (nonce != null) tag += ' nonce="${escapeHtml(nonce)}"';
  return '$tag></script>';
}

String escapeHtml(String value) => const HtmlEscape().convert(value);

final class Response {
  final Uint8List body;
  final int status;
  final List<List<String>> headers;
  final List<HandleOutputCookiesItem> cookies;
  final Json? directive;
  const Response(
    this.body, {
    this.status = 200,
    this.headers = const [],
    this.cookies = const [],
    this.directive,
  });
  factory Response.text(String text, {int status = 200}) => Response(
    utf8.encode(text),
    status: status,
    headers: const [
      ['content-type', 'text/plain; charset=utf-8'],
    ],
  );
  factory Response.html(String html) => Response(
    utf8.encode(html),
    headers: const [
      ['content-type', 'text/html; charset=utf-8'],
    ],
  );
  Output _encode() => Output(
    HandleOutput(
      status: status,
      headers: headers,
      cookies: cookies,
      directive: directive,
    ),
    body,
  );
}

final class _Unauthorized implements Exception {}

final class Request {
  final HandleInput input;
  final Uint8List body;
  final Map<String, String> params;
  Request(this.input, this.body, this.params);
  AuthSessionResultUser? get user => input.user;
  AuthSessionResultTenant? get tenant => input.tenant;
  AuthSessionResultUser requireUser() => user ?? (throw _Unauthorized());
  String? cookie(String name) => input.cookies[name];
  String? field(String name) => input.fields[name];
  String asset(String file) =>
      '${input.mount.replaceFirst(RegExp(r"/+$"), "")}/${file.replaceFirst(RegExp(r"^/+"), "")}';
  String? sharedAsset(String bundle, String file) {
    final base = input.sharedAssets[bundle] as String?;
    if (base == null || file.isEmpty || file.contains('..')) return null;
    return '${base.replaceFirst(RegExp(r"/+$"), "")}/${file.replaceFirst(RegExp(r"^/+"), "")}';
  }
}

typedef Handler = FutureOr<Response> Function(Request);

final class App {
  final _routes = <(String, List<String>, Handler)>[];
  void route(String method, String path, Handler handler) =>
      _routes.add((method, path.split('/'), handler));
  void get(String path, Handler handler) => route('GET', path, handler);
  void post(String path, Handler handler) => route('POST', path, handler);
  void run() {
    _register('handle', (meta, body) async {
      final input = HandleInput.fromJson(meta);
      final parts = input.path.split('/');
      routes:
      for (final (method, pattern, handler) in _routes) {
        if (method != input.method || parts.length != pattern.length) continue;
        final params = <String, String>{};
        for (var i = 0; i < parts.length; i++) {
          if (pattern[i].startsWith(':')) {
            params[pattern[i].substring(1)] = parts[i];
          } else if (pattern[i] != parts[i]) {
            continue routes;
          }
        }
        try {
          return (await handler(Request(input, body, params)))._encode();
        } on _Unauthorized {
          return Response.text('unauthorized', status: 401)._encode();
        }
      }
      return Response.text('not found', status: 404)._encode();
    });
  }
}

final class Filter {
  final Json json;
  const Filter._(this.json);
  Filter.compare(String field, String op, Object? value)
    : json = {'op': op, 'field': field, 'value': value};
  Filter.eq(String field, Object? value) : this.compare(field, 'eq', value);
  Filter.gt(String field, num value) : this.compare(field, 'gt', value);
  Filter.lt(String field, num value) : this.compare(field, 'lt', value);
  Filter and(Filter other) => Filter._({
    'op': 'and',
    'children': [json, other.json],
  });
  Filter or(Filter other) => Filter._({
    'op': 'or',
    'children': [json, other.json],
  });
}

final class Document<T> {
  final String id, createdAt, updatedAt;
  final T data;
  const Document(this.id, this.createdAt, this.updatedAt, this.data);
}

final class Page<T> {
  final List<Document<T>> items;
  final String? nextCursor;
  final int? total;
  const Page(this.items, this.nextCursor, this.total);
}

final class Collection<T> {
  final String name, database;
  final T Function(Json) fromJson;
  final Json Function(T) toJson;
  const Collection(
    this.name, {
    required this.fromJson,
    required this.toJson,
    this.database = 'main',
  });
  Document<T> _doc(DbInsertResult d) =>
      Document(d.id, d.createdAt, d.updatedAt, fromJson(d.data));
  Document<T>? _nullable(DbInsertResult? d) => d == null ? null : _doc(d);
  Document<T>? get(String id) =>
      _nullable(dbGet(collection: name, database: database, id: id));
  List<Document<T>?> getMany(List<String> ids) => dbGetMany(
    collection: name,
    database: database,
    ids: ids,
  ).map(_nullable).toList();
  Document<T> insert(T value, {String? id}) => _doc(
    dbInsert(collection: name, database: database, id: id, data: toJson(value)),
  );
  Document<T> upsert(String id, T value, {String? expectedUpdatedAt}) => _doc(
    dbUpsert(
      collection: name,
      database: database,
      id: id,
      data: toJson(value),
      expectedUpdatedAt: expectedUpdatedAt,
    ),
  );
  Document<T> update(String id, Json patch, {String? expectedUpdatedAt}) =>
      _doc(
        dbUpdate(
          collection: name,
          database: database,
          id: id,
          data: patch,
          expectedUpdatedAt: expectedUpdatedAt,
        ),
      );
  bool delete(String id, {String? expectedUpdatedAt}) => dbDelete(
    collection: name,
    database: database,
    id: id,
    expectedUpdatedAt: expectedUpdatedAt,
  ).deleted;
  Page<T> query({Filter? where, int? limit, String? cursor}) {
    final page = dbQuery(
      database: database,
      collection: name,
      where: where?.json,
      limit: limit,
      cursor: cursor,
    );
    return Page(page.items.map(_doc).toList(), page.nextCursor, page.total);
  }
}

extension PageCache on Response {
  Response cachePublic(int seconds, {List<String> tags = const []}) {
    RangeError.checkNotNegative(seconds);
    return Response(
      body,
      status: status,
      cookies: cookies,
      directive: directive,
      headers: [
        ...headers,
        ['Cache-Control', 'public, s-maxage=$seconds'],
        if (tags.isNotEmpty) ['X-TS-Cache-Tags', tags.join(',')],
      ],
    );
  }
}

Response live({
  required String room,
  String render = 'render',
  Json? state,
  String? html,
}) => Response(
  Uint8List(0),
  directive: {
    'kind': 'live',
    'room': room,
    'render': render,
    if (state != null) 'state': state,
    if (html != null) 'html': html,
  },
);
Response socket({List<String> rooms = const []}) =>
    Response(Uint8List(0), directive: {'kind': 'socket', 'room': rooms});
Response proxy({
  required String url,
  required Uint8List body,
  Map<String, String> secretHeaders = const {},
  String? transform,
}) => Response(
  body,
  directive: {
    'kind': 'proxy',
    'url': url,
    'method': 'POST',
    'secretHeaders': secretHeaders.entries
        .map((e) => [e.key, e.value])
        .toList(),
    if (transform != null) 'transform': transform,
  },
);
Json elementsEvent(String html, {String? selector}) => {
  'type': 'elements',
  'html': html,
  if (selector != null) 'selector': selector,
};
Json signalsEvent(Json signals) => {'type': 'signals', 'signals': signals};

Future<T> span<T>(String name, FutureOr<T> Function() block) async {
  final start = Stopwatch()..start();
  var failed = true;
  try {
    final result = await block();
    failed = false;
    return result;
  } finally {
    try {
      final us = start.elapsedMicroseconds;
      telemetrySpan(
        name: name,
        startAgoUs: us,
        durationUs: us,
        attributes: failed ? {'error': 'true'} : null,
      );
    } catch (_) {}
  }
}

void serveBytes(Uint8List Function(Uint8List) handler) {
  JSNumber invoke(JSString meta, JSUint8Array body) {
    _output('{"status":200}'.toJS, handler(body.toDart).toJS);
    return 0.toJS;
  }

  _bind('handle'.toJS, invoke.toJS);
}

extension FormFields on Request {
  String? form(String name) {
    final value = field(name);
    if (value != null) return value;
    if (!input.headers.any(
      (h) =>
          h.first.toLowerCase() == 'content-type' &&
          h.last.startsWith('application/x-www-form-urlencoded'),
    ))
      return null;
    return Uri.splitQueryString(utf8.decode(body))[name];
  }
}
