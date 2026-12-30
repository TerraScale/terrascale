#include "terrascale.h"
#include "conformance.h"
using namespace terra;
static ts_response app(ts_request r) {
  ts_str name;
  auto get = [&](std::string_view path) {
    return ts_route(r, bytes("GET"), bytes(path), nullptr, 0);
  };
  if (get("/ping"))
    return ts_plain(200, bytes("pong"));
  if (ts_route(r, bytes("GET"), bytes("/hello/:name"), &name, 1))
    return ts_plain(200, ts_concat(bytes("Hello "), name));
  if (get("/auth"))
    return ts_user(r) ? ts_plain(200, ts_text(ts_user(r)))
                      : ts_plain(401, bytes("unauthorized"));
  if (get("/hash")) {
    auto result = crypto_hash({bytes("sha256"), bytes("abc")});
    return result ? ts_plain(200, ts_hex(result.response.body))
                  : ts_plain(502, result.response.code);
  }
  if (ts_route(r, bytes("GET"), bytes("/session"), nullptr, 0)) {
    auto session = auth_session();
    if (!session)
      return ts_plain(502, session.response.code);
    return ts_plain(200, ts_get(session.value.user, bytes("id"))
                             ? bytes("signed in")
                             : bytes("anonymous"));
  }
  if (ts_route(r, bytes("POST"), bytes("/notes"), nullptr, 0)) {
    ts_field note[] = {{bytes("title"), ts_quote(bytes("hello"))}};
    auto write =
        db_insert({.collection = bytes("notes"), .data = ts_object(note, 1)});
    if (!write)
      return ts_plain(502, write.response.code);
    auto page =
        db_query({.collection = bytes("notes"),
                  .where = ts_filter(TS_EQ, bytes("title"), note[0].value),
                  .limit = TS_NUM(1)});
    if (!page)
      return ts_plain(502, page.response.code);
    ts_json first = ts_at(page.value.items, 0);
    return ts_plain(
        200, ts_text(ts_get(ts_get(first, bytes("data")), bytes("title"))));
  }
  if (ts_route(r, bytes("POST"), bytes("/files"), nullptr, 0)) {
    auto put = files_put({.bucket = bytes("files"),
                          .key = bytes("sample"),
                          .content_type = bytes("text/plain"),
                          .body = bytes("abcd")});
    if (!put)
      return ts_plain(502, put.response.code);
    auto slice = files_get({.bucket = bytes("files"),
                            .key = bytes("sample"),
                            .offset = TS_NUM(1),
                            .length = TS_NUM(2)});
    if (!slice)
      return ts_plain(502, slice.response.code);
    return ts_plain(200, slice.response.body);
  }
  if (ts_route(r, bytes("POST"), bytes("/queue"), nullptr, 0)) {
    auto send = queues_send(
        {.queue = bytes("inbox"), .payload = ts_quote(bytes("hello"))});
    if (!send)
      return ts_plain(502, send.response.code);
    auto batch = queues_receive({.queue = bytes("inbox"),
                                 .max = TS_NUM(1),
                                 .lease_seconds = ts_integer(60)});
    if (!batch)
      return ts_plain(502, batch.response.code);
    ts_json m = ts_at(batch.value.messages, 0);
    if (!m)
      return ts_plain(500, bytes("empty inbox"));
    auto ack = queues_ack({.queue = bytes("inbox"),
                           .id = ts_text(ts_get(m, bytes("id"))),
                           .lease = ts_text(ts_get(m, bytes("lease")))});
    if (!ack)
      return ts_plain(502, ack.response.code);
    return ts_plain(200, ts_text(ts_get(m, bytes("payload"))));
  }
  if (ts_route(r, bytes("POST"), bytes("/room"), nullptr, 0)) {
    auto sent = realtime_publish({.room = bytes("lobby"),
                                  .event = bytes("note"),
                                  .data = ts_quote(bytes("hello"))});
    if (!sent)
      return ts_plain(502, sent.response.code);
    return ts_plain(200, sent.value.delivered);
  }
  if (ts_route(r, bytes("POST"), bytes("/purge"), nullptr, 0)) {
    ts_str tags[] = {ts_quote(bytes("notes"))};
    auto purged = realtime_purge_cache({.tags = ts_array(tags, 1)});
    if (!purged)
      return ts_plain(502, purged.response.code);
    return ts_plain(200, purged.value.delivered);
  }
  return extended(r);
}
TS_EXPORT(handle, app)
