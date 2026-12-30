part of 'terrascale.dart';

final class HandleInputUploadsItem {
  final String field;
  final String fileName;
  final String key;
  final String bucket;
  final int sizeBytes;
  final String sha256;
  final String contentType;
  const HandleInputUploadsItem({required this.field, required this.fileName, required this.key, required this.bucket, required this.sizeBytes, required this.sha256, required this.contentType});
  factory HandleInputUploadsItem.fromJson(Json data) => HandleInputUploadsItem(
    field: data["field"] as String,
    fileName: data["fileName"] as String,
    key: data["key"] as String,
    bucket: data["bucket"] as String,
    sizeBytes: data["sizeBytes"] as int,
    sha256: data["sha256"] as String,
    contentType: data["contentType"] as String
  );
  Json toJson() => {"field": field, "fileName": fileName, "key": key, "bucket": bucket, "sizeBytes": sizeBytes, "sha256": sha256, "contentType": contentType};
}

final class HandleInputInstance {
  final String id;
  final int? calls;
  final String? startedAt;
  final String? key;
  const HandleInputInstance({required this.id, this.calls, this.startedAt, this.key});
  factory HandleInputInstance.fromJson(Json data) => HandleInputInstance(
    id: data["id"] as String,
    calls: data["calls"] == null ? null : data["calls"] as int,
    startedAt: data["startedAt"] == null ? null : data["startedAt"] as String,
    key: data["key"] == null ? null : data["key"] as String
  );
  Json toJson() => {"id": id, if (calls != null) "calls": calls, if (startedAt != null) "startedAt": startedAt, if (key != null) "key": key};
}

final class HandleInput {
  final String id;
  final String method;
  final String path;
  final String query;
  final List<List<String>> headers;
  final Json cookies;
  final String host;
  final String scheme;
  final String mount;
  final String ip;
  final String app;
  final String version;
  final List<HandleInputUploadsItem> uploads;
  final Json fields;
  final String time;
  final Json sharedAssets;
  final AuthSessionResultUser? user;
  final AuthSessionResultTenant? tenant;
  final HandleInputInstance? instance;
  const HandleInput({required this.id, required this.method, required this.path, required this.query, required this.headers, required this.cookies, required this.host, required this.scheme, required this.mount, required this.ip, required this.app, required this.version, required this.uploads, required this.fields, required this.time, required this.sharedAssets, this.user, this.tenant, this.instance});
  factory HandleInput.fromJson(Json data) => HandleInput(
    id: data["id"] as String,
    method: data["method"] as String,
    path: data["path"] as String,
    query: data["query"] as String,
    headers: (data["headers"] as List).map((e) => (e as List).map((e) => e as String).toList()).toList(),
    cookies: data["cookies"] as Json,
    host: data["host"] as String,
    scheme: data["scheme"] as String,
    mount: data["mount"] as String,
    ip: data["ip"] as String,
    app: data["app"] as String,
    version: data["version"] as String,
    uploads: (data["uploads"] as List).map((e) => HandleInputUploadsItem.fromJson(e as Json)).toList(),
    fields: data["fields"] as Json,
    time: data["time"] as String,
    sharedAssets: data["sharedAssets"] as Json,
    user: data["user"] == null ? null : AuthSessionResultUser.fromJson(data["user"] as Json),
    tenant: data["tenant"] == null ? null : AuthSessionResultTenant.fromJson(data["tenant"] as Json),
    instance: data["instance"] == null ? null : HandleInputInstance.fromJson(data["instance"] as Json)
  );
  Json toJson() => {"id": id, "method": method, "path": path, "query": query, "headers": headers, "cookies": cookies, "host": host, "scheme": scheme, "mount": mount, "ip": ip, "app": app, "version": version, "uploads": uploads, "fields": fields, "time": time, "sharedAssets": sharedAssets, if (user != null) "user": user, if (tenant != null) "tenant": tenant, if (instance != null) "instance": instance};
}

final class HandleOutputCookiesItem {
  final String name;
  final String value;
  final String? path;
  final String? domain;
  final int? maxAge;
  final bool? httpOnly;
  final bool? secure;
  final String? sameSite;
  const HandleOutputCookiesItem({required this.name, required this.value, this.path, this.domain, this.maxAge, this.httpOnly, this.secure, this.sameSite});
  factory HandleOutputCookiesItem.fromJson(Json data) => HandleOutputCookiesItem(
    name: data["name"] as String,
    value: data["value"] as String,
    path: data["path"] == null ? null : data["path"] as String,
    domain: data["domain"] == null ? null : data["domain"] as String,
    maxAge: data["maxAge"] == null ? null : data["maxAge"] as int,
    httpOnly: data["httpOnly"] == null ? null : data["httpOnly"] as bool,
    secure: data["secure"] == null ? null : data["secure"] as bool,
    sameSite: data["sameSite"] == null ? null : data["sameSite"] as String
  );
  Json toJson() => {"name": name, "value": value, if (path != null) "path": path, if (domain != null) "domain": domain, if (maxAge != null) "maxAge": maxAge, if (httpOnly != null) "httpOnly": httpOnly, if (secure != null) "secure": secure, if (sameSite != null) "sameSite": sameSite};
}

final class HandleOutput {
  final int status;
  final List<List<String>>? headers;
  final List<HandleOutputCookiesItem>? cookies;
  final Json? directive;
  const HandleOutput({required this.status, this.headers, this.cookies, this.directive});
  factory HandleOutput.fromJson(Json data) => HandleOutput(
    status: data["status"] as int,
    headers: data["headers"] == null ? null : (data["headers"] as List).map((e) => (e as List).map((e) => e as String).toList()).toList(),
    cookies: data["cookies"] == null ? null : (data["cookies"] as List).map((e) => HandleOutputCookiesItem.fromJson(e as Json)).toList(),
    directive: data["directive"] == null ? null : data["directive"] as Json
  );
  Json toJson() => {"status": status, if (headers != null) "headers": headers, if (cookies != null) "cookies": cookies, if (directive != null) "directive": directive};
}

void handle(FutureOr<HandleOutput> Function(HandleInput, Uint8List) handler) => _register("handle", (meta, body) async => Output(await handler(HandleInput.fromJson(meta), body)));

final class BeforeUploadInput {
  final String id;
  final String method;
  final String path;
  final String query;
  final List<List<String>> headers;
  final Json cookies;
  final String host;
  final String scheme;
  final String mount;
  final String ip;
  final String app;
  final String version;
  final List<HandleInputUploadsItem> uploads;
  final Json fields;
  final String time;
  final Json sharedAssets;
  final AuthSessionResultUser? user;
  final AuthSessionResultTenant? tenant;
  final HandleInputInstance? instance;
  const BeforeUploadInput({required this.id, required this.method, required this.path, required this.query, required this.headers, required this.cookies, required this.host, required this.scheme, required this.mount, required this.ip, required this.app, required this.version, required this.uploads, required this.fields, required this.time, required this.sharedAssets, this.user, this.tenant, this.instance});
  factory BeforeUploadInput.fromJson(Json data) => BeforeUploadInput(
    id: data["id"] as String,
    method: data["method"] as String,
    path: data["path"] as String,
    query: data["query"] as String,
    headers: (data["headers"] as List).map((e) => (e as List).map((e) => e as String).toList()).toList(),
    cookies: data["cookies"] as Json,
    host: data["host"] as String,
    scheme: data["scheme"] as String,
    mount: data["mount"] as String,
    ip: data["ip"] as String,
    app: data["app"] as String,
    version: data["version"] as String,
    uploads: (data["uploads"] as List).map((e) => HandleInputUploadsItem.fromJson(e as Json)).toList(),
    fields: data["fields"] as Json,
    time: data["time"] as String,
    sharedAssets: data["sharedAssets"] as Json,
    user: data["user"] == null ? null : AuthSessionResultUser.fromJson(data["user"] as Json),
    tenant: data["tenant"] == null ? null : AuthSessionResultTenant.fromJson(data["tenant"] as Json),
    instance: data["instance"] == null ? null : HandleInputInstance.fromJson(data["instance"] as Json)
  );
  Json toJson() => {"id": id, "method": method, "path": path, "query": query, "headers": headers, "cookies": cookies, "host": host, "scheme": scheme, "mount": mount, "ip": ip, "app": app, "version": version, "uploads": uploads, "fields": fields, "time": time, "sharedAssets": sharedAssets, if (user != null) "user": user, if (tenant != null) "tenant": tenant, if (instance != null) "instance": instance};
}

void beforeUpload(FutureOr<HandleOutput> Function(BeforeUploadInput, Uint8List) handler) => _register("before_upload", (meta, body) async => Output(await handler(BeforeUploadInput.fromJson(meta), body)));

void onWsConnect(FutureOr<HandleOutput> Function(BeforeUploadInput, Uint8List) handler) => _register("on_ws_connect", (meta, body) async => Output(await handler(BeforeUploadInput.fromJson(meta), body)));

final class OnWsMessageInput {
  final String connection;
  final List<String> rooms;
  final Object? state;
  final bool binary;
  final AuthSessionResultUser? user;
  final AuthSessionResultTenant? tenant;
  final HandleInputInstance? instance;
  const OnWsMessageInput({required this.connection, required this.rooms, this.state, required this.binary, this.user, this.tenant, this.instance});
  factory OnWsMessageInput.fromJson(Json data) => OnWsMessageInput(
    connection: data["connection"] as String,
    rooms: (data["rooms"] as List).map((e) => e as String).toList(),
    state: data["state"] == null ? null : data["state"] as Object,
    binary: data["binary"] as bool,
    user: data["user"] == null ? null : AuthSessionResultUser.fromJson(data["user"] as Json),
    tenant: data["tenant"] == null ? null : AuthSessionResultTenant.fromJson(data["tenant"] as Json),
    instance: data["instance"] == null ? null : HandleInputInstance.fromJson(data["instance"] as Json)
  );
  Json toJson() => {"connection": connection, "rooms": rooms, if (state != null) "state": state, "binary": binary, if (user != null) "user": user, if (tenant != null) "tenant": tenant, if (instance != null) "instance": instance};
}

final class OnWsMessageOutput {
  final List<Json> actions;
  final Object? state;
  final List<int>? parts;
  const OnWsMessageOutput({required this.actions, this.state, this.parts});
  factory OnWsMessageOutput.fromJson(Json data) => OnWsMessageOutput(
    actions: (data["actions"] as List).map((e) => e as Json).toList(),
    state: data["state"] == null ? null : data["state"] as Object,
    parts: data["parts"] == null ? null : (data["parts"] as List).map((e) => e as int).toList()
  );
  Json toJson() => {"actions": actions, if (state != null) "state": state, if (parts != null) "parts": parts};
}

void onWsMessage(FutureOr<OnWsMessageOutput> Function(OnWsMessageInput, Uint8List) handler) => _register("on_ws_message", (meta, body) async => Output(await handler(OnWsMessageInput.fromJson(meta), body)));

final class OnWsCloseInput {
  final String connection;
  final List<String> rooms;
  final Object? state;
  final int code;
  final HandleInputInstance? instance;
  const OnWsCloseInput({required this.connection, required this.rooms, this.state, required this.code, this.instance});
  factory OnWsCloseInput.fromJson(Json data) => OnWsCloseInput(
    connection: data["connection"] as String,
    rooms: (data["rooms"] as List).map((e) => e as String).toList(),
    state: data["state"] == null ? null : data["state"] as Object,
    code: data["code"] as int,
    instance: data["instance"] == null ? null : HandleInputInstance.fromJson(data["instance"] as Json)
  );
  Json toJson() => {"connection": connection, "rooms": rooms, if (state != null) "state": state, "code": code, if (instance != null) "instance": instance};
}

final class OnWsCloseOutput {
  final List<Json>? actions;
  final Object? state;
  final List<int>? parts;
  const OnWsCloseOutput({this.actions, this.state, this.parts});
  factory OnWsCloseOutput.fromJson(Json data) => OnWsCloseOutput(
    actions: data["actions"] == null ? null : (data["actions"] as List).map((e) => e as Json).toList(),
    state: data["state"] == null ? null : data["state"] as Object,
    parts: data["parts"] == null ? null : (data["parts"] as List).map((e) => e as int).toList()
  );
  Json toJson() => {if (actions != null) "actions": actions, if (state != null) "state": state, if (parts != null) "parts": parts};
}

void onWsClose(FutureOr<OnWsCloseOutput> Function(OnWsCloseInput, Uint8List) handler) => _register("on_ws_close", (meta, body) async => Output(await handler(OnWsCloseInput.fromJson(meta), body)));

final class RenderInputChangesItem {
  final String database;
  final String collection;
  final String id;
  final String op;
  const RenderInputChangesItem({required this.database, required this.collection, required this.id, required this.op});
  factory RenderInputChangesItem.fromJson(Json data) => RenderInputChangesItem(
    database: data["database"] as String,
    collection: data["collection"] as String,
    id: data["id"] as String,
    op: data["op"] as String
  );
  Json toJson() => {"database": database, "collection": collection, "id": id, "op": op};
}

final class RenderInputMessage {
  final String event;
  final Object? data;
  const RenderInputMessage({required this.event, this.data});
  factory RenderInputMessage.fromJson(Json data) => RenderInputMessage(
    event: data["event"] as String,
    data: data["data"] == null ? null : data["data"] as Object
  );
  Json toJson() => {"event": event, if (data != null) "data": data};
}

final class RenderInput {
  final String event;
  final List<RenderInputChangesItem>? changes;
  final RenderInputMessage? message;
  final Object? state;
  final String path;
  final String query;
  final String version;
  final AuthSessionResultUser? user;
  final AuthSessionResultTenant? tenant;
  final HandleInputInstance? instance;
  final String? room;
  const RenderInput({required this.event, this.changes, this.message, this.state, required this.path, required this.query, required this.version, this.user, this.tenant, this.instance, this.room});
  factory RenderInput.fromJson(Json data) => RenderInput(
    event: data["event"] as String,
    changes: data["changes"] == null ? null : (data["changes"] as List).map((e) => RenderInputChangesItem.fromJson(e as Json)).toList(),
    message: data["message"] == null ? null : RenderInputMessage.fromJson(data["message"] as Json),
    state: data["state"] == null ? null : data["state"] as Object,
    path: data["path"] as String,
    query: data["query"] as String,
    version: data["version"] as String,
    user: data["user"] == null ? null : AuthSessionResultUser.fromJson(data["user"] as Json),
    tenant: data["tenant"] == null ? null : AuthSessionResultTenant.fromJson(data["tenant"] as Json),
    instance: data["instance"] == null ? null : HandleInputInstance.fromJson(data["instance"] as Json),
    room: data["room"] == null ? null : data["room"] as String
  );
  Json toJson() => {"event": event, if (changes != null) "changes": changes, if (message != null) "message": message, if (state != null) "state": state, "path": path, "query": query, "version": version, if (user != null) "user": user, if (tenant != null) "tenant": tenant, if (instance != null) "instance": instance, if (room != null) "room": room};
}

final class RenderOutput {
  final List<Json> events;
  final Object? state;
  const RenderOutput({required this.events, this.state});
  factory RenderOutput.fromJson(Json data) => RenderOutput(
    events: (data["events"] as List).map((e) => e as Json).toList(),
    state: data["state"] == null ? null : data["state"] as Object
  );
  Json toJson() => {"events": events, if (state != null) "state": state};
}

void render(FutureOr<RenderOutput> Function(RenderInput, Uint8List) handler) => _register("render", (meta, body) async => Output(await handler(RenderInput.fromJson(meta), body)));

final class TransformInput {
  final String event;
  final String data;
  final int index;
  final Object? state;
  final HandleInputInstance? instance;
  const TransformInput({required this.event, required this.data, required this.index, this.state, this.instance});
  factory TransformInput.fromJson(Json data) => TransformInput(
    event: data["event"] as String,
    data: data["data"] as String,
    index: data["index"] as int,
    state: data["state"] == null ? null : data["state"] as Object,
    instance: data["instance"] == null ? null : HandleInputInstance.fromJson(data["instance"] as Json)
  );
  Json toJson() => {"event": event, "data": data, "index": index, if (state != null) "state": state, if (instance != null) "instance": instance};
}

final class TransformOutput {
  final List<Json> events;
  final Object? state;
  final bool? done;
  const TransformOutput({required this.events, this.state, this.done});
  factory TransformOutput.fromJson(Json data) => TransformOutput(
    events: (data["events"] as List).map((e) => e as Json).toList(),
    state: data["state"] == null ? null : data["state"] as Object,
    done: data["done"] == null ? null : data["done"] as bool
  );
  Json toJson() => {"events": events, if (state != null) "state": state, if (done != null) "done": done};
}

void transform(FutureOr<TransformOutput> Function(TransformInput, Uint8List) handler) => _register("transform", (meta, body) async => Output(await handler(TransformInput.fromJson(meta), body)));

final class OnQueueMessageInput {
  final String queue;
  final String id;
  final int attempt;
  final Object? payload;
  final HandleInputInstance? instance;
  final AuthSessionResultTenant? tenant;
  const OnQueueMessageInput({required this.queue, required this.id, required this.attempt, this.payload, this.instance, this.tenant});
  factory OnQueueMessageInput.fromJson(Json data) => OnQueueMessageInput(
    queue: data["queue"] as String,
    id: data["id"] as String,
    attempt: data["attempt"] as int,
    payload: data["payload"] == null ? null : data["payload"] as Object,
    instance: data["instance"] == null ? null : HandleInputInstance.fromJson(data["instance"] as Json),
    tenant: data["tenant"] == null ? null : AuthSessionResultTenant.fromJson(data["tenant"] as Json)
  );
  Json toJson() => {"queue": queue, "id": id, "attempt": attempt, if (payload != null) "payload": payload, if (instance != null) "instance": instance, if (tenant != null) "tenant": tenant};
}

final class EventResult {
  final bool? ok;
  const EventResult({this.ok});
  factory EventResult.fromJson(Json data) => EventResult(
    ok: data["ok"] == null ? null : data["ok"] as bool
  );
  Json toJson() => {if (ok != null) "ok": ok};
}

void onQueueMessage(FutureOr<EventResult> Function(OnQueueMessageInput, Uint8List) handler) => _register("on_queue_message", (meta, body) async => Output(await handler(OnQueueMessageInput.fromJson(meta), body)));

final class OnJobInput {
  final String id;
  final String export;
  final int attempt;
  final Object? payload;
  final String dueAt;
  final HandleInputInstance? instance;
  final AuthSessionResultTenant? tenant;
  const OnJobInput({required this.id, required this.export, required this.attempt, this.payload, required this.dueAt, this.instance, this.tenant});
  factory OnJobInput.fromJson(Json data) => OnJobInput(
    id: data["id"] as String,
    export: data["export"] as String,
    attempt: data["attempt"] as int,
    payload: data["payload"] == null ? null : data["payload"] as Object,
    dueAt: data["dueAt"] as String,
    instance: data["instance"] == null ? null : HandleInputInstance.fromJson(data["instance"] as Json),
    tenant: data["tenant"] == null ? null : AuthSessionResultTenant.fromJson(data["tenant"] as Json)
  );
  Json toJson() => {"id": id, "export": export, "attempt": attempt, if (payload != null) "payload": payload, "dueAt": dueAt, if (instance != null) "instance": instance, if (tenant != null) "tenant": tenant};
}

void onJob(FutureOr<EventResult> Function(OnJobInput, Uint8List) handler) => _register("on_job", (meta, body) async => Output(await handler(OnJobInput.fromJson(meta), body)));

final class OnCronInput {
  final String name;
  final String scheduledAt;
  final int attempt;
  final AuthSessionResultTenant? tenant;
  final HandleInputInstance? instance;
  const OnCronInput({required this.name, required this.scheduledAt, required this.attempt, this.tenant, this.instance});
  factory OnCronInput.fromJson(Json data) => OnCronInput(
    name: data["name"] as String,
    scheduledAt: data["scheduledAt"] as String,
    attempt: data["attempt"] as int,
    tenant: data["tenant"] == null ? null : AuthSessionResultTenant.fromJson(data["tenant"] as Json),
    instance: data["instance"] == null ? null : HandleInputInstance.fromJson(data["instance"] as Json)
  );
  Json toJson() => {"name": name, "scheduledAt": scheduledAt, "attempt": attempt, if (tenant != null) "tenant": tenant, if (instance != null) "instance": instance};
}

void onCron(FutureOr<EventResult> Function(OnCronInput, Uint8List) handler) => _register("on_cron", (meta, body) async => Output(await handler(OnCronInput.fromJson(meta), body)));

final class OnStartInput {
  final AuthSessionResultTenant? tenant;
  final String version;
  final HandleInputInstance instance;
  const OnStartInput({this.tenant, required this.version, required this.instance});
  factory OnStartInput.fromJson(Json data) => OnStartInput(
    tenant: data["tenant"] == null ? null : AuthSessionResultTenant.fromJson(data["tenant"] as Json),
    version: data["version"] as String,
    instance: HandleInputInstance.fromJson(data["instance"] as Json)
  );
  Json toJson() => {if (tenant != null) "tenant": tenant, "version": version, "instance": instance};
}

void onStart(FutureOr<EventResult> Function(OnStartInput, Uint8List) handler) => _register("on_start", (meta, body) async => Output(await handler(OnStartInput.fromJson(meta), body)));

final class OnStopInput {
  final String reason;
  const OnStopInput({required this.reason});
  factory OnStopInput.fromJson(Json data) => OnStopInput(
    reason: data["reason"] as String
  );
  Json toJson() => {"reason": reason};
}

void onStop(FutureOr<EventResult> Function(OnStopInput, Uint8List) handler) => _register("on_stop", (meta, body) async => Output(await handler(OnStopInput.fromJson(meta), body)));

final class PaymentQuoteInput {
  final String reference;
  final String page;
  final AuthSessionResultUser? user;
  final AuthSessionResultTenant? tenant;
  final HandleInputInstance? instance;
  const PaymentQuoteInput({required this.reference, required this.page, this.user, this.tenant, this.instance});
  factory PaymentQuoteInput.fromJson(Json data) => PaymentQuoteInput(
    reference: data["reference"] as String,
    page: data["page"] as String,
    user: data["user"] == null ? null : AuthSessionResultUser.fromJson(data["user"] as Json),
    tenant: data["tenant"] == null ? null : AuthSessionResultTenant.fromJson(data["tenant"] as Json),
    instance: data["instance"] == null ? null : HandleInputInstance.fromJson(data["instance"] as Json)
  );
  Json toJson() => {"reference": reference, "page": page, if (user != null) "user": user, if (tenant != null) "tenant": tenant, if (instance != null) "instance": instance};
}

final class PaymentQuoteOutput {
  final String reference;
  final int amount;
  final String currency;
  final String title;
  final String? language;
  final int? status;
  const PaymentQuoteOutput({required this.reference, required this.amount, required this.currency, required this.title, this.language, this.status});
  factory PaymentQuoteOutput.fromJson(Json data) => PaymentQuoteOutput(
    reference: data["reference"] as String,
    amount: data["amount"] as int,
    currency: data["currency"] as String,
    title: data["title"] as String,
    language: data["language"] == null ? null : data["language"] as String,
    status: data["status"] == null ? null : data["status"] as int
  );
  Json toJson() => {"reference": reference, "amount": amount, "currency": currency, "title": title, if (language != null) "language": language, if (status != null) "status": status};
}

void paymentQuote(FutureOr<PaymentQuoteOutput> Function(PaymentQuoteInput, Uint8List) handler) => _register("payment_quote", (meta, body) async => Output(await handler(PaymentQuoteInput.fromJson(meta), body)));

final class PaymentConfirmInput {
  final String reference;
  final String receipt;
  final int amount;
  final String currency;
  final String mode;
  final String userId;
  final String page;
  final String invocationId;
  final HandleInputInstance? instance;
  final AuthSessionResultTenant? tenant;
  const PaymentConfirmInput({required this.reference, required this.receipt, required this.amount, required this.currency, required this.mode, required this.userId, required this.page, required this.invocationId, this.instance, this.tenant});
  factory PaymentConfirmInput.fromJson(Json data) => PaymentConfirmInput(
    reference: data["reference"] as String,
    receipt: data["receipt"] as String,
    amount: data["amount"] as int,
    currency: data["currency"] as String,
    mode: data["mode"] as String,
    userId: data["userId"] as String,
    page: data["page"] as String,
    invocationId: data["invocationId"] as String,
    instance: data["instance"] == null ? null : HandleInputInstance.fromJson(data["instance"] as Json),
    tenant: data["tenant"] == null ? null : AuthSessionResultTenant.fromJson(data["tenant"] as Json)
  );
  Json toJson() => {"reference": reference, "receipt": receipt, "amount": amount, "currency": currency, "mode": mode, "userId": userId, "page": page, "invocationId": invocationId, if (instance != null) "instance": instance, if (tenant != null) "tenant": tenant};
}

final class PaymentConfirmOutput {
  final int status;
  final String? reference;
  final String? receipt;
  final int? amount;
  final String? currency;
  const PaymentConfirmOutput({required this.status, this.reference, this.receipt, this.amount, this.currency});
  factory PaymentConfirmOutput.fromJson(Json data) => PaymentConfirmOutput(
    status: data["status"] as int,
    reference: data["reference"] == null ? null : data["reference"] as String,
    receipt: data["receipt"] == null ? null : data["receipt"] as String,
    amount: data["amount"] == null ? null : data["amount"] as int,
    currency: data["currency"] == null ? null : data["currency"] as String
  );
  Json toJson() => {"status": status, if (reference != null) "reference": reference, if (receipt != null) "receipt": receipt, if (amount != null) "amount": amount, if (currency != null) "currency": currency};
}

void paymentConfirm(FutureOr<PaymentConfirmOutput> Function(PaymentConfirmInput, Uint8List) handler) => _register("payment_confirm", (meta, body) async => Output(await handler(PaymentConfirmInput.fromJson(meta), body)));

final class DescribeManifestInput {
  final HandleInputInstance? instance;
  const DescribeManifestInput({this.instance});
  factory DescribeManifestInput.fromJson(Json data) => DescribeManifestInput(
    instance: data["instance"] == null ? null : HandleInputInstance.fromJson(data["instance"] as Json)
  );
  Json toJson() => {if (instance != null) "instance": instance};
}

final class DescribeManifestOutput {
  final List<Json>? menu;
  final List<Json>? permissions;
  final List<Json>? tools;
  const DescribeManifestOutput({this.menu, this.permissions, this.tools});
  factory DescribeManifestOutput.fromJson(Json data) => DescribeManifestOutput(
    menu: data["menu"] == null ? null : (data["menu"] as List).map((e) => e as Json).toList(),
    permissions: data["permissions"] == null ? null : (data["permissions"] as List).map((e) => e as Json).toList(),
    tools: data["tools"] == null ? null : (data["tools"] as List).map((e) => e as Json).toList()
  );
  Json toJson() => {if (menu != null) "menu": menu, if (permissions != null) "permissions": permissions, if (tools != null) "tools": tools};
}

void describeManifest(FutureOr<DescribeManifestOutput> Function(DescribeManifestInput, Uint8List) handler) => _register("describe_manifest", (meta, body) async => Output(await handler(DescribeManifestInput.fromJson(meta), body)));

final class HandleToolInputCaller {
  final String app;
  const HandleToolInputCaller({required this.app});
  factory HandleToolInputCaller.fromJson(Json data) => HandleToolInputCaller(
    app: data["app"] as String
  );
  Json toJson() => {"app": app};
}

final class HandleToolInput {
  final Object? payload;
  final HandleToolInputCaller caller;
  final AuthSessionResultUser? user;
  final AuthSessionResultTenant? tenant;
  final HandleInputInstance? instance;
  const HandleToolInput({this.payload, required this.caller, this.user, this.tenant, this.instance});
  factory HandleToolInput.fromJson(Json data) => HandleToolInput(
    payload: data["payload"] == null ? null : data["payload"] as Object,
    caller: HandleToolInputCaller.fromJson(data["caller"] as Json),
    user: data["user"] == null ? null : AuthSessionResultUser.fromJson(data["user"] as Json),
    tenant: data["tenant"] == null ? null : AuthSessionResultTenant.fromJson(data["tenant"] as Json),
    instance: data["instance"] == null ? null : HandleInputInstance.fromJson(data["instance"] as Json)
  );
  Json toJson() => {if (payload != null) "payload": payload, "caller": caller, if (user != null) "user": user, if (tenant != null) "tenant": tenant, if (instance != null) "instance": instance};
}

void handleTool(FutureOr<AppCallCallResult> Function(HandleToolInput, Uint8List) handler) => _register("handle_tool", (meta, body) async => Output(await handler(HandleToolInput.fromJson(meta), body)));
