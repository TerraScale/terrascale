#ifdef TS_ENABLE_FFI
#define TS_IMPLEMENTATION
#endif
#include "terrascale.h"
#if defined(__wasm__) && !defined(__wasi__)
extern char __heap_base;
static uintptr_t cursor;
void ts_reset(void) { cursor = 0; }
void *ts_alloc(size_t n) {
  uintptr_t p = cursor ? cursor : (uintptr_t)&__heap_base;
  if (n > INT32_MAX || p > UINT32_MAX - n - 15)
    return NULL;
  uintptr_t end = (p + n + 15) & ~(uintptr_t)15;
  size_t pages = (end >> 16) + !!(end & 65535),
         old = __builtin_wasm_memory_size(0);
  if (pages > old && __builtin_wasm_memory_grow(0, pages - old) == (size_t)-1)
    return NULL;
  cursor = end;
  return (void *)p;
}
void *memcpy(void *d, const void *s, size_t n) {
  for (size_t i = 0; i < n; i++)
    ((char *)d)[i] = ((const char *)s)[i];
  return d;
}
void *memset(void *d, int v, size_t n) {
  for (size_t i = 0; i < n; i++)
    ((char *)d)[i] = (char)v;
  return d;
}
#else
#include <stdlib.h>
#include <string.h>
typedef struct block {
  struct block *prev;
  size_t left;
  max_align_t data[];
} block;
static block *head;
void ts_reset(void) {
  while (head) {
    block *prev = head->prev;
    free(head);
    head = prev;
  }
}
void *ts_alloc(size_t n) {
  if (n > INT32_MAX)
    return NULL;
  n = (n + 15) & ~(size_t)15;
  if (!head || head->left < n) {
    size_t cap = n > 8192 ? n : 8192;
    block *b = malloc(sizeof(block) + cap);
    if (!b)
      return NULL;
    *b = (block){head, cap};
    head = b;
  }
  head->left -= n;
  return (char *)head->data + head->left;
}
#endif
static const ts_str none = {0};
static const char hex[] = "0123456789abcdef";
static ts_str span(const char *p, size_t n) { return (ts_str){p, n}; }
static char *copy(char *p, ts_str s) {
  if (s.len)
    memcpy(p, s.ptr, s.len);
  return p + s.len;
}
ts_str ts_concat(ts_str a, ts_str b) {
  if (a.len > SIZE_MAX - b.len)
    return none;
  char *p = ts_alloc(a.len + b.len);
  if (!p)
    return none;
  copy(copy(p, a), b);
  return span(p, a.len + b.len);
}
bool ts_equal(ts_str a, ts_str b) {
  if (a.len != b.len)
    return false;
  for (size_t i = 0; i < a.len; i++)
    if (a.ptr[i] != b.ptr[i])
      return false;
  return true;
}
ts_str ts_integer(int64_t v) {
  char *p = ts_alloc(21);
  if (!p)
    return none;
  char *end = p + 21;
  p = end;
  uint64_t x = v < 0 ? 0 - (uint64_t)v : (uint64_t)v;
  do {
    *--p = '0' + x % 10;
    x /= 10;
  } while (x);
  if (v < 0)
    *--p = '-';
  return span(p, end - p);
}
ts_str ts_hex(ts_str s) {
  if (s.len > SIZE_MAX / 2)
    return none;
  char *buf = ts_alloc(s.len * 2);
  if (!buf)
    return none;
  for (size_t i = 0; i < s.len; i++) {
    unsigned c = (unsigned char)s.ptr[i];
    buf[i * 2] = hex[c >> 4];
    buf[i * 2 + 1] = hex[c & 15];
  }
  return span(buf, s.len * 2);
}
static ts_str escape(ts_str s, bool html) {
  if (s.len > (SIZE_MAX - 2) / 6)
    return none;
  char *buf = ts_alloc(s.len * 6 + 2);
  if (!buf)
    return none;
  char *p = buf;
  if (!html)
    *p++ = '"';
  for (size_t i = 0; i < s.len; i++) {
    unsigned c = (unsigned char)s.ptr[i];
    if (html) {
      switch (c) {
      case '&':
        p = copy(p, TS("&amp;"));
        break;
      case '<':
        p = copy(p, TS("&lt;"));
        break;
      case '>':
        p = copy(p, TS("&gt;"));
        break;
      case '"':
        p = copy(p, TS("&quot;"));
        break;
      case 39:
        p = copy(p, TS("&#39;"));
        break;
      default:
        *p++ = c;
      }
    } else if (c < 32) {
      p = copy(p, TS("\\u00"));
      *p++ = hex[c >> 4];
      *p++ = hex[c & 15];
    } else {
      if (c == '"' || c == 92)
        *p++ = 92;
      *p++ = c;
    }
  }
  if (!html)
    *p++ = '"';
  return span(buf, p - buf);
}
ts_str ts_quote(ts_str s) { return escape(s, false); }
ts_str ts_escape(ts_str s) { return escape(s, true); }
static ts_str join(const ts_field *f, const ts_str *a, size_t n, bool obj) {
  size_t size = 2;
  if (n > 1048576)
    return none;
  for (size_t i = 0; i < n; i++) {
    ts_str v = obj ? f[i].value : a[i];
    if (!v.ptr)
      continue;
    if (v.len > 1048576 || (obj && f[i].key.len > 1048576))
      return none;
    size += 1 + v.len + (obj ? 6 * f[i].key.len + 3 : 0);
    if (size > 8388608)
      return none;
  }
  char *buf = ts_alloc(size);
  if (!buf)
    return none;
  char *p = buf;
  *p++ = obj ? '{' : '[';
  for (size_t i = 0; i < n; i++) {
    ts_str v = obj ? f[i].value : a[i];
    if (!v.ptr)
      continue;
    if (p != buf + 1)
      *p++ = ',';
    if (obj) {
      ts_str key = ts_quote(f[i].key);
      if (!key.ptr)
        return none;
      p = copy(p, key);
      *p++ = ':';
    }
    p = copy(p, v);
  }
  *p++ = obj ? '}' : ']';
  return span(buf, p - buf);
}
ts_str ts_object(const ts_field *f, size_t n) { return join(f, NULL, n, true); }
ts_str ts_array(const ts_str *a, size_t n) { return join(NULL, a, n, false); }
typedef struct {
  const char *p, *end;
} reader;
static int peek(reader *r) {
  return r->p == r->end ? -1 : (unsigned char)*r->p;
}
static bool take(reader *r, int c) {
  if (peek(r) != c)
    return false;
  r->p++;
  return true;
}
static void space(reader *r) {
  while (take(r, ' ') || take(r, '\n') || take(r, '\t') || take(r, '\r')) {
  }
}
static int unit(reader *r) {
  int v = 0;
  for (int i = 0; i < 4; i++) {
    int c = peek(r);
    if (c < 0)
      return -1;
    r->p++;
    if (c >= '0' && c <= '9')
      v = v * 16 + c - '0';
    else if ((c | 32) >= 'a' && (c | 32) <= 'f')
      v = v * 16 + (c | 32) - 'a' + 10;
    else
      return -1;
  }
  return v;
}
static bool string(reader *r, ts_str *out) {
  if (!take(r, '"'))
    return false;
  const char *start = r->p;
  char *buf = NULL, *dst = NULL;
  while (!take(r, '"')) {
    int c = peek(r);
    if (c < 32)
      return false;
    if (c == 92) {
      if (!buf) {
        const char *end = r->p;
        while (end < r->end && *end != '"') {
          if (*end == 92 && end + 1 < r->end)
            end++;
          end++;
        }
        buf = ts_alloc(end - start);
        if (!buf)
          return false;
        dst = copy(buf, span(start, r->p - start));
      }
      r->p++;
      c = peek(r);
      if (c < 0)
        return false;
      r->p++;
      switch (c) {
      case '"':
      case '/':
      case 92:
        *dst++ = c;
        break;
      case 'b':
        *dst++ = 8;
        break;
      case 'f':
        *dst++ = 12;
        break;
      case 'n':
        *dst++ = 10;
        break;
      case 'r':
        *dst++ = 13;
        break;
      case 't':
        *dst++ = 9;
        break;
      case 'u': {
        int v = unit(r);
        if (v < 0)
          return false;
        if (v >= 0xd800 && v <= 0xdbff) {
          if (!take(r, 92) || !take(r, 'u'))
            return false;
          int lo = unit(r);
          if (lo < 0xdc00 || lo > 0xdfff)
            return false;
          v = 65536 + ((v - 0xd800) << 10) + lo - 0xdc00;
        } else if (v >= 0xdc00 && v <= 0xdfff)
          return false;
        if (v < 128)
          *dst++ = v;
        else {
          if (v >= 65536) {
            *dst++ = 240 | (v >> 18);
            *dst++ = 128 | ((v >> 12) & 63);
          } else if (v >= 2048)
            *dst++ = 224 | (v >> 12);
          if (v >= 2048)
            *dst++ = 128 | ((v >> 6) & 63);
          else
            *dst++ = 192 | (v >> 6);
          *dst++ = 128 | (v & 63);
        }
        break;
      }
      default:
        return false;
      }
    } else {
      r->p++;
      if (dst)
        *dst++ = c;
      if (c >= 128) {
        if (c < 194 || c > 244)
          return false;
        int next = peek(r);
        if ((c == 224 && next < 160) || (c == 237 && next >= 160) ||
            (c == 240 && next < 144) || (c == 244 && next >= 144))
          return false;
        for (int i = c < 224 ? 1 : c < 240 ? 2 : 3; i; i--) {
          int b = peek(r);
          if (b < 128 || b > 191)
            return false;
          r->p++;
          if (dst)
            *dst++ = b;
        }
      }
    }
  }
  *out = buf ? span(buf, dst - buf) : span(start, r->p - start - 1);
  return true;
}
static bool digits(reader *r) {
  const char *p = r->p;
  while (peek(r) >= '0' && peek(r) <= '9')
    r->p++;
  return r->p != p;
}
static ts_node *value(reader *r, int depth) {
  if (depth > 48)
    return NULL;
  space(r);
  const char *start = r->p;
  int c = peek(r);
  if (c < 0)
    return NULL;
  ts_node *n = ts_alloc(sizeof(*n));
  if (!n)
    return NULL;
  *n = (ts_node){0};
  if (c == '{' || c == '[') {
    r->p++;
    int close = c == '{' ? '}' : ']';
    space(r);
    ts_node **tail = &n->first;
    if (!take(r, close)) {
      do {
        ts_str key = none;
        space(r);
        if (c == '{') {
          if (!string(r, &key))
            return NULL;
          space(r);
          if (!take(r, ':'))
            return NULL;
        }
        ts_node *child = value(r, depth + 1);
        if (!child)
          return NULL;
        child->key = key;
        *tail = child;
        tail = &child->next;
        space(r);
      } while (take(r, ','));
      if (!take(r, close))
        return NULL;
    }
  } else if (c == '"') {
    if (!string(r, &n->text))
      return NULL;
  } else if (c == 'n' || c == 't' || c == 'f') {
    const char *s = c == 'n' ? "null" : c == 't' ? "true" : "false";
    while (*s)
      if (!take(r, *s++))
        return NULL;
  } else {
    take(r, '-');
    if (!take(r, '0') && !digits(r))
      return NULL;
    if (take(r, '.') && !digits(r))
      return NULL;
    if (take(r, 'e') || take(r, 'E')) {
      if (!take(r, '+'))
        take(r, '-');
      if (!digits(r))
        return NULL;
    }
  }
  n->raw = span(start, r->p - start);
  return n;
}
ts_json ts_parse(ts_str s) {
  if (!s.len || s.len > 1048576)
    return NULL;
  reader r = {s.ptr, s.ptr + s.len};
  ts_node *n = value(&r, 0);
  space(&r);
  return r.p == r.end ? n : NULL;
}
ts_json ts_get(ts_json n, ts_str key) {
  for (ts_json i = n ? n->first : NULL; i; i = i->next)
    if (i->key.ptr && ts_equal(i->key, key))
      return i;
  return NULL;
}
ts_json ts_at(ts_json n, size_t index) {
  ts_json i = n ? n->first : NULL;
  while (i && index--) {
    i = i->next;
  }
  return i;
}
ts_str ts_text(ts_json n) { return n ? n->text : none; }
ts_str ts_raw(ts_json n) { return n ? n->raw : none; }
ts_request ts_decode(ts_str frame) {
  if (frame.len < 8)
    return (ts_request){0};
  const unsigned char *p = (const unsigned char *)frame.ptr;
  if (p[0] != 1 || p[1] || p[2] || p[3])
    return (ts_request){0};
  uint32_t n = p[4] | p[5] << 8 | p[6] << 16 | (uint32_t)p[7] << 24;
  if (n > frame.len - 8 || frame.len - 8 - n > 33554432)
    return (ts_request){0};
  ts_json meta = ts_parse(span(frame.ptr + 8, n));
  if (!meta || *meta->raw.ptr != '{')
    return (ts_request){0};
  return (ts_request){meta, span(frame.ptr + 8 + n, frame.len - 8 - n)};
}
#if defined(__wasm__) || defined(TS_NATIVE_HOST)
TS_IMPORT(input_len) uint32_t input_len(void);
TS_IMPORT(input_read) void input_read(char *);
TS_IMPORT(response_read) void response_read(char *);
TS_IMPORT(output_write) void output_write(const char *, uint32_t);
TS_IMPORT(error_write) void error_write(const char *, uint32_t);
static ts_str frame(ts_str meta, ts_str body) {
  if (!meta.len || meta.len > 1048576 || body.len > 33554432)
    return none;
  char *p = ts_alloc(8 + meta.len + body.len);
  if (!p)
    return none;
  p[0] = 1;
  p[1] = p[2] = p[3] = 0;
  for (int i = 0; i < 4; i++)
    p[4 + i] = meta.len >> (8 * i);
  copy(copy(p + 8, meta), body);
  return span(p, 8 + meta.len + body.len);
}
void ts_fail(ts_str s) { error_write(s.ptr, s.len); }
static ts_request read_frame(uint32_t n, void (*read)(char *)) {
  if (n < 8 || n > 8 + 1048576 + 33554432)
    return (ts_request){0};
  char *p = ts_alloc(n);
  if (!p)
    return (ts_request){0};
  read(p);
  return ts_decode(span(p, n));
}
ts_result ts_call(ts_host host, ts_str meta, ts_str body) {
  ts_str f = frame(meta, body);
  ts_result bad = {.code = TS("invalid_frame"),
                   .message =
                       TS("Check JSON metadata and guest memory limits")};
  if (!f.ptr)
    return bad;
  ts_request res = read_frame(host(f.ptr, f.len), response_read);
  ts_json err = ts_get(res.meta, TS("error"));
  bool ok = ts_equal(ts_raw(ts_get(res.meta, TS("ok"))), TS("true"));
  ts_json result = ts_get(res.meta, TS("result"));
  if (ok ? (!result || err ||
            (*result->raw.ptr != '{' && *result->raw.ptr != '[' &&
             !ts_equal(result->raw, TS("null"))))
         : (!ts_equal(ts_raw(ts_get(res.meta, TS("ok"))), TS("false")) ||
            !ts_text(ts_get(err, TS("code"))).len ||
            !ts_text(ts_get(err, TS("message"))).len))
    return bad;
  return (ts_result){ok,
                     ts_equal(ts_raw(ts_get(err, TS("retryable"))), TS("true")),
                     ts_text(ts_get(err, TS("code"))),
                     ts_text(ts_get(err, TS("message"))),
                     res.body,
                     result};
}
int ts_invoke(ts_handler handler) {
  ts_request req = read_frame(input_len(), input_read);
  ts_str out = none;
  if (req.meta) {
    ts_response r = handler(req);
    out = frame(r.meta, r.body);
  }
  if (out.ptr)
    output_write(out.ptr, out.len);
  else
    ts_fail(TS("Invalid frame: use JSON wire format and check memory limits"));
  return !out.ptr;
}
int ts_run(ts_handler handler) {
  int result = ts_invoke(handler);
  ts_reset();
  return result;
}
#endif
ts_response ts_reply(int status, ts_str type, ts_str body) {
  ts_str pair[] = {TS("\"content-type\""), ts_quote(type)},
         headers[] = {ts_array(pair, 2)};
  ts_field fields[] = {{TS("status"), ts_integer(status)},
                       {TS("headers"), ts_array(headers, 1)}};
  return (ts_response){ts_object(fields, 2), body};
}
ts_response ts_plain(int status, ts_str body) {
  return ts_reply(status, TS("text/plain; charset=utf-8"), body);
}
ts_response ts_directive(ts_str d, ts_str body) {
  ts_field f[] = {{TS("status"), TS("200")}, {TS("directive"), d}};
  return (ts_response){ts_object(f, 2), body};
}
static ts_str segment(ts_str *s) {
  size_t i = 0;
  while (i < s->len && s->ptr[i] != '/')
    i++;
  ts_str part = span(s->ptr, i);
  *s = i == s->len ? none : span(s->ptr + i + 1, s->len - i - 1);
  return part;
}
bool ts_route(ts_request r, ts_str method, ts_str pattern, ts_str *params,
              size_t count) {
  if (!ts_equal(method, ts_text(ts_get(r.meta, TS("method")))))
    return false;
  ts_str path = ts_text(ts_get(r.meta, TS("path")));
  size_t i = 0;
  while (path.ptr && pattern.ptr) {
    ts_str a = segment(&path), b = segment(&pattern);
    if (b.len && b.ptr[0] == ':') {
      if (!a.len || i >= count)
        return false;
      params[i++] = a;
    } else if (!ts_equal(a, b))
      return false;
  }
  return !path.ptr && !pattern.ptr && i == count;
}
ts_number ts_read_number(ts_json n) {
  ts_str s = ts_raw(n);
  if (ts_equal(s, TS("true")))
    return TS_NUM(1);
  if (ts_equal(s, TS("false")))
    return TS_NUM(0);
  ts_number missing = {0};
  if (!s.len)
    return missing;
  bool neg = *s.ptr == '-';
  uint64_t v = 0;
  for (size_t i = neg; i < s.len; i++) {
    unsigned d = (unsigned)(s.ptr[i] - '0');
    if (d > 9 || v > ((uint64_t)INT64_MAX + neg - d) / 10)
      return missing;
    v = v * 10 + d;
  }
  return TS_NUM(neg ? (int64_t)(0 - v) : (int64_t)v);
}
ts_str ts_filter(ts_operator op, ts_str field, ts_str v) {
  const char *names[] = {"Eq",
                         "Neq",
                         "Gt",
                         "Gte",
                         "Lt",
                         "Lte",
                         "In",
                         "NotIn",
                         "Contains",
                         "IContains",
                         "StartsWith",
                         "EndsWith",
                         "ArrayContains",
                         "IsNull",
                         "Exists",
                         "And",
                         "Or",
                         "Not"};
  if ((unsigned)op >= sizeof(names) / sizeof(*names))
    return none;
  size_t len = 0;
  while (names[op][len])
    len++;
  ts_field f[] = {{TS("op"), ts_quote(span(names[op], len))},
                  {TS("field"), field.ptr ? ts_quote(field) : none},
                  {op >= TS_AND ? TS("children") : TS("value"), v}};
  return ts_object(f, 3);
}
ts_str ts_asset(ts_request r, ts_str bundle, ts_str file) {
  ts_str base =
      bundle.len ? ts_text(ts_get(ts_get(r.meta, TS("sharedAssets")), bundle))
                 : ts_text(ts_get(r.meta, TS("mount")));
  if (!base.ptr)
    return none;
  return ts_concat(ts_concat(base, TS("/")), file);
}
#ifdef __wasm__
void ts_panic(ts_str message) {
  ts_telemetry_capture_error_args event = {
      .message = message, .type = TS("AssertionError"), .stack = message};
  ts_telemetry_capture_error(event);
  ts_fail(message);
}
#endif
static ts_str optional(ts_str v) { return v.ptr ? ts_quote(v) : none; }
static ts_str header(ts_str key, ts_str val) {
  if (!val.ptr)
    return none;
  ts_str pair[] = {ts_quote(key), ts_quote(val)};
  return ts_array(pair, 2);
}
ts_response ts_page(ts_str html, ts_str cache_control, ts_str tags,
                    ts_str cookies) {
  ts_str headers[] = {
      header(TS("content-type"), TS("text/html; charset=utf-8")),
      header(TS("cache-control"), cache_control),
      header(TS("x-ts-cache-tags"), tags)};
  ts_field f[] = {{TS("status"), TS("200")},
                  {TS("headers"), ts_array(headers, 3)},
                  {TS("cookies"), cookies}};
  return (ts_response){ts_object(f, 3), html};
}
ts_str ts_set_cookie(ts_str name, ts_str value, ts_str path) {
  ts_field f[] = {{TS("name"), ts_quote(name)},
                  {TS("value"), ts_quote(value)},
                  {TS("path"), optional(path)}};
  return ts_object(f, 3);
}
ts_response ts_live(ts_str render, ts_str room, ts_str signals, ts_str html) {
  ts_field f[] = {{TS("kind"), ts_quote(TS("live"))},
                  {TS("render"), ts_quote(render)},
                  {TS("room"), optional(room)},
                  {TS("signals"), signals},
                  {TS("html"), optional(html)}};
  return ts_directive(ts_object(f, 5), none);
}
ts_response ts_proxy(ts_str url, ts_str method, ts_str secret_headers,
                     ts_str body) {
  return ts_proxy_transform(url, method, secret_headers, body, none);
}
ts_response ts_proxy_transform(ts_str url, ts_str method, ts_str secret_headers,
                               ts_str body, ts_str transform) {
  ts_field f[] = {{TS("kind"), ts_quote(TS("proxy"))},
                  {TS("transform"), optional(transform)},
                  {TS("url"), ts_quote(url)},
                  {TS("method"), optional(method)},
                  {TS("secretHeaders"), secret_headers}};
  return ts_directive(ts_object(f, 5), body);
}
ts_response ts_socket(ts_str rooms, ts_str state) {
  ts_field f[] = {{TS("kind"), ts_quote(TS("socket"))},
                  {TS("room"), rooms},
                  {TS("state"), state}};
  return ts_directive(ts_object(f, 3), none);
}
ts_str ts_elements(ts_str html, ts_str selector) {
  ts_field f[] = {{TS("type"), ts_quote(TS("elements"))},
                  {TS("html"), ts_quote(html)},
                  {TS("selector"), optional(selector)}};
  return ts_object(f, 3);
}
ts_str ts_action(ts_str type, ts_str room, ts_str data) {
  ts_field f[] = {{TS("type"), ts_quote(type)},
                  {TS("room"), optional(room)},
                  {TS("data"), optional(data)}};
  return ts_object(f, 3);
}
#ifdef __wasm__
void ts_println(ts_str line) {
#ifdef __wasi__
  __attribute__((import_module("wasi_snapshot_preview1"), import_name("fd_write")))
  extern int ts_fd_write(int, const ts_str *, size_t, size_t *);
  ts_str lines[] = {line, TS("\n")};
  size_t written;
  ts_fd_write(1, lines, 2, &written);
#else
  ts_log_write((ts_log_write_args){.level = TS("info"), .message = line});
#endif
}
#endif
static char lower(char c) { return c >= 'A' && c <= 'Z' ? c + 32 : c; }
static bool same_name(ts_str a, ts_str b) {
  if (a.len != b.len)
    return false;
  for (size_t i = 0; i < a.len; i++)
    if (lower(a.ptr[i]) != lower(b.ptr[i]))
      return false;
  return true;
}
ts_str ts_header(ts_request r, ts_str key) {
  for (ts_json h = ts_at(ts_get(r.meta, TS("headers")), 0); h; h = h->next)
    if (same_name(ts_text(ts_at(h, 0)), key))
      return ts_text(ts_at(h, 1));
  return none;
}
static int from_hex(char c) {
  c = lower(c);
  if (c >= '0' && c <= '9')
    return c - '0';
  return c >= 'a' && c <= 'f' ? c - 'a' + 10 : -1;
}
static ts_str unescape(ts_str s) {
  char *p = ts_alloc(s.len);
  if (!p)
    return none;
  size_t n = 0;
  for (size_t i = 0; i < s.len; i++) {
    char c = s.ptr[i];
    if (c == '%') {
      if (i + 2 >= s.len)
        return none;
      int a = from_hex(s.ptr[i + 1]), b = from_hex(s.ptr[i + 2]);
      if (a < 0 || b < 0)
        return none;
      p[n++] = 16 * a + b;
      i += 2;
    } else
      p[n++] = c == '+' ? ' ' : c;
  }
  return span(p, n);
}
ts_str ts_form(ts_request r, ts_str key) {
  ts_str v = ts_text(ts_get(ts_get(r.meta, TS("fields")), key));
  if (v.ptr)
    return v;
  ts_str type = ts_header(r, TS("content-type"));
  size_t n = 0;
  while (n < type.len && type.ptr[n] != ';')
    n++;
  if (!same_name(span(type.ptr, n), TS("application/x-www-form-urlencoded")))
    return none;
  for (size_t i = 0; i < r.body.len;) {
    size_t start = i;
    while (i < r.body.len && r.body.ptr[i] != '=' && r.body.ptr[i] != '&')
      i++;
    ts_str name = span(r.body.ptr + start, i - start);
    if (i < r.body.len && r.body.ptr[i] == '=')
      i++;
    start = i;
    while (i < r.body.len && r.body.ptr[i] != '&')
      i++;
    if (ts_equal(unescape(name), key))
      return unescape(span(r.body.ptr + start, i - start));
    i++;
  }
  return none;
}
static ts_str account_url(ts_str prefix, ts_str page) {
  if (!page.len)
    return prefix;
  if (page.len > INT32_MAX / 3)
    return none;
  char *p = ts_alloc(page.len * 3);
  if (!p)
    return none;
  size_t n = 0;
  const char digits[] = "0123456789ABCDEF";
  for (size_t i = 0; i < page.len; i++) {
    unsigned char c = page.ptr[i];
    if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') ||
        (c >= '0' && c <= '9') || c == '-' || c == '.' || c == '_' || c == '~')
      p[n++] = c;
    else {
      p[n++] = '%';
      p[n++] = digits[c >> 4];
      p[n++] = digits[c & 15];
    }
  }
  return ts_concat(ts_concat(prefix, TS("?page=")), span(p, n));
}
ts_str ts_sign_in_url(ts_str page) {
  return account_url(TS("/_auth/login"), page);
}
ts_str ts_sign_out_url(ts_str page) {
  return account_url(TS("/_auth/logout"), page);
}
#ifdef __wasm__
__attribute__((import_module("wasi_snapshot_preview1"), import_name("clock_time_get")))
extern int ts_clock_time_get(int, uint64_t, uint64_t *);
uint64_t ts_monotonic_ns(void) {
  uint64_t now = 0;
  return ts_clock_time_get(1, 1, &now) ? 0 : now;
}
#endif
