#include "terrascale.h"

static ts_response app(ts_request request) {
  if (ts_route(request, TS("POST"), TS("/"), NULL, 0)) {
    ts_str title = ts_form(request, TS("title"));
    if (!title.len) return ts_plain(400, TS("Title required"));
    ts_field field = {TS("title"), ts_quote(title)};
    ts_db_insert_result write = ts_db_insert((ts_db_insert_args){
        .collection = TS("notes"), .data = ts_object(&field, 1)});
    if (!write.response.ok) return ts_plain(502, write.response.code);
  } else if (!ts_route(request, TS("GET"), TS("/"), NULL, 0)) {
    return ts_plain(404, TS("Not found"));
  }

  ts_db_query_result page = ts_db_query((ts_db_query_args){
      .collection = TS("notes"), .limit = TS_NUM(50)});
  if (!page.response.ok) return ts_plain(502, page.response.code);
  ts_str body = TS("<!doctype html><meta charset=utf-8><title>Notes</title><h1>Notes</h1>"
                   "<form method=post><label>Title <input name=title required maxlength=120></label>"
                   "<button>Add note</button></form><ul>");
  for (ts_json note = page.value.items->first; note; note = note->next) {
    ts_str title = ts_text(ts_get(ts_get(note, TS("data")), TS("title")));
    body = ts_concat(body, TS("<li>"));
    body = ts_concat(body, ts_escape(title));
    body = ts_concat(body, TS("</li>"));
  }
  return ts_reply(200, TS("text/html; charset=utf-8"), ts_concat(ts_concat(body, TS("</ul>")), ts_auto_update_script(request, (ts_auto_update_options){0})));
}

TS_EXPORT(handle, app)
