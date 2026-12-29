#include <stdio.h>
#define HOST(name) __attribute__((import_module("terrascale"), import_name(#name)))
HOST(input_len) int inputLength(void);
HOST(input_read) void inputRead(void * _Nonnull);
HOST(response_read) void responseRead(void * _Nonnull);
HOST(output_write) void outputWrite(const void * _Nonnull, int);
HOST(error_write) void errorWrite(const void * _Nonnull, int);
#define MODULE(name) HOST(name) int name(const void * _Nonnull, int);
MODULE(ts_db)
MODULE(ts_files)
MODULE(ts_queues)
MODULE(ts_jobs)
MODULE(ts_auth)
MODULE(ts_secrets)
MODULE(ts_http_fetch)
MODULE(ts_crypto)
MODULE(ts_realtime)
MODULE(ts_log)
MODULE(ts_app_call)
MODULE(ts_telemetry)
