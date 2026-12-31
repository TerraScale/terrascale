#include "terrascale.h"

static ts_str next(const unsigned char **cursor) {
    const unsigned char *p = *cursor;
    size_t n = p[0] | p[1] << 8 | p[2] << 16 | p[3] << 24;
    *cursor += 4 + n;
    return (ts_str){(const char *)(p + 4), n};
}

static ts_response serve(ts_request request) {
    const unsigned char *cursor = (const unsigned char *)1024;
    ts_str index = next(&cursor), missing = next(&cursor);
    ts_str method = ts_text(ts_get(request.meta, TS("method")));
    if (!ts_equal(method, TS("GET")) && !ts_equal(method, TS("HEAD")))
        return ts_plain(405, TS("Method not allowed"));
    ts_str path = ts_text(ts_get(request.meta, TS("path")));
    if (path.len && path.ptr[path.len - 1] == '/')
        path = ts_concat(path, TS("index.html"));
    if (ts_equal(path, TS("/index.html")))
        return ts_reply(200, TS("text/html; charset=utf-8"), index);
    for (;;) {
        ts_str key = next(&cursor);
        if (!key.len) break;
        ts_str file = next(&cursor);
        if (ts_equal(path, key)) {
            ts_str mount = ts_text(ts_get(request.meta, TS("mount")));
            ts_str location = ts_quote(ts_concat(mount, file));
            ts_str meta = ts_concat(TS("{\"status\":307,\"headers\":[[\"location\","), location);
            return (ts_response){ts_concat(meta, TS("],[\"cache-control\",\"no-store\"]]}")), TS("")};
        }
    }
    if (missing.len)
        return ts_reply(404, TS("text/html; charset=utf-8"), missing);
    return ts_reply(200, TS("text/html; charset=utf-8"), index);
}

TS_EXPORT(handle, serve)
