#pragma once
#include <stdbool.h>
#include <stddef.h>
#include <stdint.h>
#ifdef __cplusplus
extern "C" {
#define TS_INIT(T) T
#else
#define TS_INIT(T) (T)
#endif
typedef struct {
  const char *ptr;
  size_t len;
} ts_str;
#define TS(s) TS_INIT(ts_str){s, sizeof(s) - 1}
typedef struct ts_node {
  ts_str key, raw, text;
  struct ts_node *first, *next;
} ts_node;
typedef const ts_node *ts_json;
typedef struct {
  ts_json meta;
  ts_str body;
} ts_request;
typedef struct {
  ts_str meta, body;
} ts_response;
typedef struct {
  ts_str key, value;
} ts_field;
typedef struct {
  bool ok, retryable;
  ts_str code, message, body;
  ts_json value;
} ts_result;
typedef uint32_t (*ts_host)(const char *, uint32_t);
typedef ts_response (*ts_handler)(ts_request);
void *ts_alloc(size_t size);
void ts_reset(void);
uint64_t ts_monotonic_ns(void);
ts_str ts_concat(ts_str a, ts_str b);
bool ts_equal(ts_str a, ts_str b);
ts_json ts_parse(ts_str raw);
ts_json ts_get(ts_json node, ts_str key);
ts_json ts_at(ts_json node, size_t index);
ts_str ts_text(ts_json node);
ts_str ts_raw(ts_json node);
ts_str ts_quote(ts_str value);
ts_str ts_integer(int64_t value);
ts_str ts_object(const ts_field *fields, size_t count);
ts_str ts_array(const ts_str *items, size_t count);
ts_str ts_escape(ts_str html);
ts_str ts_hex(ts_str bytes);
ts_request ts_decode(ts_str frame);
ts_result ts_call(ts_host host, ts_str meta, ts_str body);
ts_response ts_reply(int status, ts_str content_type, ts_str body);
ts_response ts_plain(int status, ts_str body);
ts_response ts_directive(ts_str directive, ts_str body);
bool ts_route(ts_request request, ts_str method, ts_str pattern, ts_str *params,
              size_t count);
int ts_run(ts_handler handler);
int ts_invoke(ts_handler handler);
void ts_panic(ts_str message);
void ts_println(ts_str line);
#define TS_PANIC(message)                                                      \
  do {                                                                         \
    ts_panic(TS(__FILE__ ":" TS_STRINGIFY(__LINE__) " " message));             \
    __builtin_trap();                                                          \
  } while (0)
void ts_fail(ts_str message);
#define TS_STRINGIFY_(x) #x
#define TS_STRINGIFY(x) TS_STRINGIFY_(x)
#define TS_ASSERT(x)                                                           \
  do {                                                                         \
    if (!(x)) {                                                                \
      ts_panic(                                                                \
          TS(__FILE__ ":" TS_STRINGIFY(__LINE__) " assertion failed: " #x));   \
      __builtin_trap();                                                        \
    }                                                                          \
  } while (0)
#define TS_EXPORT(name, handler)                                               \
  __attribute__((export_name(#name))) int ts_export_##name(void) {             \
    return ts_run(handler);                                                    \
  }
#ifdef TS_NATIVE_HOST
#define TS_IMPORT(name)
#else
#define TS_IMPORT(name)                                                        \
  __attribute__((import_module("terrascale"), import_name(#name)))
#endif
#ifdef TS_IMPLEMENTATION
#define TS_FFI(name)                                                           \
  ts_result ts_call_##name(ts_str meta, ts_str body) {                         \
    return ts_call(ts_import_##name, meta, body);                              \
  }
#else
#define TS_FFI(name) ts_result ts_call_##name(ts_str meta, ts_str body)
#endif
#define TS_MODULE(name)                                                        \
  TS_IMPORT(name) uint32_t ts_import_##name(const char *, uint32_t);           \
  TS_FFI(name)
#ifdef __cplusplus
}
#include <string_view>
namespace terra {
inline ts_str bytes(std::string_view s) { return {s.data(), s.size()}; }
inline std::string_view view(ts_str s) { return {s.ptr ? s.ptr : "", s.len}; }
struct Arena {
  Arena() = default;
  Arena(const Arena &) = delete;
  Arena &operator=(const Arena &) = delete;
  ~Arena() { ts_reset(); }
};
template <class T> struct Result {
  ts_result response;
  T value;
  explicit operator bool() const noexcept { return response.ok; }
};
}
#endif
#ifdef __cplusplus
extern "C" {
#endif
typedef struct {
  int64_t value;
  bool set;
} ts_number;
#define TS_NUM(x)                                                              \
  TS_INIT(ts_number) { x, true }
typedef enum {
  TS_EQ,
  TS_NEQ,
  TS_GT,
  TS_GTE,
  TS_LT,
  TS_LTE,
  TS_IN,
  TS_NOT_IN,
  TS_CONTAINS,
  TS_ICONTAINS,
  TS_STARTS_WITH,
  TS_ENDS_WITH,
  TS_ARRAY_CONTAINS,
  TS_IS_NULL,
  TS_EXISTS,
  TS_AND,
  TS_OR,
  TS_NOT
} ts_operator;
ts_str ts_filter(ts_operator op, ts_str field, ts_str value);
ts_number ts_read_number(ts_json n);
ts_str ts_asset(ts_request request, ts_str bundle, ts_str file);
static inline ts_json ts_user(ts_request r) {
  return ts_get(ts_get(r.meta, TS("user")), TS("id"));
}
static inline ts_str ts_cookie(ts_request r, ts_str k) {
  return ts_text(ts_get(ts_get(r.meta, TS("cookies")), k));
}
ts_str ts_form(ts_request r, ts_str key);
ts_str ts_header(ts_request r, ts_str key);
ts_str ts_sign_in_url(ts_str page);
ts_str ts_sign_out_url(ts_str page);
ts_response ts_proxy_transform(ts_str url, ts_str method, ts_str secret_headers,
                               ts_str body, ts_str transform);
#ifdef __cplusplus
}
#endif
#ifdef __cplusplus
#undef TS_EXPORT
#define TS_EXPORT(name, handler)                                               \
  __attribute__((export_name(#name))) int ts_export_##name() {                 \
    terra::Arena arena;                                                        \
    return ts_invoke(handler);                                                 \
  }
extern "C" {
#endif
#define TS_REQUIRE_USER(req)                                                   \
  do {                                                                         \
    if (!ts_user(req))                                                         \
      return ts_plain(401, TS("unauthorized"));                                \
  } while (0)
typedef struct {
  uint32_t idle, every;
  ts_str nonce;
} ts_auto_update_options;

static inline ts_str ts_auto_update_script(ts_request r, ts_auto_update_options o) {
  ts_str mount = ts_text(ts_get(r.meta, TS("mount")));
  while (mount.len && mount.ptr[mount.len - 1] == '/') mount.len--;
  ts_str tag = ts_concat(TS("<script defer src=\""), ts_escape(mount));
  tag = ts_concat(tag, TS("/_ts/u.js"));
  if (o.idle)
    tag = ts_concat(ts_concat(tag, TS("\" data-idle=\"")), ts_integer(o.idle));
  if (o.every)
    tag = ts_concat(ts_concat(tag, TS("\" data-every=\"")), ts_integer(o.every));
  if (o.nonce.len)
    tag = ts_concat(ts_concat(tag, TS("\" nonce=\"")), ts_escape(o.nonce));
  return ts_concat(tag, TS("\"></script>"));
}

static inline ts_str ts_sign_in(ts_request r) {
  return ts_asset(r, TS(""), TS("_auth/login"));
}
static inline ts_str ts_sign_out(ts_request r) {
  return ts_asset(r, TS(""), TS("_auth/logout"));
}
ts_response ts_page(ts_str html, ts_str cache_control, ts_str tags,
                    ts_str cookies);
ts_str ts_set_cookie(ts_str name, ts_str value, ts_str path);
ts_response ts_live(ts_str render, ts_str room, ts_str signals, ts_str html);
ts_response ts_proxy(ts_str url, ts_str method, ts_str secret_headers,
                     ts_str body);
ts_response ts_socket(ts_str rooms, ts_str state);
ts_str ts_elements(ts_str html, ts_str selector);
ts_str ts_action(ts_str type, ts_str room, ts_str data);
#ifdef __cplusplus
}
#endif
#define TS_GENERATED_CLIENTS
#if defined(__wasm__) || defined(TS_NATIVE_HOST)
#ifdef __cplusplus
#define TS_DEFAULT = {}
#else
#define TS_DEFAULT
#endif
#ifdef __cplusplus
extern "C" {
#endif
TS_MODULE(ts_db);
TS_MODULE(ts_files);
TS_MODULE(ts_queues);
TS_MODULE(ts_jobs);
TS_MODULE(ts_auth);
TS_MODULE(ts_secrets);
TS_MODULE(ts_http_fetch);
TS_MODULE(ts_crypto);
TS_MODULE(ts_realtime);
TS_MODULE(ts_log);
TS_MODULE(ts_app_call);
TS_MODULE(ts_telemetry);
typedef struct { ts_str id; ts_str method; ts_str path; ts_str query; ts_json headers; ts_json cookies; ts_str host; ts_str scheme; ts_str mount; ts_str ip; ts_str app; ts_str version; ts_json uploads; ts_json fields; ts_str time; ts_json shared_assets; ts_json user; ts_json tenant; ts_json instance; } ts_handle_input;
static inline ts_handle_input ts_handle_input_read(ts_json root){return TS_INIT(ts_handle_input){ts_text(ts_get(root,TS("id"))),ts_text(ts_get(root,TS("method"))),ts_text(ts_get(root,TS("path"))),ts_text(ts_get(root,TS("query"))),ts_get(root,TS("headers")),ts_get(root,TS("cookies")),ts_text(ts_get(root,TS("host"))),ts_text(ts_get(root,TS("scheme"))),ts_text(ts_get(root,TS("mount"))),ts_text(ts_get(root,TS("ip"))),ts_text(ts_get(root,TS("app"))),ts_text(ts_get(root,TS("version"))),ts_get(root,TS("uploads")),ts_get(root,TS("fields")),ts_text(ts_get(root,TS("time"))),ts_get(root,TS("sharedAssets")),ts_get(root,TS("user")),ts_get(root,TS("tenant")),ts_get(root,TS("instance"))};}
typedef struct { ts_number status; ts_str headers; ts_str cookies; ts_str directive; } ts_handle_output;
static inline ts_str ts_handle_output_write(ts_handle_output a){const ts_str empty={NULL,0};(void)empty;(void)a;ts_field f[]={{TS("status"),a.status.set?ts_integer(a.status.value):empty},{TS("headers"),a.headers},{TS("cookies"),a.cookies},{TS("directive"),a.directive}};return ts_object(f,4);}
typedef struct { ts_str id; ts_str method; ts_str path; ts_str query; ts_json headers; ts_json cookies; ts_str host; ts_str scheme; ts_str mount; ts_str ip; ts_str app; ts_str version; ts_json uploads; ts_json fields; ts_str time; ts_json shared_assets; ts_json user; ts_json tenant; ts_json instance; } ts_before_upload_input;
static inline ts_before_upload_input ts_before_upload_input_read(ts_json root){return TS_INIT(ts_before_upload_input){ts_text(ts_get(root,TS("id"))),ts_text(ts_get(root,TS("method"))),ts_text(ts_get(root,TS("path"))),ts_text(ts_get(root,TS("query"))),ts_get(root,TS("headers")),ts_get(root,TS("cookies")),ts_text(ts_get(root,TS("host"))),ts_text(ts_get(root,TS("scheme"))),ts_text(ts_get(root,TS("mount"))),ts_text(ts_get(root,TS("ip"))),ts_text(ts_get(root,TS("app"))),ts_text(ts_get(root,TS("version"))),ts_get(root,TS("uploads")),ts_get(root,TS("fields")),ts_text(ts_get(root,TS("time"))),ts_get(root,TS("sharedAssets")),ts_get(root,TS("user")),ts_get(root,TS("tenant")),ts_get(root,TS("instance"))};}
typedef struct { ts_number status; ts_str headers; ts_str cookies; ts_str directive; } ts_before_upload_output;
static inline ts_str ts_before_upload_output_write(ts_before_upload_output a){const ts_str empty={NULL,0};(void)empty;(void)a;ts_field f[]={{TS("status"),a.status.set?ts_integer(a.status.value):empty},{TS("headers"),a.headers},{TS("cookies"),a.cookies},{TS("directive"),a.directive}};return ts_object(f,4);}
typedef struct { ts_str id; ts_str method; ts_str path; ts_str query; ts_json headers; ts_json cookies; ts_str host; ts_str scheme; ts_str mount; ts_str ip; ts_str app; ts_str version; ts_json uploads; ts_json fields; ts_str time; ts_json shared_assets; ts_json user; ts_json tenant; ts_json instance; } ts_on_ws_connect_input;
static inline ts_on_ws_connect_input ts_on_ws_connect_input_read(ts_json root){return TS_INIT(ts_on_ws_connect_input){ts_text(ts_get(root,TS("id"))),ts_text(ts_get(root,TS("method"))),ts_text(ts_get(root,TS("path"))),ts_text(ts_get(root,TS("query"))),ts_get(root,TS("headers")),ts_get(root,TS("cookies")),ts_text(ts_get(root,TS("host"))),ts_text(ts_get(root,TS("scheme"))),ts_text(ts_get(root,TS("mount"))),ts_text(ts_get(root,TS("ip"))),ts_text(ts_get(root,TS("app"))),ts_text(ts_get(root,TS("version"))),ts_get(root,TS("uploads")),ts_get(root,TS("fields")),ts_text(ts_get(root,TS("time"))),ts_get(root,TS("sharedAssets")),ts_get(root,TS("user")),ts_get(root,TS("tenant")),ts_get(root,TS("instance"))};}
typedef struct { ts_number status; ts_str headers; ts_str cookies; ts_str directive; } ts_on_ws_connect_output;
static inline ts_str ts_on_ws_connect_output_write(ts_on_ws_connect_output a){const ts_str empty={NULL,0};(void)empty;(void)a;ts_field f[]={{TS("status"),a.status.set?ts_integer(a.status.value):empty},{TS("headers"),a.headers},{TS("cookies"),a.cookies},{TS("directive"),a.directive}};return ts_object(f,4);}
typedef struct { ts_str connection; ts_json rooms; ts_json state; ts_number binary; ts_json user; ts_json tenant; ts_json instance; } ts_on_ws_message_input;
static inline ts_on_ws_message_input ts_on_ws_message_input_read(ts_json root){return TS_INIT(ts_on_ws_message_input){ts_text(ts_get(root,TS("connection"))),ts_get(root,TS("rooms")),ts_get(root,TS("state")),ts_read_number(ts_get(root,TS("binary"))),ts_get(root,TS("user")),ts_get(root,TS("tenant")),ts_get(root,TS("instance"))};}
typedef struct { ts_str actions; ts_str state; ts_str parts; } ts_on_ws_message_output;
static inline ts_str ts_on_ws_message_output_write(ts_on_ws_message_output a){const ts_str empty={NULL,0};(void)empty;(void)a;ts_field f[]={{TS("actions"),a.actions},{TS("state"),a.state},{TS("parts"),a.parts}};return ts_object(f,3);}
typedef struct { ts_str connection; ts_json rooms; ts_json state; ts_number code; ts_json instance; } ts_on_ws_close_input;
static inline ts_on_ws_close_input ts_on_ws_close_input_read(ts_json root){return TS_INIT(ts_on_ws_close_input){ts_text(ts_get(root,TS("connection"))),ts_get(root,TS("rooms")),ts_get(root,TS("state")),ts_read_number(ts_get(root,TS("code"))),ts_get(root,TS("instance"))};}
typedef struct { ts_str actions; ts_str state; ts_str parts; } ts_on_ws_close_output;
static inline ts_str ts_on_ws_close_output_write(ts_on_ws_close_output a){const ts_str empty={NULL,0};(void)empty;(void)a;ts_field f[]={{TS("actions"),a.actions},{TS("state"),a.state},{TS("parts"),a.parts}};return ts_object(f,3);}
typedef struct { ts_str event; ts_json changes; ts_json message; ts_json state; ts_str path; ts_str query; ts_str version; ts_json user; ts_json tenant; ts_json instance; ts_str room; } ts_render_input;
static inline ts_render_input ts_render_input_read(ts_json root){return TS_INIT(ts_render_input){ts_text(ts_get(root,TS("event"))),ts_get(root,TS("changes")),ts_get(root,TS("message")),ts_get(root,TS("state")),ts_text(ts_get(root,TS("path"))),ts_text(ts_get(root,TS("query"))),ts_text(ts_get(root,TS("version"))),ts_get(root,TS("user")),ts_get(root,TS("tenant")),ts_get(root,TS("instance")),ts_text(ts_get(root,TS("room")))};}
typedef struct { ts_str events; ts_str state; } ts_render_output;
static inline ts_str ts_render_output_write(ts_render_output a){const ts_str empty={NULL,0};(void)empty;(void)a;ts_field f[]={{TS("events"),a.events},{TS("state"),a.state}};return ts_object(f,2);}
typedef struct { ts_str event; ts_str data; ts_number index; ts_json state; ts_json instance; } ts_transform_input;
static inline ts_transform_input ts_transform_input_read(ts_json root){return TS_INIT(ts_transform_input){ts_text(ts_get(root,TS("event"))),ts_text(ts_get(root,TS("data"))),ts_read_number(ts_get(root,TS("index"))),ts_get(root,TS("state")),ts_get(root,TS("instance"))};}
typedef struct { ts_str events; ts_str state; ts_number done; } ts_transform_output;
static inline ts_str ts_transform_output_write(ts_transform_output a){const ts_str empty={NULL,0};(void)empty;(void)a;ts_field f[]={{TS("events"),a.events},{TS("state"),a.state},{TS("done"),a.done.set?(a.done.value?TS("true"):TS("false")):empty}};return ts_object(f,3);}
typedef struct { ts_str queue; ts_str id; ts_number attempt; ts_json payload; ts_json instance; ts_json tenant; } ts_on_queue_message_input;
static inline ts_on_queue_message_input ts_on_queue_message_input_read(ts_json root){return TS_INIT(ts_on_queue_message_input){ts_text(ts_get(root,TS("queue"))),ts_text(ts_get(root,TS("id"))),ts_read_number(ts_get(root,TS("attempt"))),ts_get(root,TS("payload")),ts_get(root,TS("instance")),ts_get(root,TS("tenant"))};}
typedef struct { ts_number ok; } ts_on_queue_message_output;
static inline ts_str ts_on_queue_message_output_write(ts_on_queue_message_output a){const ts_str empty={NULL,0};(void)empty;(void)a;ts_field f[]={{TS("ok"),a.ok.set?(a.ok.value?TS("true"):TS("false")):empty}};return ts_object(f,1);}
typedef struct { ts_str id; ts_str export_; ts_number attempt; ts_json payload; ts_str due_at; ts_json instance; ts_json tenant; } ts_on_job_input;
static inline ts_on_job_input ts_on_job_input_read(ts_json root){return TS_INIT(ts_on_job_input){ts_text(ts_get(root,TS("id"))),ts_text(ts_get(root,TS("export"))),ts_read_number(ts_get(root,TS("attempt"))),ts_get(root,TS("payload")),ts_text(ts_get(root,TS("dueAt"))),ts_get(root,TS("instance")),ts_get(root,TS("tenant"))};}
typedef struct { ts_number ok; } ts_on_job_output;
static inline ts_str ts_on_job_output_write(ts_on_job_output a){const ts_str empty={NULL,0};(void)empty;(void)a;ts_field f[]={{TS("ok"),a.ok.set?(a.ok.value?TS("true"):TS("false")):empty}};return ts_object(f,1);}
typedef struct { ts_str name; ts_str scheduled_at; ts_number attempt; ts_json tenant; ts_json instance; } ts_on_cron_input;
static inline ts_on_cron_input ts_on_cron_input_read(ts_json root){return TS_INIT(ts_on_cron_input){ts_text(ts_get(root,TS("name"))),ts_text(ts_get(root,TS("scheduledAt"))),ts_read_number(ts_get(root,TS("attempt"))),ts_get(root,TS("tenant")),ts_get(root,TS("instance"))};}
typedef struct { ts_number ok; } ts_on_cron_output;
static inline ts_str ts_on_cron_output_write(ts_on_cron_output a){const ts_str empty={NULL,0};(void)empty;(void)a;ts_field f[]={{TS("ok"),a.ok.set?(a.ok.value?TS("true"):TS("false")):empty}};return ts_object(f,1);}
typedef struct { ts_json tenant; ts_str version; ts_json instance; } ts_on_start_input;
static inline ts_on_start_input ts_on_start_input_read(ts_json root){return TS_INIT(ts_on_start_input){ts_get(root,TS("tenant")),ts_text(ts_get(root,TS("version"))),ts_get(root,TS("instance"))};}
typedef struct { ts_number ok; } ts_on_start_output;
static inline ts_str ts_on_start_output_write(ts_on_start_output a){const ts_str empty={NULL,0};(void)empty;(void)a;ts_field f[]={{TS("ok"),a.ok.set?(a.ok.value?TS("true"):TS("false")):empty}};return ts_object(f,1);}
typedef struct { ts_str reason; } ts_on_stop_input;
static inline ts_on_stop_input ts_on_stop_input_read(ts_json root){return TS_INIT(ts_on_stop_input){ts_text(ts_get(root,TS("reason")))};}
typedef struct { ts_number ok; } ts_on_stop_output;
static inline ts_str ts_on_stop_output_write(ts_on_stop_output a){const ts_str empty={NULL,0};(void)empty;(void)a;ts_field f[]={{TS("ok"),a.ok.set?(a.ok.value?TS("true"):TS("false")):empty}};return ts_object(f,1);}
typedef struct { ts_str reference; ts_str page; ts_json user; ts_json tenant; ts_json instance; } ts_payment_quote_input;
static inline ts_payment_quote_input ts_payment_quote_input_read(ts_json root){return TS_INIT(ts_payment_quote_input){ts_text(ts_get(root,TS("reference"))),ts_text(ts_get(root,TS("page"))),ts_get(root,TS("user")),ts_get(root,TS("tenant")),ts_get(root,TS("instance"))};}
typedef struct { ts_str reference; ts_number amount; ts_str currency; ts_str title; ts_str language; ts_number status; } ts_payment_quote_output;
static inline ts_str ts_payment_quote_output_write(ts_payment_quote_output a){const ts_str empty={NULL,0};(void)empty;(void)a;ts_field f[]={{TS("reference"),a.reference.ptr?ts_quote(a.reference):empty},{TS("amount"),a.amount.set?ts_integer(a.amount.value):empty},{TS("currency"),a.currency.ptr?ts_quote(a.currency):empty},{TS("title"),a.title.ptr?ts_quote(a.title):empty},{TS("language"),a.language.ptr?ts_quote(a.language):empty},{TS("status"),a.status.set?ts_integer(a.status.value):empty}};return ts_object(f,6);}
typedef struct { ts_str reference; ts_str receipt; ts_number amount; ts_str currency; ts_str mode; ts_str user_id; ts_str page; ts_str invocation_id; ts_json instance; ts_json tenant; } ts_payment_confirm_input;
static inline ts_payment_confirm_input ts_payment_confirm_input_read(ts_json root){return TS_INIT(ts_payment_confirm_input){ts_text(ts_get(root,TS("reference"))),ts_text(ts_get(root,TS("receipt"))),ts_read_number(ts_get(root,TS("amount"))),ts_text(ts_get(root,TS("currency"))),ts_text(ts_get(root,TS("mode"))),ts_text(ts_get(root,TS("userId"))),ts_text(ts_get(root,TS("page"))),ts_text(ts_get(root,TS("invocationId"))),ts_get(root,TS("instance")),ts_get(root,TS("tenant"))};}
typedef struct { ts_number status; ts_str reference; ts_str receipt; ts_number amount; ts_str currency; } ts_payment_confirm_output;
static inline ts_str ts_payment_confirm_output_write(ts_payment_confirm_output a){const ts_str empty={NULL,0};(void)empty;(void)a;ts_field f[]={{TS("status"),a.status.set?ts_integer(a.status.value):empty},{TS("reference"),a.reference.ptr?ts_quote(a.reference):empty},{TS("receipt"),a.receipt.ptr?ts_quote(a.receipt):empty},{TS("amount"),a.amount.set?ts_integer(a.amount.value):empty},{TS("currency"),a.currency.ptr?ts_quote(a.currency):empty}};return ts_object(f,5);}
typedef struct { ts_json instance; } ts_describe_manifest_input;
static inline ts_describe_manifest_input ts_describe_manifest_input_read(ts_json root){return TS_INIT(ts_describe_manifest_input){ts_get(root,TS("instance"))};}
typedef struct { ts_str menu; ts_str permissions; ts_str tools; } ts_describe_manifest_output;
static inline ts_str ts_describe_manifest_output_write(ts_describe_manifest_output a){const ts_str empty={NULL,0};(void)empty;(void)a;ts_field f[]={{TS("menu"),a.menu},{TS("permissions"),a.permissions},{TS("tools"),a.tools}};return ts_object(f,3);}
typedef struct { ts_json payload; ts_json caller; ts_json user; ts_json tenant; ts_json instance; } ts_handle_tool_input;
static inline ts_handle_tool_input ts_handle_tool_input_read(ts_json root){return TS_INIT(ts_handle_tool_input){ts_get(root,TS("payload")),ts_get(root,TS("caller")),ts_get(root,TS("user")),ts_get(root,TS("tenant")),ts_get(root,TS("instance"))};}
typedef struct { ts_str result; } ts_handle_tool_output;
static inline ts_str ts_handle_tool_output_write(ts_handle_tool_output a){const ts_str empty={NULL,0};(void)empty;(void)a;ts_field f[]={{TS("result"),a.result}};return ts_object(f,1);}
typedef struct ts_db_insert_args { ts_str database TS_DEFAULT; ts_str collection TS_DEFAULT; ts_str id TS_DEFAULT; ts_str data TS_DEFAULT; } ts_db_insert_args;
typedef struct { ts_str id; ts_str created_at; ts_str updated_at; ts_json data; } ts_db_insert_value;
static inline ts_db_insert_value ts_db_insert_value_read(ts_json root){return TS_INIT(ts_db_insert_value){ts_text(ts_get(root,TS("id"))),ts_text(ts_get(root,TS("createdAt"))),ts_text(ts_get(root,TS("updatedAt"))),ts_get(root,TS("data"))};}
typedef struct { ts_result response; ts_db_insert_value value; } ts_db_insert_result;
static inline ts_db_insert_result ts_db_insert(ts_db_insert_args a){
const ts_str empty={NULL,0};(void)empty;ts_field f[]={{TS("op"),TS("\"insert\"")},{TS("database"),a.database.ptr?ts_quote(a.database):empty},{TS("collection"),a.collection.ptr?ts_quote(a.collection):empty},{TS("id"),a.id.ptr?ts_quote(a.id):empty},{TS("data"),a.data}};
ts_result r=ts_call(ts_import_ts_db,ts_object(f,5),empty);return TS_INIT(ts_db_insert_result){r,ts_db_insert_value_read(r.value)};}
typedef struct ts_db_get_args { ts_str database TS_DEFAULT; ts_str collection TS_DEFAULT; ts_str id TS_DEFAULT; ts_str select TS_DEFAULT; ts_str include TS_DEFAULT; } ts_db_get_args;
typedef struct { ts_str id; ts_str created_at; ts_str updated_at; ts_json data; } ts_db_get_value;
static inline ts_db_get_value ts_db_get_value_read(ts_json root){return TS_INIT(ts_db_get_value){ts_text(ts_get(root,TS("id"))),ts_text(ts_get(root,TS("createdAt"))),ts_text(ts_get(root,TS("updatedAt"))),ts_get(root,TS("data"))};}
typedef struct { ts_result response; ts_db_get_value value; } ts_db_get_result;
static inline ts_db_get_result ts_db_get(ts_db_get_args a){
const ts_str empty={NULL,0};(void)empty;ts_field f[]={{TS("op"),TS("\"get\"")},{TS("database"),a.database.ptr?ts_quote(a.database):empty},{TS("collection"),a.collection.ptr?ts_quote(a.collection):empty},{TS("id"),a.id.ptr?ts_quote(a.id):empty},{TS("select"),a.select},{TS("include"),a.include}};
ts_result r=ts_call(ts_import_ts_db,ts_object(f,6),empty);return TS_INIT(ts_db_get_result){r,ts_db_get_value_read(r.value)};}
typedef struct ts_db_get_many_args { ts_str database TS_DEFAULT; ts_str collection TS_DEFAULT; ts_str ids TS_DEFAULT; ts_str select TS_DEFAULT; ts_str include TS_DEFAULT; } ts_db_get_many_args;
typedef struct { ts_json raw; } ts_db_get_many_value;
static inline ts_db_get_many_value ts_db_get_many_value_read(ts_json root){return TS_INIT(ts_db_get_many_value){root};}
typedef struct { ts_result response; ts_db_get_many_value value; } ts_db_get_many_result;
static inline ts_db_get_many_result ts_db_get_many(ts_db_get_many_args a){
const ts_str empty={NULL,0};(void)empty;ts_field f[]={{TS("op"),TS("\"getMany\"")},{TS("database"),a.database.ptr?ts_quote(a.database):empty},{TS("collection"),a.collection.ptr?ts_quote(a.collection):empty},{TS("ids"),a.ids},{TS("select"),a.select},{TS("include"),a.include}};
ts_result r=ts_call(ts_import_ts_db,ts_object(f,6),empty);return TS_INIT(ts_db_get_many_result){r,ts_db_get_many_value_read(r.value)};}
typedef struct ts_db_query_args { ts_str database TS_DEFAULT; ts_str collection TS_DEFAULT; ts_str select TS_DEFAULT; ts_str include TS_DEFAULT; ts_str where TS_DEFAULT; ts_str sort TS_DEFAULT; ts_number limit TS_DEFAULT; ts_number offset TS_DEFAULT; ts_str cursor TS_DEFAULT; ts_number total TS_DEFAULT; ts_number include_total TS_DEFAULT; } ts_db_query_args;
typedef struct { ts_json items; ts_number total; ts_number limit; ts_number offset; ts_str next_cursor; } ts_db_query_value;
static inline ts_db_query_value ts_db_query_value_read(ts_json root){return TS_INIT(ts_db_query_value){ts_get(root,TS("items")),ts_read_number(ts_get(root,TS("total"))),ts_read_number(ts_get(root,TS("limit"))),ts_read_number(ts_get(root,TS("offset"))),ts_text(ts_get(root,TS("nextCursor")))};}
typedef struct { ts_result response; ts_db_query_value value; } ts_db_query_result;
static inline ts_db_query_result ts_db_query(ts_db_query_args a){
const ts_str empty={NULL,0};(void)empty;ts_field f[]={{TS("op"),TS("\"query\"")},{TS("database"),a.database.ptr?ts_quote(a.database):empty},{TS("collection"),a.collection.ptr?ts_quote(a.collection):empty},{TS("select"),a.select},{TS("include"),a.include},{TS("where"),a.where},{TS("sort"),a.sort},{TS("limit"),a.limit.set?ts_integer(a.limit.value):empty},{TS("offset"),a.offset.set?ts_integer(a.offset.value):empty},{TS("cursor"),a.cursor.ptr?ts_quote(a.cursor):empty},{TS("total"),a.total.set?(a.total.value?TS("true"):TS("false")):empty},{TS("includeTotal"),a.include_total.set?(a.include_total.value?TS("true"):TS("false")):empty}};
ts_result r=ts_call(ts_import_ts_db,ts_object(f,12),empty);return TS_INIT(ts_db_query_result){r,ts_db_query_value_read(r.value)};}
typedef struct ts_db_search_args { ts_str database TS_DEFAULT; ts_str collection TS_DEFAULT; ts_str query TS_DEFAULT; ts_str select TS_DEFAULT; ts_str include TS_DEFAULT; ts_str where TS_DEFAULT; ts_number limit TS_DEFAULT; ts_number offset TS_DEFAULT; ts_number include_total TS_DEFAULT; } ts_db_search_args;
typedef struct { ts_json items; ts_number total; ts_number limit; ts_number offset; ts_str next_cursor; } ts_db_search_value;
static inline ts_db_search_value ts_db_search_value_read(ts_json root){return TS_INIT(ts_db_search_value){ts_get(root,TS("items")),ts_read_number(ts_get(root,TS("total"))),ts_read_number(ts_get(root,TS("limit"))),ts_read_number(ts_get(root,TS("offset"))),ts_text(ts_get(root,TS("nextCursor")))};}
typedef struct { ts_result response; ts_db_search_value value; } ts_db_search_result;
static inline ts_db_search_result ts_db_search(ts_db_search_args a){
const ts_str empty={NULL,0};(void)empty;ts_field f[]={{TS("op"),TS("\"search\"")},{TS("database"),a.database.ptr?ts_quote(a.database):empty},{TS("collection"),a.collection.ptr?ts_quote(a.collection):empty},{TS("query"),a.query.ptr?ts_quote(a.query):empty},{TS("select"),a.select},{TS("include"),a.include},{TS("where"),a.where},{TS("limit"),a.limit.set?ts_integer(a.limit.value):empty},{TS("offset"),a.offset.set?ts_integer(a.offset.value):empty},{TS("includeTotal"),a.include_total.set?(a.include_total.value?TS("true"):TS("false")):empty}};
ts_result r=ts_call(ts_import_ts_db,ts_object(f,10),empty);return TS_INIT(ts_db_search_result){r,ts_db_search_value_read(r.value)};}
typedef struct ts_db_aggregate_args { ts_str database TS_DEFAULT; ts_str collection TS_DEFAULT; ts_str where TS_DEFAULT; ts_str group_by TS_DEFAULT; ts_str metrics TS_DEFAULT; ts_number explain TS_DEFAULT; ts_str numbers TS_DEFAULT; ts_str having TS_DEFAULT; ts_str sort TS_DEFAULT; ts_number limit TS_DEFAULT; ts_str cursor TS_DEFAULT; } ts_db_aggregate_args;
typedef struct { ts_json rows; ts_json plan; ts_str next_cursor; } ts_db_aggregate_value;
static inline ts_db_aggregate_value ts_db_aggregate_value_read(ts_json root){return TS_INIT(ts_db_aggregate_value){ts_get(root,TS("rows")),ts_get(root,TS("plan")),ts_text(ts_get(root,TS("nextCursor")))};}
typedef struct { ts_result response; ts_db_aggregate_value value; } ts_db_aggregate_result;
static inline ts_db_aggregate_result ts_db_aggregate(ts_db_aggregate_args a){
const ts_str empty={NULL,0};(void)empty;ts_field f[]={{TS("op"),TS("\"aggregate\"")},{TS("database"),a.database.ptr?ts_quote(a.database):empty},{TS("collection"),a.collection.ptr?ts_quote(a.collection):empty},{TS("where"),a.where},{TS("groupBy"),a.group_by},{TS("metrics"),a.metrics},{TS("explain"),a.explain.set?(a.explain.value?TS("true"):TS("false")):empty},{TS("numbers"),a.numbers.ptr?ts_quote(a.numbers):empty},{TS("having"),a.having},{TS("sort"),a.sort},{TS("limit"),a.limit.set?ts_integer(a.limit.value):empty},{TS("cursor"),a.cursor.ptr?ts_quote(a.cursor):empty}};
ts_result r=ts_call(ts_import_ts_db,ts_object(f,12),empty);return TS_INIT(ts_db_aggregate_result){r,ts_db_aggregate_value_read(r.value)};}
typedef struct ts_db_vector_search_args { ts_str database TS_DEFAULT; ts_str collection TS_DEFAULT; ts_str field TS_DEFAULT; ts_str vector TS_DEFAULT; ts_str where TS_DEFAULT; ts_number limit TS_DEFAULT; } ts_db_vector_search_args;
typedef struct { ts_json items; } ts_db_vector_search_value;
static inline ts_db_vector_search_value ts_db_vector_search_value_read(ts_json root){return TS_INIT(ts_db_vector_search_value){ts_get(root,TS("items"))};}
typedef struct { ts_result response; ts_db_vector_search_value value; } ts_db_vector_search_result;
static inline ts_db_vector_search_result ts_db_vector_search(ts_db_vector_search_args a){
const ts_str empty={NULL,0};(void)empty;ts_field f[]={{TS("op"),TS("\"vectorSearch\"")},{TS("database"),a.database.ptr?ts_quote(a.database):empty},{TS("collection"),a.collection.ptr?ts_quote(a.collection):empty},{TS("field"),a.field.ptr?ts_quote(a.field):empty},{TS("vector"),a.vector},{TS("where"),a.where},{TS("limit"),a.limit.set?ts_integer(a.limit.value):empty}};
ts_result r=ts_call(ts_import_ts_db,ts_object(f,7),empty);return TS_INIT(ts_db_vector_search_result){r,ts_db_vector_search_value_read(r.value)};}
typedef struct ts_db_update_args { ts_str database TS_DEFAULT; ts_str collection TS_DEFAULT; ts_str id TS_DEFAULT; ts_str data TS_DEFAULT; ts_number replace TS_DEFAULT; ts_str expected_updated_at TS_DEFAULT; } ts_db_update_args;
typedef struct { ts_str id; ts_str created_at; ts_str updated_at; ts_json data; } ts_db_update_value;
static inline ts_db_update_value ts_db_update_value_read(ts_json root){return TS_INIT(ts_db_update_value){ts_text(ts_get(root,TS("id"))),ts_text(ts_get(root,TS("createdAt"))),ts_text(ts_get(root,TS("updatedAt"))),ts_get(root,TS("data"))};}
typedef struct { ts_result response; ts_db_update_value value; } ts_db_update_result;
static inline ts_db_update_result ts_db_update(ts_db_update_args a){
const ts_str empty={NULL,0};(void)empty;ts_field f[]={{TS("op"),TS("\"update\"")},{TS("database"),a.database.ptr?ts_quote(a.database):empty},{TS("collection"),a.collection.ptr?ts_quote(a.collection):empty},{TS("id"),a.id.ptr?ts_quote(a.id):empty},{TS("data"),a.data},{TS("replace"),a.replace.set?(a.replace.value?TS("true"):TS("false")):empty},{TS("expectedUpdatedAt"),a.expected_updated_at.ptr?ts_quote(a.expected_updated_at):empty}};
ts_result r=ts_call(ts_import_ts_db,ts_object(f,7),empty);return TS_INIT(ts_db_update_result){r,ts_db_update_value_read(r.value)};}
typedef struct ts_db_upsert_args { ts_str database TS_DEFAULT; ts_str collection TS_DEFAULT; ts_str id TS_DEFAULT; ts_str data TS_DEFAULT; ts_str expected_updated_at TS_DEFAULT; } ts_db_upsert_args;
typedef struct { ts_str id; ts_str created_at; ts_str updated_at; ts_json data; } ts_db_upsert_value;
static inline ts_db_upsert_value ts_db_upsert_value_read(ts_json root){return TS_INIT(ts_db_upsert_value){ts_text(ts_get(root,TS("id"))),ts_text(ts_get(root,TS("createdAt"))),ts_text(ts_get(root,TS("updatedAt"))),ts_get(root,TS("data"))};}
typedef struct { ts_result response; ts_db_upsert_value value; } ts_db_upsert_result;
static inline ts_db_upsert_result ts_db_upsert(ts_db_upsert_args a){
const ts_str empty={NULL,0};(void)empty;ts_field f[]={{TS("op"),TS("\"upsert\"")},{TS("database"),a.database.ptr?ts_quote(a.database):empty},{TS("collection"),a.collection.ptr?ts_quote(a.collection):empty},{TS("id"),a.id.ptr?ts_quote(a.id):empty},{TS("data"),a.data},{TS("expectedUpdatedAt"),a.expected_updated_at.ptr?ts_quote(a.expected_updated_at):empty}};
ts_result r=ts_call(ts_import_ts_db,ts_object(f,6),empty);return TS_INIT(ts_db_upsert_result){r,ts_db_upsert_value_read(r.value)};}
typedef struct ts_db_delete__args { ts_str database TS_DEFAULT; ts_str collection TS_DEFAULT; ts_str id TS_DEFAULT; ts_str expected_updated_at TS_DEFAULT; } ts_db_delete__args;
typedef struct { ts_number deleted; } ts_db_delete__value;
static inline ts_db_delete__value ts_db_delete__value_read(ts_json root){return TS_INIT(ts_db_delete__value){ts_read_number(ts_get(root,TS("deleted")))};}
typedef struct { ts_result response; ts_db_delete__value value; } ts_db_delete__result;
static inline ts_db_delete__result ts_db_delete_(ts_db_delete__args a){
const ts_str empty={NULL,0};(void)empty;ts_field f[]={{TS("op"),TS("\"delete\"")},{TS("database"),a.database.ptr?ts_quote(a.database):empty},{TS("collection"),a.collection.ptr?ts_quote(a.collection):empty},{TS("id"),a.id.ptr?ts_quote(a.id):empty},{TS("expectedUpdatedAt"),a.expected_updated_at.ptr?ts_quote(a.expected_updated_at):empty}};
ts_result r=ts_call(ts_import_ts_db,ts_object(f,5),empty);return TS_INIT(ts_db_delete__result){r,ts_db_delete__value_read(r.value)};}
typedef struct ts_db_bulk_insert_args { ts_str database TS_DEFAULT; ts_str collection TS_DEFAULT; ts_str items TS_DEFAULT; } ts_db_bulk_insert_args;
typedef struct { ts_number count; ts_json ids; } ts_db_bulk_insert_value;
static inline ts_db_bulk_insert_value ts_db_bulk_insert_value_read(ts_json root){return TS_INIT(ts_db_bulk_insert_value){ts_read_number(ts_get(root,TS("count"))),ts_get(root,TS("ids"))};}
typedef struct { ts_result response; ts_db_bulk_insert_value value; } ts_db_bulk_insert_result;
static inline ts_db_bulk_insert_result ts_db_bulk_insert(ts_db_bulk_insert_args a){
const ts_str empty={NULL,0};(void)empty;ts_field f[]={{TS("op"),TS("\"bulkInsert\"")},{TS("database"),a.database.ptr?ts_quote(a.database):empty},{TS("collection"),a.collection.ptr?ts_quote(a.collection):empty},{TS("items"),a.items}};
ts_result r=ts_call(ts_import_ts_db,ts_object(f,4),empty);return TS_INIT(ts_db_bulk_insert_result){r,ts_db_bulk_insert_value_read(r.value)};}
typedef struct ts_db_bulk_update_args { ts_str database TS_DEFAULT; ts_str collection TS_DEFAULT; ts_str where TS_DEFAULT; ts_str data TS_DEFAULT; } ts_db_bulk_update_args;
typedef struct { ts_number count; } ts_db_bulk_update_value;
static inline ts_db_bulk_update_value ts_db_bulk_update_value_read(ts_json root){return TS_INIT(ts_db_bulk_update_value){ts_read_number(ts_get(root,TS("count")))};}
typedef struct { ts_result response; ts_db_bulk_update_value value; } ts_db_bulk_update_result;
static inline ts_db_bulk_update_result ts_db_bulk_update(ts_db_bulk_update_args a){
const ts_str empty={NULL,0};(void)empty;ts_field f[]={{TS("op"),TS("\"bulkUpdate\"")},{TS("database"),a.database.ptr?ts_quote(a.database):empty},{TS("collection"),a.collection.ptr?ts_quote(a.collection):empty},{TS("where"),a.where},{TS("data"),a.data}};
ts_result r=ts_call(ts_import_ts_db,ts_object(f,5),empty);return TS_INIT(ts_db_bulk_update_result){r,ts_db_bulk_update_value_read(r.value)};}
typedef struct ts_db_bulk_delete_args { ts_str database TS_DEFAULT; ts_str collection TS_DEFAULT; ts_str where TS_DEFAULT; } ts_db_bulk_delete_args;
typedef struct { ts_number count; } ts_db_bulk_delete_value;
static inline ts_db_bulk_delete_value ts_db_bulk_delete_value_read(ts_json root){return TS_INIT(ts_db_bulk_delete_value){ts_read_number(ts_get(root,TS("count")))};}
typedef struct { ts_result response; ts_db_bulk_delete_value value; } ts_db_bulk_delete_result;
static inline ts_db_bulk_delete_result ts_db_bulk_delete(ts_db_bulk_delete_args a){
const ts_str empty={NULL,0};(void)empty;ts_field f[]={{TS("op"),TS("\"bulkDelete\"")},{TS("database"),a.database.ptr?ts_quote(a.database):empty},{TS("collection"),a.collection.ptr?ts_quote(a.collection):empty},{TS("where"),a.where}};
ts_result r=ts_call(ts_import_ts_db,ts_object(f,4),empty);return TS_INIT(ts_db_bulk_delete_result){r,ts_db_bulk_delete_value_read(r.value)};}
typedef struct ts_db_transaction_args { ts_str database TS_DEFAULT; ts_str operations TS_DEFAULT; ts_number return_documents TS_DEFAULT; } ts_db_transaction_args;
typedef struct { ts_json results; } ts_db_transaction_value;
static inline ts_db_transaction_value ts_db_transaction_value_read(ts_json root){return TS_INIT(ts_db_transaction_value){ts_get(root,TS("results"))};}
typedef struct { ts_result response; ts_db_transaction_value value; } ts_db_transaction_result;
static inline ts_db_transaction_result ts_db_transaction(ts_db_transaction_args a){
const ts_str empty={NULL,0};(void)empty;ts_field f[]={{TS("op"),TS("\"transaction\"")},{TS("database"),a.database.ptr?ts_quote(a.database):empty},{TS("operations"),a.operations},{TS("returnDocuments"),a.return_documents.set?(a.return_documents.value?TS("true"):TS("false")):empty}};
ts_result r=ts_call(ts_import_ts_db,ts_object(f,4),empty);return TS_INIT(ts_db_transaction_result){r,ts_db_transaction_value_read(r.value)};}
typedef struct ts_db_tenant_args { ts_str database TS_DEFAULT; ts_str external_id TS_DEFAULT; } ts_db_tenant_args;
typedef struct { ts_str tenant_id; ts_str external_id; ts_str database; } ts_db_tenant_value;
static inline ts_db_tenant_value ts_db_tenant_value_read(ts_json root){return TS_INIT(ts_db_tenant_value){ts_text(ts_get(root,TS("tenantId"))),ts_text(ts_get(root,TS("externalId"))),ts_text(ts_get(root,TS("database")))};}
typedef struct { ts_result response; ts_db_tenant_value value; } ts_db_tenant_result;
static inline ts_db_tenant_result ts_db_tenant(ts_db_tenant_args a){
const ts_str empty={NULL,0};(void)empty;ts_field f[]={{TS("op"),TS("\"tenant\"")},{TS("database"),a.database.ptr?ts_quote(a.database):empty},{TS("externalId"),a.external_id.ptr?ts_quote(a.external_id):empty}};
ts_result r=ts_call(ts_import_ts_db,ts_object(f,3),empty);return TS_INIT(ts_db_tenant_result){r,ts_db_tenant_value_read(r.value)};}
typedef struct ts_files_put_args { ts_str bucket TS_DEFAULT; ts_str key TS_DEFAULT; ts_str content_type TS_DEFAULT; ts_str if_none_match TS_DEFAULT; ts_str body TS_DEFAULT; } ts_files_put_args;
typedef struct { ts_str key; ts_number size_bytes; ts_str sha256; ts_str content_type; ts_str etag; ts_str updated_at; } ts_files_put_value;
static inline ts_files_put_value ts_files_put_value_read(ts_json root){return TS_INIT(ts_files_put_value){ts_text(ts_get(root,TS("key"))),ts_read_number(ts_get(root,TS("sizeBytes"))),ts_text(ts_get(root,TS("sha256"))),ts_text(ts_get(root,TS("contentType"))),ts_text(ts_get(root,TS("etag"))),ts_text(ts_get(root,TS("updatedAt")))};}
typedef struct { ts_result response; ts_files_put_value value; } ts_files_put_result;
static inline ts_files_put_result ts_files_put(ts_files_put_args a){
const ts_str empty={NULL,0};(void)empty;ts_field f[]={{TS("op"),TS("\"put\"")},{TS("bucket"),a.bucket.ptr?ts_quote(a.bucket):empty},{TS("key"),a.key.ptr?ts_quote(a.key):empty},{TS("contentType"),a.content_type.ptr?ts_quote(a.content_type):empty},{TS("ifNoneMatch"),a.if_none_match}};
ts_result r=ts_call(ts_import_ts_files,ts_object(f,5),a.body);return TS_INIT(ts_files_put_result){r,ts_files_put_value_read(r.value)};}
typedef struct ts_files_get_args { ts_str bucket TS_DEFAULT; ts_str key TS_DEFAULT; ts_number offset TS_DEFAULT; ts_number length TS_DEFAULT; } ts_files_get_args;
typedef struct { ts_str key; ts_number size_bytes; ts_str sha256; ts_str content_type; ts_str etag; ts_str updated_at; } ts_files_get_value;
static inline ts_files_get_value ts_files_get_value_read(ts_json root){return TS_INIT(ts_files_get_value){ts_text(ts_get(root,TS("key"))),ts_read_number(ts_get(root,TS("sizeBytes"))),ts_text(ts_get(root,TS("sha256"))),ts_text(ts_get(root,TS("contentType"))),ts_text(ts_get(root,TS("etag"))),ts_text(ts_get(root,TS("updatedAt")))};}
typedef struct { ts_result response; ts_files_get_value value; } ts_files_get_result;
static inline ts_files_get_result ts_files_get(ts_files_get_args a){
const ts_str empty={NULL,0};(void)empty;ts_field f[]={{TS("op"),TS("\"get\"")},{TS("bucket"),a.bucket.ptr?ts_quote(a.bucket):empty},{TS("key"),a.key.ptr?ts_quote(a.key):empty},{TS("offset"),a.offset.set?ts_integer(a.offset.value):empty},{TS("length"),a.length.set?ts_integer(a.length.value):empty}};
ts_result r=ts_call(ts_import_ts_files,ts_object(f,5),empty);return TS_INIT(ts_files_get_result){r,ts_files_get_value_read(r.value)};}
typedef struct ts_files_head_args { ts_str bucket TS_DEFAULT; ts_str key TS_DEFAULT; } ts_files_head_args;
typedef struct { ts_str key; ts_number size_bytes; ts_str sha256; ts_str content_type; ts_str etag; ts_str updated_at; } ts_files_head_value;
static inline ts_files_head_value ts_files_head_value_read(ts_json root){return TS_INIT(ts_files_head_value){ts_text(ts_get(root,TS("key"))),ts_read_number(ts_get(root,TS("sizeBytes"))),ts_text(ts_get(root,TS("sha256"))),ts_text(ts_get(root,TS("contentType"))),ts_text(ts_get(root,TS("etag"))),ts_text(ts_get(root,TS("updatedAt")))};}
typedef struct { ts_result response; ts_files_head_value value; } ts_files_head_result;
static inline ts_files_head_result ts_files_head(ts_files_head_args a){
const ts_str empty={NULL,0};(void)empty;ts_field f[]={{TS("op"),TS("\"head\"")},{TS("bucket"),a.bucket.ptr?ts_quote(a.bucket):empty},{TS("key"),a.key.ptr?ts_quote(a.key):empty}};
ts_result r=ts_call(ts_import_ts_files,ts_object(f,3),empty);return TS_INIT(ts_files_head_result){r,ts_files_head_value_read(r.value)};}
typedef struct ts_files_list_args { ts_str bucket TS_DEFAULT; ts_str prefix TS_DEFAULT; ts_number limit TS_DEFAULT; ts_str cursor TS_DEFAULT; } ts_files_list_args;
typedef struct { ts_json items; ts_str next_cursor; } ts_files_list_value;
static inline ts_files_list_value ts_files_list_value_read(ts_json root){return TS_INIT(ts_files_list_value){ts_get(root,TS("items")),ts_text(ts_get(root,TS("nextCursor")))};}
typedef struct { ts_result response; ts_files_list_value value; } ts_files_list_result;
static inline ts_files_list_result ts_files_list(ts_files_list_args a){
const ts_str empty={NULL,0};(void)empty;ts_field f[]={{TS("op"),TS("\"list\"")},{TS("bucket"),a.bucket.ptr?ts_quote(a.bucket):empty},{TS("prefix"),a.prefix.ptr?ts_quote(a.prefix):empty},{TS("limit"),a.limit.set?ts_integer(a.limit.value):empty},{TS("cursor"),a.cursor.ptr?ts_quote(a.cursor):empty}};
ts_result r=ts_call(ts_import_ts_files,ts_object(f,5),empty);return TS_INIT(ts_files_list_result){r,ts_files_list_value_read(r.value)};}
typedef struct ts_files_delete__args { ts_str bucket TS_DEFAULT; ts_str key TS_DEFAULT; } ts_files_delete__args;
typedef struct { ts_number deleted; } ts_files_delete__value;
static inline ts_files_delete__value ts_files_delete__value_read(ts_json root){return TS_INIT(ts_files_delete__value){ts_read_number(ts_get(root,TS("deleted")))};}
typedef struct { ts_result response; ts_files_delete__value value; } ts_files_delete__result;
static inline ts_files_delete__result ts_files_delete_(ts_files_delete__args a){
const ts_str empty={NULL,0};(void)empty;ts_field f[]={{TS("op"),TS("\"delete\"")},{TS("bucket"),a.bucket.ptr?ts_quote(a.bucket):empty},{TS("key"),a.key.ptr?ts_quote(a.key):empty}};
ts_result r=ts_call(ts_import_ts_files,ts_object(f,3),empty);return TS_INIT(ts_files_delete__result){r,ts_files_delete__value_read(r.value)};}
typedef struct ts_queues_send_args { ts_str database TS_DEFAULT; ts_str queue TS_DEFAULT; ts_str payload TS_DEFAULT; ts_str delay_seconds TS_DEFAULT; ts_str dedupe_key TS_DEFAULT; } ts_queues_send_args;
typedef struct { ts_str id; ts_str visible_at; ts_number deduplicated; ts_str state; } ts_queues_send_value;
static inline ts_queues_send_value ts_queues_send_value_read(ts_json root){return TS_INIT(ts_queues_send_value){ts_text(ts_get(root,TS("id"))),ts_text(ts_get(root,TS("visibleAt"))),ts_read_number(ts_get(root,TS("deduplicated"))),ts_text(ts_get(root,TS("state")))};}
typedef struct { ts_result response; ts_queues_send_value value; } ts_queues_send_result;
static inline ts_queues_send_result ts_queues_send(ts_queues_send_args a){
const ts_str empty={NULL,0};(void)empty;ts_field f[]={{TS("op"),TS("\"send\"")},{TS("database"),a.database.ptr?ts_quote(a.database):empty},{TS("queue"),a.queue.ptr?ts_quote(a.queue):empty},{TS("payload"),a.payload},{TS("delaySeconds"),a.delay_seconds},{TS("dedupeKey"),a.dedupe_key.ptr?ts_quote(a.dedupe_key):empty}};
ts_result r=ts_call(ts_import_ts_queues,ts_object(f,6),empty);return TS_INIT(ts_queues_send_result){r,ts_queues_send_value_read(r.value)};}
typedef struct ts_queues_receive_args { ts_str database TS_DEFAULT; ts_str queue TS_DEFAULT; ts_number max TS_DEFAULT; ts_str lease_seconds TS_DEFAULT; } ts_queues_receive_args;
typedef struct { ts_json messages; } ts_queues_receive_value;
static inline ts_queues_receive_value ts_queues_receive_value_read(ts_json root){return TS_INIT(ts_queues_receive_value){ts_get(root,TS("messages"))};}
typedef struct { ts_result response; ts_queues_receive_value value; } ts_queues_receive_result;
static inline ts_queues_receive_result ts_queues_receive(ts_queues_receive_args a){
const ts_str empty={NULL,0};(void)empty;ts_field f[]={{TS("op"),TS("\"receive\"")},{TS("database"),a.database.ptr?ts_quote(a.database):empty},{TS("queue"),a.queue.ptr?ts_quote(a.queue):empty},{TS("max"),a.max.set?ts_integer(a.max.value):empty},{TS("leaseSeconds"),a.lease_seconds}};
ts_result r=ts_call(ts_import_ts_queues,ts_object(f,5),empty);return TS_INIT(ts_queues_receive_result){r,ts_queues_receive_value_read(r.value)};}
typedef struct ts_queues_ack_args { ts_str database TS_DEFAULT; ts_str queue TS_DEFAULT; ts_str id TS_DEFAULT; ts_str lease TS_DEFAULT; } ts_queues_ack_args;
typedef struct { ts_str id; ts_number acked; } ts_queues_ack_value;
static inline ts_queues_ack_value ts_queues_ack_value_read(ts_json root){return TS_INIT(ts_queues_ack_value){ts_text(ts_get(root,TS("id"))),ts_read_number(ts_get(root,TS("acked")))};}
typedef struct { ts_result response; ts_queues_ack_value value; } ts_queues_ack_result;
static inline ts_queues_ack_result ts_queues_ack(ts_queues_ack_args a){
const ts_str empty={NULL,0};(void)empty;ts_field f[]={{TS("op"),TS("\"ack\"")},{TS("database"),a.database.ptr?ts_quote(a.database):empty},{TS("queue"),a.queue.ptr?ts_quote(a.queue):empty},{TS("id"),a.id.ptr?ts_quote(a.id):empty},{TS("lease"),a.lease.ptr?ts_quote(a.lease):empty}};
ts_result r=ts_call(ts_import_ts_queues,ts_object(f,5),empty);return TS_INIT(ts_queues_ack_result){r,ts_queues_ack_value_read(r.value)};}
typedef struct ts_queues_retry_args { ts_str database TS_DEFAULT; ts_str queue TS_DEFAULT; ts_str id TS_DEFAULT; ts_str lease TS_DEFAULT; ts_str delay_seconds TS_DEFAULT; ts_str error TS_DEFAULT; } ts_queues_retry_args;
typedef struct { ts_str id; ts_number retried; ts_number attempt; ts_str visible_at; ts_number dead_lettered; ts_str reason; ts_number attempts; } ts_queues_retry_value;
static inline ts_queues_retry_value ts_queues_retry_value_read(ts_json root){return TS_INIT(ts_queues_retry_value){ts_text(ts_get(root,TS("id"))),ts_read_number(ts_get(root,TS("retried"))),ts_read_number(ts_get(root,TS("attempt"))),ts_text(ts_get(root,TS("visibleAt"))),ts_read_number(ts_get(root,TS("deadLettered"))),ts_text(ts_get(root,TS("reason"))),ts_read_number(ts_get(root,TS("attempts")))};}
typedef struct { ts_result response; ts_queues_retry_value value; } ts_queues_retry_result;
static inline ts_queues_retry_result ts_queues_retry(ts_queues_retry_args a){
const ts_str empty={NULL,0};(void)empty;ts_field f[]={{TS("op"),TS("\"retry\"")},{TS("database"),a.database.ptr?ts_quote(a.database):empty},{TS("queue"),a.queue.ptr?ts_quote(a.queue):empty},{TS("id"),a.id.ptr?ts_quote(a.id):empty},{TS("lease"),a.lease.ptr?ts_quote(a.lease):empty},{TS("delaySeconds"),a.delay_seconds},{TS("error"),a.error.ptr?ts_quote(a.error):empty}};
ts_result r=ts_call(ts_import_ts_queues,ts_object(f,7),empty);return TS_INIT(ts_queues_retry_result){r,ts_queues_retry_value_read(r.value)};}
typedef struct ts_queues_dead_letter_args { ts_str database TS_DEFAULT; ts_str queue TS_DEFAULT; ts_str id TS_DEFAULT; ts_str lease TS_DEFAULT; ts_str reason TS_DEFAULT; } ts_queues_dead_letter_args;
typedef struct { ts_str id; ts_number dead_lettered; ts_str reason; ts_number attempts; } ts_queues_dead_letter_value;
static inline ts_queues_dead_letter_value ts_queues_dead_letter_value_read(ts_json root){return TS_INIT(ts_queues_dead_letter_value){ts_text(ts_get(root,TS("id"))),ts_read_number(ts_get(root,TS("deadLettered"))),ts_text(ts_get(root,TS("reason"))),ts_read_number(ts_get(root,TS("attempts")))};}
typedef struct { ts_result response; ts_queues_dead_letter_value value; } ts_queues_dead_letter_result;
static inline ts_queues_dead_letter_result ts_queues_dead_letter(ts_queues_dead_letter_args a){
const ts_str empty={NULL,0};(void)empty;ts_field f[]={{TS("op"),TS("\"deadLetter\"")},{TS("database"),a.database.ptr?ts_quote(a.database):empty},{TS("queue"),a.queue.ptr?ts_quote(a.queue):empty},{TS("id"),a.id.ptr?ts_quote(a.id):empty},{TS("lease"),a.lease.ptr?ts_quote(a.lease):empty},{TS("reason"),a.reason.ptr?ts_quote(a.reason):empty}};
ts_result r=ts_call(ts_import_ts_queues,ts_object(f,6),empty);return TS_INIT(ts_queues_dead_letter_result){r,ts_queues_dead_letter_value_read(r.value)};}
typedef struct ts_queues_extend_args { ts_str database TS_DEFAULT; ts_str queue TS_DEFAULT; ts_str id TS_DEFAULT; ts_str lease TS_DEFAULT; ts_str lease_seconds TS_DEFAULT; } ts_queues_extend_args;
typedef struct { ts_str id; ts_str lease; ts_str expires_at; } ts_queues_extend_value;
static inline ts_queues_extend_value ts_queues_extend_value_read(ts_json root){return TS_INIT(ts_queues_extend_value){ts_text(ts_get(root,TS("id"))),ts_text(ts_get(root,TS("lease"))),ts_text(ts_get(root,TS("expiresAt")))};}
typedef struct { ts_result response; ts_queues_extend_value value; } ts_queues_extend_result;
static inline ts_queues_extend_result ts_queues_extend(ts_queues_extend_args a){
const ts_str empty={NULL,0};(void)empty;ts_field f[]={{TS("op"),TS("\"extend\"")},{TS("database"),a.database.ptr?ts_quote(a.database):empty},{TS("queue"),a.queue.ptr?ts_quote(a.queue):empty},{TS("id"),a.id.ptr?ts_quote(a.id):empty},{TS("lease"),a.lease.ptr?ts_quote(a.lease):empty},{TS("leaseSeconds"),a.lease_seconds}};
ts_result r=ts_call(ts_import_ts_queues,ts_object(f,6),empty);return TS_INIT(ts_queues_extend_result){r,ts_queues_extend_value_read(r.value)};}
typedef struct ts_jobs_schedule_args { ts_str export_ TS_DEFAULT; ts_str payload TS_DEFAULT; ts_str run_at TS_DEFAULT; ts_str delay_seconds TS_DEFAULT; ts_number max_attempts TS_DEFAULT; ts_str dedupe_key TS_DEFAULT; } ts_jobs_schedule_args;
typedef struct { ts_str id; ts_str due_at; ts_number deduplicated; } ts_jobs_schedule_value;
static inline ts_jobs_schedule_value ts_jobs_schedule_value_read(ts_json root){return TS_INIT(ts_jobs_schedule_value){ts_text(ts_get(root,TS("id"))),ts_text(ts_get(root,TS("dueAt"))),ts_read_number(ts_get(root,TS("deduplicated")))};}
typedef struct { ts_result response; ts_jobs_schedule_value value; } ts_jobs_schedule_result;
static inline ts_jobs_schedule_result ts_jobs_schedule(ts_jobs_schedule_args a){
const ts_str empty={NULL,0};(void)empty;ts_field f[]={{TS("op"),TS("\"schedule\"")},{TS("export"),a.export_.ptr?ts_quote(a.export_):empty},{TS("payload"),a.payload},{TS("runAt"),a.run_at},{TS("delaySeconds"),a.delay_seconds},{TS("maxAttempts"),a.max_attempts.set?ts_integer(a.max_attempts.value):empty},{TS("dedupeKey"),a.dedupe_key.ptr?ts_quote(a.dedupe_key):empty}};
ts_result r=ts_call(ts_import_ts_jobs,ts_object(f,7),empty);return TS_INIT(ts_jobs_schedule_result){r,ts_jobs_schedule_value_read(r.value)};}
typedef struct ts_jobs_cancel_args { ts_str id TS_DEFAULT; } ts_jobs_cancel_args;
typedef struct { ts_str id; ts_number cancelled; ts_number already_cancelled; } ts_jobs_cancel_value;
static inline ts_jobs_cancel_value ts_jobs_cancel_value_read(ts_json root){return TS_INIT(ts_jobs_cancel_value){ts_text(ts_get(root,TS("id"))),ts_read_number(ts_get(root,TS("cancelled"))),ts_read_number(ts_get(root,TS("alreadyCancelled")))};}
typedef struct { ts_result response; ts_jobs_cancel_value value; } ts_jobs_cancel_result;
static inline ts_jobs_cancel_result ts_jobs_cancel(ts_jobs_cancel_args a){
const ts_str empty={NULL,0};(void)empty;ts_field f[]={{TS("op"),TS("\"cancel\"")},{TS("id"),a.id.ptr?ts_quote(a.id):empty}};
ts_result r=ts_call(ts_import_ts_jobs,ts_object(f,2),empty);return TS_INIT(ts_jobs_cancel_result){r,ts_jobs_cancel_value_read(r.value)};}
typedef struct ts_jobs_get_args { ts_str id TS_DEFAULT; } ts_jobs_get_args;
typedef struct { ts_str id; ts_str export_; ts_json payload; ts_str due_at; ts_str state; ts_number attempts; ts_number max_attempts; ts_str created_at; ts_str updated_at; ts_str dedupe_key; ts_str last_error; ts_str finished_at; } ts_jobs_get_value;
static inline ts_jobs_get_value ts_jobs_get_value_read(ts_json root){return TS_INIT(ts_jobs_get_value){ts_text(ts_get(root,TS("id"))),ts_text(ts_get(root,TS("export"))),ts_get(root,TS("payload")),ts_text(ts_get(root,TS("dueAt"))),ts_text(ts_get(root,TS("state"))),ts_read_number(ts_get(root,TS("attempts"))),ts_read_number(ts_get(root,TS("maxAttempts"))),ts_text(ts_get(root,TS("createdAt"))),ts_text(ts_get(root,TS("updatedAt"))),ts_text(ts_get(root,TS("dedupeKey"))),ts_text(ts_get(root,TS("lastError"))),ts_text(ts_get(root,TS("finishedAt")))};}
typedef struct { ts_result response; ts_jobs_get_value value; } ts_jobs_get_result;
static inline ts_jobs_get_result ts_jobs_get(ts_jobs_get_args a){
const ts_str empty={NULL,0};(void)empty;ts_field f[]={{TS("op"),TS("\"get\"")},{TS("id"),a.id.ptr?ts_quote(a.id):empty}};
ts_result r=ts_call(ts_import_ts_jobs,ts_object(f,2),empty);return TS_INIT(ts_jobs_get_result){r,ts_jobs_get_value_read(r.value)};}
typedef struct { ts_json user; ts_json tenant; } ts_auth_session_value;
static inline ts_auth_session_value ts_auth_session_value_read(ts_json root){return TS_INIT(ts_auth_session_value){ts_get(root,TS("user")),ts_get(root,TS("tenant"))};}
typedef struct { ts_result response; ts_auth_session_value value; } ts_auth_session_result;
static inline ts_auth_session_result ts_auth_session(void){
const ts_str empty={NULL,0};(void)empty;ts_field f[]={{TS("op"),TS("\"session\"")}};
ts_result r=ts_call(ts_import_ts_auth,ts_object(f,1),empty);return TS_INIT(ts_auth_session_result){r,ts_auth_session_value_read(r.value)};}
typedef struct ts_auth_feature_args { ts_str key TS_DEFAULT; } ts_auth_feature_args;
typedef struct { ts_number enabled; } ts_auth_feature_value;
static inline ts_auth_feature_value ts_auth_feature_value_read(ts_json root){return TS_INIT(ts_auth_feature_value){ts_read_number(ts_get(root,TS("enabled")))};}
typedef struct { ts_result response; ts_auth_feature_value value; } ts_auth_feature_result;
static inline ts_auth_feature_result ts_auth_feature(ts_auth_feature_args a){
const ts_str empty={NULL,0};(void)empty;ts_field f[]={{TS("op"),TS("\"feature\"")},{TS("key"),a.key.ptr?ts_quote(a.key):empty}};
ts_result r=ts_call(ts_import_ts_auth,ts_object(f,2),empty);return TS_INIT(ts_auth_feature_result){r,ts_auth_feature_value_read(r.value)};}
typedef struct ts_secrets_get_args { ts_str name TS_DEFAULT; } ts_secrets_get_args;
typedef struct { ts_str value; } ts_secrets_get_value;
static inline ts_secrets_get_value ts_secrets_get_value_read(ts_json root){return TS_INIT(ts_secrets_get_value){ts_text(ts_get(root,TS("value")))};}
typedef struct { ts_result response; ts_secrets_get_value value; } ts_secrets_get_result;
static inline ts_secrets_get_result ts_secrets_get(ts_secrets_get_args a){
const ts_str empty={NULL,0};(void)empty;ts_field f[]={{TS("op"),TS("\"get\"")},{TS("name"),a.name.ptr?ts_quote(a.name):empty}};
ts_result r=ts_call(ts_import_ts_secrets,ts_object(f,2),empty);return TS_INIT(ts_secrets_get_result){r,ts_secrets_get_value_read(r.value)};}
typedef struct ts_http_fetch_fetch_args { ts_str url TS_DEFAULT; ts_str method TS_DEFAULT; ts_str headers TS_DEFAULT; ts_number timeout_ms TS_DEFAULT; ts_str client_certificate TS_DEFAULT; ts_str secret_headers TS_DEFAULT; ts_str body TS_DEFAULT; } ts_http_fetch_fetch_args;
typedef struct { ts_number status; ts_json headers; } ts_http_fetch_fetch_value;
static inline ts_http_fetch_fetch_value ts_http_fetch_fetch_value_read(ts_json root){return TS_INIT(ts_http_fetch_fetch_value){ts_read_number(ts_get(root,TS("status"))),ts_get(root,TS("headers"))};}
typedef struct { ts_result response; ts_http_fetch_fetch_value value; } ts_http_fetch_fetch_result;
static inline ts_http_fetch_fetch_result ts_http_fetch_fetch(ts_http_fetch_fetch_args a){
const ts_str empty={NULL,0};(void)empty;ts_field f[]={{TS("op"),TS("\"fetch\"")},{TS("url"),a.url.ptr?ts_quote(a.url):empty},{TS("method"),a.method.ptr?ts_quote(a.method):empty},{TS("headers"),a.headers},{TS("timeoutMs"),a.timeout_ms.set?ts_integer(a.timeout_ms.value):empty},{TS("clientCertificate"),a.client_certificate.ptr?ts_quote(a.client_certificate):empty},{TS("secretHeaders"),a.secret_headers}};
ts_result r=ts_call(ts_import_ts_http_fetch,ts_object(f,7),a.body);return TS_INIT(ts_http_fetch_fetch_result){r,ts_http_fetch_fetch_value_read(r.value)};}
typedef struct ts_crypto_sign_xml_args { ts_str certificate TS_DEFAULT; ts_str reference_id TS_DEFAULT; ts_str algorithm TS_DEFAULT; ts_str body TS_DEFAULT; } ts_crypto_sign_xml_args;
typedef struct { ts_str certificate_not_after; } ts_crypto_sign_xml_value;
static inline ts_crypto_sign_xml_value ts_crypto_sign_xml_value_read(ts_json root){return TS_INIT(ts_crypto_sign_xml_value){ts_text(ts_get(root,TS("certificateNotAfter")))};}
typedef struct { ts_result response; ts_crypto_sign_xml_value value; } ts_crypto_sign_xml_result;
static inline ts_crypto_sign_xml_result ts_crypto_sign_xml(ts_crypto_sign_xml_args a){
const ts_str empty={NULL,0};(void)empty;ts_field f[]={{TS("op"),TS("\"signXml\"")},{TS("certificate"),a.certificate.ptr?ts_quote(a.certificate):empty},{TS("referenceId"),a.reference_id.ptr?ts_quote(a.reference_id):empty},{TS("algorithm"),a.algorithm.ptr?ts_quote(a.algorithm):empty}};
ts_result r=ts_call(ts_import_ts_crypto,ts_object(f,4),a.body);return TS_INIT(ts_crypto_sign_xml_result){r,ts_crypto_sign_xml_value_read(r.value)};}
typedef struct ts_crypto_sign_args { ts_str key TS_DEFAULT; ts_str algorithm TS_DEFAULT; ts_str body TS_DEFAULT; } ts_crypto_sign_args;
typedef struct { ts_json raw; } ts_crypto_sign_value;
static inline ts_crypto_sign_value ts_crypto_sign_value_read(ts_json root){return TS_INIT(ts_crypto_sign_value){root};}
typedef struct { ts_result response; ts_crypto_sign_value value; } ts_crypto_sign_result;
static inline ts_crypto_sign_result ts_crypto_sign(ts_crypto_sign_args a){
const ts_str empty={NULL,0};(void)empty;ts_field f[]={{TS("op"),TS("\"sign\"")},{TS("key"),a.key.ptr?ts_quote(a.key):empty},{TS("algorithm"),a.algorithm.ptr?ts_quote(a.algorithm):empty}};
ts_result r=ts_call(ts_import_ts_crypto,ts_object(f,3),a.body);return TS_INIT(ts_crypto_sign_result){r,ts_crypto_sign_value_read(r.value)};}
typedef struct ts_crypto_verify_args { ts_str key TS_DEFAULT; ts_str algorithm TS_DEFAULT; ts_str signature TS_DEFAULT; ts_str body TS_DEFAULT; } ts_crypto_verify_args;
typedef struct { ts_number valid; } ts_crypto_verify_value;
static inline ts_crypto_verify_value ts_crypto_verify_value_read(ts_json root){return TS_INIT(ts_crypto_verify_value){ts_read_number(ts_get(root,TS("valid")))};}
typedef struct { ts_result response; ts_crypto_verify_value value; } ts_crypto_verify_result;
static inline ts_crypto_verify_result ts_crypto_verify(ts_crypto_verify_args a){
const ts_str empty={NULL,0};(void)empty;ts_field f[]={{TS("op"),TS("\"verify\"")},{TS("key"),a.key.ptr?ts_quote(a.key):empty},{TS("algorithm"),a.algorithm.ptr?ts_quote(a.algorithm):empty},{TS("signature"),a.signature.ptr?ts_quote(a.signature):empty}};
ts_result r=ts_call(ts_import_ts_crypto,ts_object(f,4),a.body);return TS_INIT(ts_crypto_verify_result){r,ts_crypto_verify_value_read(r.value)};}
typedef struct ts_crypto_certificate_args { ts_str certificate TS_DEFAULT; } ts_crypto_certificate_args;
typedef struct { ts_str subject; ts_str issuer; ts_str serial_number; ts_str not_before; ts_str not_after; } ts_crypto_certificate_value;
static inline ts_crypto_certificate_value ts_crypto_certificate_value_read(ts_json root){return TS_INIT(ts_crypto_certificate_value){ts_text(ts_get(root,TS("subject"))),ts_text(ts_get(root,TS("issuer"))),ts_text(ts_get(root,TS("serialNumber"))),ts_text(ts_get(root,TS("notBefore"))),ts_text(ts_get(root,TS("notAfter")))};}
typedef struct { ts_result response; ts_crypto_certificate_value value; } ts_crypto_certificate_result;
static inline ts_crypto_certificate_result ts_crypto_certificate(ts_crypto_certificate_args a){
const ts_str empty={NULL,0};(void)empty;ts_field f[]={{TS("op"),TS("\"certificate\"")},{TS("certificate"),a.certificate.ptr?ts_quote(a.certificate):empty}};
ts_result r=ts_call(ts_import_ts_crypto,ts_object(f,2),empty);return TS_INIT(ts_crypto_certificate_result){r,ts_crypto_certificate_value_read(r.value)};}
typedef struct ts_crypto_hash_args { ts_str algorithm TS_DEFAULT; ts_str body TS_DEFAULT; } ts_crypto_hash_args;
typedef struct { ts_json raw; } ts_crypto_hash_value;
static inline ts_crypto_hash_value ts_crypto_hash_value_read(ts_json root){return TS_INIT(ts_crypto_hash_value){root};}
typedef struct { ts_result response; ts_crypto_hash_value value; } ts_crypto_hash_result;
static inline ts_crypto_hash_result ts_crypto_hash(ts_crypto_hash_args a){
const ts_str empty={NULL,0};(void)empty;ts_field f[]={{TS("op"),TS("\"hash\"")},{TS("algorithm"),a.algorithm.ptr?ts_quote(a.algorithm):empty}};
ts_result r=ts_call(ts_import_ts_crypto,ts_object(f,2),a.body);return TS_INIT(ts_crypto_hash_result){r,ts_crypto_hash_value_read(r.value)};}
typedef struct ts_crypto_hmac_args { ts_str secret TS_DEFAULT; ts_str algorithm TS_DEFAULT; ts_str body TS_DEFAULT; } ts_crypto_hmac_args;
typedef struct { ts_json raw; } ts_crypto_hmac_value;
static inline ts_crypto_hmac_value ts_crypto_hmac_value_read(ts_json root){return TS_INIT(ts_crypto_hmac_value){root};}
typedef struct { ts_result response; ts_crypto_hmac_value value; } ts_crypto_hmac_result;
static inline ts_crypto_hmac_result ts_crypto_hmac(ts_crypto_hmac_args a){
const ts_str empty={NULL,0};(void)empty;ts_field f[]={{TS("op"),TS("\"hmac\"")},{TS("secret"),a.secret.ptr?ts_quote(a.secret):empty},{TS("algorithm"),a.algorithm.ptr?ts_quote(a.algorithm):empty}};
ts_result r=ts_call(ts_import_ts_crypto,ts_object(f,3),a.body);return TS_INIT(ts_crypto_hmac_result){r,ts_crypto_hmac_value_read(r.value)};}
typedef struct ts_crypto_random_args { ts_number bytes TS_DEFAULT; } ts_crypto_random_args;
typedef struct { ts_json raw; } ts_crypto_random_value;
static inline ts_crypto_random_value ts_crypto_random_value_read(ts_json root){return TS_INIT(ts_crypto_random_value){root};}
typedef struct { ts_result response; ts_crypto_random_value value; } ts_crypto_random_result;
static inline ts_crypto_random_result ts_crypto_random(ts_crypto_random_args a){
const ts_str empty={NULL,0};(void)empty;ts_field f[]={{TS("op"),TS("\"random\"")},{TS("bytes"),a.bytes.set?ts_integer(a.bytes.value):empty}};
ts_result r=ts_call(ts_import_ts_crypto,ts_object(f,2),empty);return TS_INIT(ts_crypto_random_result){r,ts_crypto_random_value_read(r.value)};}
typedef struct ts_realtime_publish_args { ts_str room TS_DEFAULT; ts_str event TS_DEFAULT; ts_str data TS_DEFAULT; ts_str body TS_DEFAULT; } ts_realtime_publish_args;
typedef struct { ts_str delivered; } ts_realtime_publish_value;
static inline ts_realtime_publish_value ts_realtime_publish_value_read(ts_json root){return TS_INIT(ts_realtime_publish_value){ts_text(ts_get(root,TS("delivered")))};}
typedef struct { ts_result response; ts_realtime_publish_value value; } ts_realtime_publish_result;
static inline ts_realtime_publish_result ts_realtime_publish(ts_realtime_publish_args a){
const ts_str empty={NULL,0};(void)empty;ts_field f[]={{TS("op"),TS("\"publish\"")},{TS("room"),a.room.ptr?ts_quote(a.room):empty},{TS("event"),a.event.ptr?ts_quote(a.event):empty},{TS("data"),a.data}};
ts_result r=ts_call(ts_import_ts_realtime,ts_object(f,4),a.body);return TS_INIT(ts_realtime_publish_result){r,ts_realtime_publish_value_read(r.value)};}
typedef struct ts_realtime_purge_cache_args { ts_str tags TS_DEFAULT; ts_str paths TS_DEFAULT; } ts_realtime_purge_cache_args;
typedef struct { ts_str delivered; ts_number purged; } ts_realtime_purge_cache_value;
static inline ts_realtime_purge_cache_value ts_realtime_purge_cache_value_read(ts_json root){return TS_INIT(ts_realtime_purge_cache_value){ts_text(ts_get(root,TS("delivered"))),ts_read_number(ts_get(root,TS("purged")))};}
typedef struct { ts_result response; ts_realtime_purge_cache_value value; } ts_realtime_purge_cache_result;
static inline ts_realtime_purge_cache_result ts_realtime_purge_cache(ts_realtime_purge_cache_args a){
const ts_str empty={NULL,0};(void)empty;ts_field f[]={{TS("op"),TS("\"purgeCache\"")},{TS("tags"),a.tags},{TS("paths"),a.paths}};
ts_result r=ts_call(ts_import_ts_realtime,ts_object(f,3),empty);return TS_INIT(ts_realtime_purge_cache_result){r,ts_realtime_purge_cache_value_read(r.value)};}
typedef struct ts_log_write_args { ts_str level TS_DEFAULT; ts_str message TS_DEFAULT; ts_str fields TS_DEFAULT; } ts_log_write_args;
typedef struct { ts_number accepted; ts_number truncated; } ts_log_write_value;
static inline ts_log_write_value ts_log_write_value_read(ts_json root){return TS_INIT(ts_log_write_value){ts_read_number(ts_get(root,TS("accepted"))),ts_read_number(ts_get(root,TS("truncated")))};}
typedef struct { ts_result response; ts_log_write_value value; } ts_log_write_result;
static inline ts_log_write_result ts_log_write(ts_log_write_args a){
const ts_str empty={NULL,0};(void)empty;ts_field f[]={{TS("op"),TS("\"write\"")},{TS("level"),a.level.ptr?ts_quote(a.level):empty},{TS("message"),a.message.ptr?ts_quote(a.message):empty},{TS("fields"),a.fields}};
ts_result r=ts_call(ts_import_ts_log,ts_object(f,4),empty);return TS_INIT(ts_log_write_result){r,ts_log_write_value_read(r.value)};}
typedef struct ts_app_call_call_args { ts_str app TS_DEFAULT; ts_str export_ TS_DEFAULT; ts_str payload TS_DEFAULT; ts_str body TS_DEFAULT; } ts_app_call_call_args;
typedef struct { ts_json result; } ts_app_call_call_value;
static inline ts_app_call_call_value ts_app_call_call_value_read(ts_json root){return TS_INIT(ts_app_call_call_value){ts_get(root,TS("result"))};}
typedef struct { ts_result response; ts_app_call_call_value value; } ts_app_call_call_result;
static inline ts_app_call_call_result ts_app_call_call(ts_app_call_call_args a){
const ts_str empty={NULL,0};(void)empty;ts_field f[]={{TS("op"),TS("\"call\"")},{TS("app"),a.app.ptr?ts_quote(a.app):empty},{TS("export"),a.export_.ptr?ts_quote(a.export_):empty},{TS("payload"),a.payload}};
ts_result r=ts_call(ts_import_ts_app_call,ts_object(f,4),a.body);return TS_INIT(ts_app_call_call_result){r,ts_app_call_call_value_read(r.value)};}
typedef struct { ts_json apps; ts_number untrusted; ts_str permissions_note; ts_str trust_note; } ts_app_call_registry_value;
static inline ts_app_call_registry_value ts_app_call_registry_value_read(ts_json root){return TS_INIT(ts_app_call_registry_value){ts_get(root,TS("apps")),ts_read_number(ts_get(root,TS("untrusted"))),ts_text(ts_get(root,TS("permissionsNote"))),ts_text(ts_get(root,TS("trustNote")))};}
typedef struct { ts_result response; ts_app_call_registry_value value; } ts_app_call_registry_result;
static inline ts_app_call_registry_result ts_app_call_registry(void){
const ts_str empty={NULL,0};(void)empty;ts_field f[]={{TS("op"),TS("\"registry\"")}};
ts_result r=ts_call(ts_import_ts_app_call,ts_object(f,1),empty);return TS_INIT(ts_app_call_registry_result){r,ts_app_call_registry_value_read(r.value)};}
typedef struct ts_telemetry_capture_error_args { ts_str message TS_DEFAULT; ts_str type TS_DEFAULT; ts_str level TS_DEFAULT; ts_str stack TS_DEFAULT; ts_str fingerprint TS_DEFAULT; ts_str tags TS_DEFAULT; ts_str extra TS_DEFAULT; } ts_telemetry_capture_error_args;
typedef struct { ts_str id; } ts_telemetry_capture_error_value;
static inline ts_telemetry_capture_error_value ts_telemetry_capture_error_value_read(ts_json root){return TS_INIT(ts_telemetry_capture_error_value){ts_text(ts_get(root,TS("id")))};}
typedef struct { ts_result response; ts_telemetry_capture_error_value value; } ts_telemetry_capture_error_result;
static inline ts_telemetry_capture_error_result ts_telemetry_capture_error(ts_telemetry_capture_error_args a){
const ts_str empty={NULL,0};(void)empty;ts_field f[]={{TS("op"),TS("\"captureError\"")},{TS("message"),a.message.ptr?ts_quote(a.message):empty},{TS("type"),a.type.ptr?ts_quote(a.type):empty},{TS("level"),a.level.ptr?ts_quote(a.level):empty},{TS("stack"),a.stack.ptr?ts_quote(a.stack):empty},{TS("fingerprint"),a.fingerprint},{TS("tags"),a.tags},{TS("extra"),a.extra}};
ts_result r=ts_call(ts_import_ts_telemetry,ts_object(f,8),empty);return TS_INIT(ts_telemetry_capture_error_result){r,ts_telemetry_capture_error_value_read(r.value)};}
typedef struct ts_telemetry_event_args { ts_str name TS_DEFAULT; ts_str properties TS_DEFAULT; } ts_telemetry_event_args;
typedef struct { ts_json raw; } ts_telemetry_event_value;
static inline ts_telemetry_event_value ts_telemetry_event_value_read(ts_json root){return TS_INIT(ts_telemetry_event_value){root};}
typedef struct { ts_result response; ts_telemetry_event_value value; } ts_telemetry_event_result;
static inline ts_telemetry_event_result ts_telemetry_event(ts_telemetry_event_args a){
const ts_str empty={NULL,0};(void)empty;ts_field f[]={{TS("op"),TS("\"event\"")},{TS("name"),a.name.ptr?ts_quote(a.name):empty},{TS("properties"),a.properties}};
ts_result r=ts_call(ts_import_ts_telemetry,ts_object(f,3),empty);return TS_INIT(ts_telemetry_event_result){r,ts_telemetry_event_value_read(r.value)};}
typedef struct ts_telemetry_metric_args { ts_str name TS_DEFAULT; ts_str kind TS_DEFAULT; ts_str value TS_DEFAULT; ts_str tags TS_DEFAULT; } ts_telemetry_metric_args;
typedef struct { ts_json raw; } ts_telemetry_metric_value;
static inline ts_telemetry_metric_value ts_telemetry_metric_value_read(ts_json root){return TS_INIT(ts_telemetry_metric_value){root};}
typedef struct { ts_result response; ts_telemetry_metric_value value; } ts_telemetry_metric_result;
static inline ts_telemetry_metric_result ts_telemetry_metric(ts_telemetry_metric_args a){
const ts_str empty={NULL,0};(void)empty;ts_field f[]={{TS("op"),TS("\"metric\"")},{TS("name"),a.name.ptr?ts_quote(a.name):empty},{TS("kind"),a.kind.ptr?ts_quote(a.kind):empty},{TS("value"),a.value},{TS("tags"),a.tags}};
ts_result r=ts_call(ts_import_ts_telemetry,ts_object(f,5),empty);return TS_INIT(ts_telemetry_metric_result){r,ts_telemetry_metric_value_read(r.value)};}
typedef struct ts_telemetry_span_args { ts_str name TS_DEFAULT; ts_number start_ago_us TS_DEFAULT; ts_number duration_us TS_DEFAULT; ts_str parent TS_DEFAULT; ts_str attributes TS_DEFAULT; } ts_telemetry_span_args;
typedef struct { ts_number accepted; } ts_telemetry_span_value;
static inline ts_telemetry_span_value ts_telemetry_span_value_read(ts_json root){return TS_INIT(ts_telemetry_span_value){ts_read_number(ts_get(root,TS("accepted")))};}
typedef struct { ts_result response; ts_telemetry_span_value value; } ts_telemetry_span_result;
static inline ts_telemetry_span_result ts_telemetry_span(ts_telemetry_span_args a){
const ts_str empty={NULL,0};(void)empty;ts_field f[]={{TS("op"),TS("\"span\"")},{TS("name"),a.name.ptr?ts_quote(a.name):empty},{TS("startAgoUs"),a.start_ago_us.set?ts_integer(a.start_ago_us.value):empty},{TS("durationUs"),a.duration_us.set?ts_integer(a.duration_us.value):empty},{TS("parent"),a.parent.ptr?ts_quote(a.parent):empty},{TS("attributes"),a.attributes}};
ts_result r=ts_call(ts_import_ts_telemetry,ts_object(f,6),empty);return TS_INIT(ts_telemetry_span_result){r,ts_telemetry_span_value_read(r.value)};}
typedef struct { ts_str name; uint64_t start; bool failed; } ts_span;
static inline ts_span ts_start_span(ts_str name) {
  return TS_INIT(ts_span){name, ts_monotonic_ns(), false};
}
static inline void ts_span_fail(ts_span *step) {
  step->failed = true;
}
static inline void ts_end_span(ts_span *step) {
  uint64_t end = ts_monotonic_ns();
  int64_t us = end >= step->start ? (int64_t)((end - step->start) / 1000) : 0;
  ts_telemetry_span_args args = TS_INIT(ts_telemetry_span_args){
      step->name, TS_NUM(us), TS_NUM(us), {NULL, 0}, {NULL, 0}};
  if (step->failed) args.attributes = TS("{\"error\":\"true\"}");
  (void)ts_telemetry_span(args);
}
#define TS_SPAN(variable, name) ts_span variable __attribute__((cleanup(ts_end_span))) = ts_start_span(name)
#ifdef __cplusplus
}
#if defined(__cpp_exceptions)
#include <exception>
#endif
namespace terra {
inline Result<ts_db_insert_value> db_insert(ts_db_insert_args a) noexcept {auto r=ts_db_insert(a);return {r.response,r.value};}
inline Result<ts_db_get_value> db_get(ts_db_get_args a) noexcept {auto r=ts_db_get(a);return {r.response,r.value};}
inline Result<ts_db_get_many_value> db_get_many(ts_db_get_many_args a) noexcept {auto r=ts_db_get_many(a);return {r.response,r.value};}
inline Result<ts_db_query_value> db_query(ts_db_query_args a) noexcept {auto r=ts_db_query(a);return {r.response,r.value};}
inline Result<ts_db_search_value> db_search(ts_db_search_args a) noexcept {auto r=ts_db_search(a);return {r.response,r.value};}
inline Result<ts_db_aggregate_value> db_aggregate(ts_db_aggregate_args a) noexcept {auto r=ts_db_aggregate(a);return {r.response,r.value};}
inline Result<ts_db_vector_search_value> db_vector_search(ts_db_vector_search_args a) noexcept {auto r=ts_db_vector_search(a);return {r.response,r.value};}
inline Result<ts_db_update_value> db_update(ts_db_update_args a) noexcept {auto r=ts_db_update(a);return {r.response,r.value};}
inline Result<ts_db_upsert_value> db_upsert(ts_db_upsert_args a) noexcept {auto r=ts_db_upsert(a);return {r.response,r.value};}
inline Result<ts_db_delete__value> db_delete_(ts_db_delete__args a) noexcept {auto r=ts_db_delete_(a);return {r.response,r.value};}
inline Result<ts_db_bulk_insert_value> db_bulk_insert(ts_db_bulk_insert_args a) noexcept {auto r=ts_db_bulk_insert(a);return {r.response,r.value};}
inline Result<ts_db_bulk_update_value> db_bulk_update(ts_db_bulk_update_args a) noexcept {auto r=ts_db_bulk_update(a);return {r.response,r.value};}
inline Result<ts_db_bulk_delete_value> db_bulk_delete(ts_db_bulk_delete_args a) noexcept {auto r=ts_db_bulk_delete(a);return {r.response,r.value};}
inline Result<ts_db_transaction_value> db_transaction(ts_db_transaction_args a) noexcept {auto r=ts_db_transaction(a);return {r.response,r.value};}
inline Result<ts_db_tenant_value> db_tenant(ts_db_tenant_args a) noexcept {auto r=ts_db_tenant(a);return {r.response,r.value};}
inline Result<ts_files_put_value> files_put(ts_files_put_args a) noexcept {auto r=ts_files_put(a);return {r.response,r.value};}
inline Result<ts_files_get_value> files_get(ts_files_get_args a) noexcept {auto r=ts_files_get(a);return {r.response,r.value};}
inline Result<ts_files_head_value> files_head(ts_files_head_args a) noexcept {auto r=ts_files_head(a);return {r.response,r.value};}
inline Result<ts_files_list_value> files_list(ts_files_list_args a) noexcept {auto r=ts_files_list(a);return {r.response,r.value};}
inline Result<ts_files_delete__value> files_delete_(ts_files_delete__args a) noexcept {auto r=ts_files_delete_(a);return {r.response,r.value};}
inline Result<ts_queues_send_value> queues_send(ts_queues_send_args a) noexcept {auto r=ts_queues_send(a);return {r.response,r.value};}
inline Result<ts_queues_receive_value> queues_receive(ts_queues_receive_args a) noexcept {auto r=ts_queues_receive(a);return {r.response,r.value};}
inline Result<ts_queues_ack_value> queues_ack(ts_queues_ack_args a) noexcept {auto r=ts_queues_ack(a);return {r.response,r.value};}
inline Result<ts_queues_retry_value> queues_retry(ts_queues_retry_args a) noexcept {auto r=ts_queues_retry(a);return {r.response,r.value};}
inline Result<ts_queues_dead_letter_value> queues_dead_letter(ts_queues_dead_letter_args a) noexcept {auto r=ts_queues_dead_letter(a);return {r.response,r.value};}
inline Result<ts_queues_extend_value> queues_extend(ts_queues_extend_args a) noexcept {auto r=ts_queues_extend(a);return {r.response,r.value};}
inline Result<ts_jobs_schedule_value> jobs_schedule(ts_jobs_schedule_args a) noexcept {auto r=ts_jobs_schedule(a);return {r.response,r.value};}
inline Result<ts_jobs_cancel_value> jobs_cancel(ts_jobs_cancel_args a) noexcept {auto r=ts_jobs_cancel(a);return {r.response,r.value};}
inline Result<ts_jobs_get_value> jobs_get(ts_jobs_get_args a) noexcept {auto r=ts_jobs_get(a);return {r.response,r.value};}
inline Result<ts_auth_session_value> auth_session(void) noexcept {auto r=ts_auth_session();return {r.response,r.value};}
inline Result<ts_auth_feature_value> auth_feature(ts_auth_feature_args a) noexcept {auto r=ts_auth_feature(a);return {r.response,r.value};}
inline Result<ts_secrets_get_value> secrets_get(ts_secrets_get_args a) noexcept {auto r=ts_secrets_get(a);return {r.response,r.value};}
inline Result<ts_http_fetch_fetch_value> http_fetch_fetch(ts_http_fetch_fetch_args a) noexcept {auto r=ts_http_fetch_fetch(a);return {r.response,r.value};}
inline Result<ts_crypto_sign_xml_value> crypto_sign_xml(ts_crypto_sign_xml_args a) noexcept {auto r=ts_crypto_sign_xml(a);return {r.response,r.value};}
inline Result<ts_crypto_sign_value> crypto_sign(ts_crypto_sign_args a) noexcept {auto r=ts_crypto_sign(a);return {r.response,r.value};}
inline Result<ts_crypto_verify_value> crypto_verify(ts_crypto_verify_args a) noexcept {auto r=ts_crypto_verify(a);return {r.response,r.value};}
inline Result<ts_crypto_certificate_value> crypto_certificate(ts_crypto_certificate_args a) noexcept {auto r=ts_crypto_certificate(a);return {r.response,r.value};}
inline Result<ts_crypto_hash_value> crypto_hash(ts_crypto_hash_args a) noexcept {auto r=ts_crypto_hash(a);return {r.response,r.value};}
inline Result<ts_crypto_hmac_value> crypto_hmac(ts_crypto_hmac_args a) noexcept {auto r=ts_crypto_hmac(a);return {r.response,r.value};}
inline Result<ts_crypto_random_value> crypto_random(ts_crypto_random_args a) noexcept {auto r=ts_crypto_random(a);return {r.response,r.value};}
inline Result<ts_realtime_publish_value> realtime_publish(ts_realtime_publish_args a) noexcept {auto r=ts_realtime_publish(a);return {r.response,r.value};}
inline Result<ts_realtime_purge_cache_value> realtime_purge_cache(ts_realtime_purge_cache_args a) noexcept {auto r=ts_realtime_purge_cache(a);return {r.response,r.value};}
inline Result<ts_log_write_value> log_write(ts_log_write_args a) noexcept {auto r=ts_log_write(a);return {r.response,r.value};}
inline Result<ts_app_call_call_value> app_call_call(ts_app_call_call_args a) noexcept {auto r=ts_app_call_call(a);return {r.response,r.value};}
inline Result<ts_app_call_registry_value> app_call_registry(void) noexcept {auto r=ts_app_call_registry();return {r.response,r.value};}
inline Result<ts_telemetry_capture_error_value> telemetry_capture_error(ts_telemetry_capture_error_args a) noexcept {auto r=ts_telemetry_capture_error(a);return {r.response,r.value};}
inline Result<ts_telemetry_event_value> telemetry_event(ts_telemetry_event_args a) noexcept {auto r=ts_telemetry_event(a);return {r.response,r.value};}
inline Result<ts_telemetry_metric_value> telemetry_metric(ts_telemetry_metric_args a) noexcept {auto r=ts_telemetry_metric(a);return {r.response,r.value};}
inline Result<ts_telemetry_span_value> telemetry_span(ts_telemetry_span_args a) noexcept {auto r=ts_telemetry_span(a);return {r.response,r.value};}
class Span {
  ts_span step;
#if defined(__cpp_exceptions)
  int exceptions = std::uncaught_exceptions();
#endif
public:
  explicit Span(ts_str name) noexcept : step(ts_start_span(name)) {}
  Span(const Span &) = delete;
  Span &operator=(const Span &) = delete;
  void fail() noexcept { ts_span_fail(&step); }
  ~Span() {
#if defined(__cpp_exceptions)
    if (std::uncaught_exceptions() > exceptions) fail();
#endif
    ts_end_span(&step);
  }
};
}
#endif
#endif
