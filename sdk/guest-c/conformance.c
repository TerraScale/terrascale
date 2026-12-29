#include "terrascale.h"
#include "conformance.h"

static ts_response app(ts_request r) {
  ts_str name;
  if (ts_route(r, TS("GET"), TS("/ping"), NULL, 0))
    return ts_plain(200, TS("pong"));
  if (ts_route(r, TS("GET"), TS("/hello/:name"), &name, 1))
    return ts_plain(200, ts_concat(TS("Hello "), name));
  if (ts_route(r, TS("GET"), TS("/auth"), NULL, 0))
    return ts_user(r) ? ts_plain(200, ts_text(ts_user(r)))
                      : ts_plain(401, TS("unauthorized"));
  if (ts_route(r, TS("GET"), TS("/hash"), NULL, 0)) {
    ts_crypto_hash_result result =
        ts_crypto_hash((ts_crypto_hash_args){TS("sha256"), TS("abc")});
    return result.response.ok ? ts_plain(200, ts_hex(result.response.body))
                              : ts_plain(502, result.response.code);
  }
  if (ts_route(r, TS("GET"), TS("/session"), NULL, 0)) {
    ts_auth_session_result session = ts_auth_session();
    if (!session.response.ok)
      return ts_plain(502, session.response.code);
    return ts_plain(200, ts_get(session.value.user, TS("id"))
                             ? TS("signed in")
                             : TS("anonymous"));
  }
  if (ts_route(r, TS("POST"), TS("/notes"), NULL, 0)) {
    ts_field note[] = {{TS("title"), ts_quote(TS("hello"))}};
    ts_db_insert_result write = ts_db_insert((ts_db_insert_args){
        .collection = TS("notes"), .data = ts_object(note, 1)});
    if (!write.response.ok)
      return ts_plain(502, write.response.code);
    ts_db_query_result page = ts_db_query((ts_db_query_args){
        .collection = TS("notes"),
        .where = ts_filter(TS_EQ, TS("title"), note[0].value),
        .limit = TS_NUM(1)});
    if (!page.response.ok)
      return ts_plain(502, page.response.code);
    ts_json first = ts_at(page.value.items, 0);
    return ts_plain(200,
                    ts_text(ts_get(ts_get(first, TS("data")), TS("title"))));
  }
  if (ts_route(r, TS("POST"), TS("/files"), NULL, 0)) {
    ts_files_put_result put =
        ts_files_put((ts_files_put_args){.bucket = TS("files"),
                                         .key = TS("sample"),
                                         .content_type = TS("text/plain"),
                                         .body = TS("abcd")});
    if (!put.response.ok)
      return ts_plain(502, put.response.code);
    ts_files_get_result slice =
        ts_files_get((ts_files_get_args){.bucket = TS("files"),
                                         .key = TS("sample"),
                                         .offset = TS_NUM(1),
                                         .length = TS_NUM(2)});
    if (!slice.response.ok)
      return ts_plain(502, slice.response.code);
    return ts_plain(200, slice.response.body);
  }
  if (ts_route(r, TS("POST"), TS("/queue"), NULL, 0)) {
    ts_queues_send_result send = ts_queues_send((ts_queues_send_args){
        .queue = TS("inbox"), .payload = ts_quote(TS("hello"))});
    if (!send.response.ok)
      return ts_plain(502, send.response.code);
    ts_queues_receive_result batch = ts_queues_receive(
        (ts_queues_receive_args){.queue = TS("inbox"),
                                 .max = TS_NUM(1),
                                 .lease_seconds = ts_integer(60)});
    if (!batch.response.ok)
      return ts_plain(502, batch.response.code);
    ts_json m = ts_at(batch.value.messages, 0);
    if (!m)
      return ts_plain(500, TS("empty inbox"));
    ts_queues_ack_result ack = ts_queues_ack(
        (ts_queues_ack_args){.queue = TS("inbox"),
                             .id = ts_text(ts_get(m, TS("id"))),
                             .lease = ts_text(ts_get(m, TS("lease")))});
    if (!ack.response.ok)
      return ts_plain(502, ack.response.code);
    return ts_plain(200, ts_text(ts_get(m, TS("payload"))));
  }
  if (ts_route(r, TS("POST"), TS("/room"), NULL, 0)) {
    ts_realtime_publish_result sent = ts_realtime_publish(
        (ts_realtime_publish_args){.room = TS("lobby"),
                                   .event = TS("note"),
                                   .data = ts_quote(TS("hello"))});
    if (!sent.response.ok)
      return ts_plain(502, sent.response.code);
    return ts_plain(200, sent.value.delivered);
  }
  if (ts_route(r, TS("POST"), TS("/purge"), NULL, 0)) {
    ts_str tags[] = {ts_quote(TS("notes"))};
    ts_realtime_purge_cache_result purged = ts_realtime_purge_cache(
        (ts_realtime_purge_cache_args){.tags = ts_array(tags, 1)});
    if (!purged.response.ok)
      return ts_plain(502, purged.response.code);
    return ts_plain(200, purged.value.delivered);
  }
  return extended(r);
}
TS_EXPORT(handle, app)
