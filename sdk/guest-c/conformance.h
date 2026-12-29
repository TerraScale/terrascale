#pragma once
#include "terrascale.h"
#ifdef __cplusplus
#define CLIENT(name) terra::name
#define AUTO auto
#else
#define CLIENT(name) ts_##name
#define AUTO __auto_type
#endif
static const ts_str empty_str = {NULL, 0};
static ts_response metadata(ts_str value) {
  return TS_INIT(ts_response){value, empty_str};
}
static ts_str note(ts_str title) {
  ts_field field = {TS("title"), ts_quote(title)};
  return ts_object(&field, 1);
}
static ts_response record_delivery(ts_str title) {
  AUTO result = CLIENT(db_insert)(TS_INIT(ts_db_insert_args){
      .collection = TS("notes"), .data = note(title)});
  return metadata(result.response.ok ? TS("{}") : empty_str);
}
static ts_str consume(ts_on_queue_message_input e) {
  return ts_text(e.payload);
}
static ts_str run_job(ts_on_job_input e) { return ts_text(e.payload); }
static ts_str run_cron(ts_on_cron_input e) { return e.name; }
static ts_response queue_handler(ts_request r) {
  return record_delivery(consume(ts_on_queue_message_input_read(r.meta)));
}
static ts_response job_handler(ts_request r) {
  return record_delivery(run_job(ts_on_job_input_read(r.meta)));
}
static ts_response cron_handler(ts_request r) {
  return record_delivery(run_cron(ts_on_cron_input_read(r.meta)));
}
static ts_response connect_room(ts_request r) {
  (void)r;
  ts_str room = ts_quote(TS("notes"));
  return ts_socket(ts_array(&room, 1), empty_str);
}
static ts_response broadcast(ts_request r) {
  ts_str action = ts_action(TS("broadcast"), TS("notes"), r.body);
  return metadata(ts_on_ws_message_output_write(TS_INIT(
      ts_on_ws_message_output){ts_array(&action, 1), empty_str, empty_str}));
}
static ts_response tool_handler(ts_request r) {
  return metadata(ts_handle_tool_output_write(TS_INIT(ts_handle_tool_output){
      ts_raw(ts_handle_tool_input_read(r.meta).payload)}));
}
static ts_response allow_upload(ts_request r) {
  (void)r;
  return ts_plain(200, TS("ok"));
}
TS_EXPORT(on_queue_message, queue_handler)
TS_EXPORT(on_job, job_handler)
TS_EXPORT(on_cron, cron_handler)
TS_EXPORT(on_ws_connect, connect_room)
TS_EXPORT(on_ws_message, broadcast)
TS_EXPORT(handle_tool, tool_handler)
TS_EXPORT(before_upload, allow_upload)
static char instance_id[128];
static size_t instance_len;
static ts_response start_instance(ts_request r) {
  ts_str id =
      ts_text(ts_get(ts_on_start_input_read(r.meta).instance, TS("id")));
  if (id.len > sizeof instance_id)
    return metadata(empty_str);
  instance_len = id.len;
  for (size_t i = 0; i < id.len; i++)
    instance_id[i] = id.ptr[i];
  return metadata(TS("{}"));
}
static ts_response stop_instance(ts_request r) {
  (void)r;
  instance_len = 0;
  return metadata(TS("{}"));
}
static ts_describe_manifest_output description(void) {
  ts_str label = TS("{\"pt-BR\":\"Notas\",\"en\":\"Notes\"}");
  ts_field menu[] = {{TS("id"), ts_quote(TS("notes"))},
                     {TS("path"), ts_quote(TS("/notes"))},
                     {TS("label"), label}};
  ts_field permission[] = {
      {TS("id"), ts_quote(TS("read"))},
      {TS("label"), TS("{\"pt-BR\":\"Ler\",\"en\":\"Read\"}")}};
  ts_field tool[] = {{TS("name"), ts_quote(TS("lookup"))},
                     {TS("export"), ts_quote(TS("handle_tool"))},
                     {TS("description"), label},
                     {TS("input"), TS("{\"type\":\"object\"}")}};
  ts_str m = ts_object(menu, 3), p = ts_object(permission, 2),
         t = ts_object(tool, 4);
  return TS_INIT(ts_describe_manifest_output){ts_array(&m, 1), ts_array(&p, 1),
                                              ts_array(&t, 1)};
}
static ts_response describe(ts_request r) {
  (void)r;
  return metadata(ts_describe_manifest_output_write(description()));
}
static ts_payment_quote_output quote(ts_str reference) {
  return TS_INIT(ts_payment_quote_output){reference, TS_NUM(125), TS("usd"),
                                          TS("Note"), empty_str, TS_NUM(200)};
}
static ts_payment_confirm_output confirm(ts_str receipt) {
  return TS_INIT(ts_payment_confirm_output){TS_NUM(receipt.len ? 200 : 400),empty_str,empty_str,{0,false},empty_str};
}
static ts_response payment_quote_handler(ts_request r) {
  return metadata(ts_payment_quote_output_write(
      quote(ts_payment_quote_input_read(r.meta).reference)));
}
static ts_response payment_confirm_handler(ts_request r) {
  return metadata(ts_payment_confirm_output_write(
      confirm(ts_payment_confirm_input_read(r.meta).receipt)));
}
TS_EXPORT(on_start, start_instance)
TS_EXPORT(on_stop, stop_instance)
TS_EXPORT(describe_manifest, describe)
TS_EXPORT(payment_quote, payment_quote_handler)
TS_EXPORT(payment_confirm, payment_confirm_handler)
static ts_response probe(ts_request r, ts_str module, ts_str op) {
  if (!ts_equal(ts_text(ts_get(ts_parse(r.body), TS("op"))), op))
    return ts_plain(400, TS("invalid operation"));
  ts_host host = NULL;
#define MATCH(m)                                                               \
  if (ts_equal(module, TS(#m)))                                                \
  host = ts_import_##m
  MATCH(ts_db);
  MATCH(ts_files);
  MATCH(ts_queues);
  MATCH(ts_jobs);
  MATCH(ts_auth);
  MATCH(ts_http_fetch);
  MATCH(ts_secrets);
  MATCH(ts_app_call);
  MATCH(ts_log);
  MATCH(ts_crypto);
  MATCH(ts_telemetry);
  MATCH(ts_realtime);
#undef MATCH
  if (!host)
    return ts_plain(400, TS("invalid module"));
  ts_result answer = ts_call(host, r.body, ts_header(r, TS("X-Probe-Body")));
  ts_str result = ts_equal(module, TS("ts_secrets"))
                      ? TS("{\"value\":\"[redacted]\"}")
                      : ts_raw(answer.value);
  ts_field fields[] = {
      {TS("result"), answer.ok ? result : empty_str},
      {TS("bytes"), answer.ok ? ts_integer(answer.body.len) : empty_str},
      {TS("code"), answer.ok ? empty_str : ts_quote(answer.code)}};
  return ts_reply(200, TS("application/json"), ts_object(fields, 3));
}
static ts_response cursor_pages(void) {
  ts_str data = note(TS("cursor"));
  for (int i = 0; i < 2; i++) {
    AUTO inserted = CLIENT(db_insert)(
        TS_INIT(ts_db_insert_args){.collection = TS("notes"), .data = data});
    if (!inserted.response.ok)
      return ts_plain(502, inserted.response.code);
  }
  ts_db_query_args query = {
      .collection = TS("notes"),
      .where = ts_filter(TS_EQ, TS("title"), ts_quote(TS("cursor"))),
      .limit = TS_NUM(1)};
  int count = 0;
  do {
    AUTO page = CLIENT(db_query)(query);
    if (!page.response.ok)
      return ts_plain(502, page.response.code);
    for (ts_json item = ts_at(page.value.items, 0); item; item = item->next)
      count++;
    query.cursor = page.value.next_cursor;
  } while (query.cursor.len);
  return ts_plain(200, ts_integer(count));
}
static ts_response conflict(void) {
  AUTO first = CLIENT(db_insert)(TS_INIT(ts_db_insert_args){
      .collection = TS("notes"), .data = note(TS("first"))});
  if (!first.response.ok)
    return ts_plain(502, first.response.code);
  ts_db_update_args args = {.collection = TS("notes"),
                            .id = first.value.id,
                            .data = note(TS("second"))};
  AUTO second = CLIENT(db_update)(args);
  if (!second.response.ok)
    return ts_plain(502, second.response.code);
  args.expected_updated_at = first.value.updated_at;
  args.data = note(TS("third"));
  AUTO third = CLIENT(db_update)(args);
  return ts_plain(200, third.response.code);
}
static ts_str join(ts_str a, ts_str b) {
  return ts_concat(a, ts_concat(TS(":"), b));
}
static ts_response directive_info(ts_response response, ts_str field) {
  ts_json d = ts_get(ts_parse(response.meta), TS("directive"));
  ts_json v = ts_get(d, field);
  return ts_plain(200, join(ts_text(ts_get(d, TS("kind"))),
                            ts_text(ts_at(v, 0) ? ts_at(v, 0) : v)));
}
static ts_response extended(ts_request r) {
  ts_str params[2];
  if (ts_route(r, TS("POST"), TS("/host/:module/:op"), params, 2))
    return probe(r, params[0], params[1]);
#define GET(path) ts_route(r, TS("GET"), TS(path), NULL, 0)
#define POST(path) ts_route(r, TS("POST"), TS(path), NULL, 0)
  if (GET("/cookie"))
    return ts_plain(200, ts_cookie(r, TS("theme")));
  if (POST("/form"))
    return ts_plain(200, ts_form(r, TS("title")));
  if (POST("/escape"))
    return ts_plain(200, ts_escape(r.body));
  if (GET("/shared"))
    return ts_plain(200, ts_asset(r, TS("theme"), TS("theme.css")));
  if (GET("/links"))
    return ts_plain(
        200, ts_concat(ts_sign_in_url(TS("/notes")),
                       ts_concat(TS(" "), ts_sign_out_url(TS("/notes")))));
  if (GET("/cache"))
    return ts_page(TS("cached"), TS("public, s-maxage=60"), empty_str,
                   empty_str);
  if (GET("/instance")) {
    ts_str id = {instance_id, instance_len};
    return ts_plain(
        200,
        id.len && ts_equal(id,
                           ts_text(ts_get(ts_handle_input_read(r.meta).instance,
                                          TS("id"))))
            ? TS("started")
            : TS("missing"));
  }
  if (POST("/cursor"))
    return cursor_pages();
  if (POST("/conflict"))
    return conflict();
  if (POST("/upload"))
    return ts_plain(
        200, ts_text(ts_get(ts_at(ts_handle_input_read(r.meta).uploads, 0),
                            TS("fileName"))));
  if (GET("/live"))
    return directive_info(
        ts_live(TS("render"), TS("notes"), empty_str, empty_str), TS("room"));
  if (GET("/socket"))
    return directive_info(connect_room(r), TS("room"));
  if (GET("/proxy"))
    return directive_info(ts_proxy_transform(TS("https://example.invalid/"),
                                             TS("POST"), empty_str, empty_str,
                                             TS("transform")),
                          TS("transform"));
  if (GET("/manifest")) {
    ts_describe_manifest_output d = description();
    ts_json m = ts_at(ts_parse(d.menu), 0),
            p = ts_at(ts_parse(d.permissions), 0),
            t = ts_at(ts_parse(d.tools), 0);
    return ts_plain(200, join(join(ts_text(ts_get(m, TS("id"))),
                                   ts_text(ts_get(m, TS("path")))),
                              join(ts_text(ts_get(p, TS("id"))),
                                   ts_text(ts_get(t, TS("name"))))));
  }
  if (POST("/quote")) {
    ts_payment_quote_output q = quote(r.body);
    return ts_plain(
        200, join(join(q.reference, ts_integer(q.amount.value)), q.currency));
  }
  if (POST("/confirm"))
    return ts_plain(200, ts_integer(confirm(r.body).status.value));
  if (POST("/consumer") || POST("/job") || POST("/cron")) {
    ts_field input = {POST("/cron") ? TS("name") : TS("payload"),
                      ts_quote(r.body)};
    ts_json e = ts_parse(ts_object(&input, 1));
    if (POST("/consumer"))
      return ts_plain(200, consume(ts_on_queue_message_input_read(e)));
    if (POST("/job"))
      return ts_plain(200, run_job(ts_on_job_input_read(e)));
    return ts_plain(200, run_cron(ts_on_cron_input_read(e)));
  }
  if (POST("/timing-error")) {
#ifdef __cplusplus
    terra::Span step(TS("failure"));
    step.fail();
#else
    TS_SPAN(step, TS("failure"));
    ts_span_fail(&step);
#endif
    return ts_plain(200, TS("caught"));
  }
  if (POST("/timing")) {
#ifdef __cplusplus
    terra::Span step(TS("timing"));
#else
    TS_SPAN(step, TS("timing"));
#endif
    return ts_plain(200, TS("timed"));
  }
#undef GET
#undef POST
  if (ts_route(r, TS("POST"), TS("/deliver"), NULL, 0)) {
    AUTO q = CLIENT(queues_send)(TS_INIT(ts_queues_send_args){
        .queue = TS("orders"), .payload = ts_quote(TS("queued"))});
    if (!q.response.ok)
      return ts_plain(502, q.response.code);
    AUTO j = CLIENT(jobs_schedule)(
        TS_INIT(ts_jobs_schedule_args){.export_ = TS("on_job"),
                                       .payload = ts_quote(TS("scheduled")),
                                       .delay_seconds = TS("1")});
    return j.response.ok ? ts_plain(200, TS("sent"))
                         : ts_plain(502, j.response.code);
  }
  if (ts_route(r, TS("GET"), TS("/deliveries"), NULL, 0)) {
    AUTO page =
        CLIENT(db_query)(TS_INIT(ts_db_query_args){.collection = TS("notes")});
    return page.response.ok ? ts_plain(200, ts_raw(page.value.items))
                            : ts_plain(502, page.response.code);
  }
  return ts_plain(404, TS("not found"));
}
