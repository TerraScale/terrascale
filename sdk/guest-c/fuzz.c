#include "terrascale.h"
#include <stdlib.h>
#include <string.h>
int LLVMFuzzerTestOneInput(const uint8_t *data, size_t size) {
  ts_str bytes = {(const char *)data, size};
  ts_decode(bytes);
  ts_json n = ts_parse(bytes);
  if (n && n->text.ptr) {
    ts_json result = ts_parse(ts_quote(n->text));
    if (!result || !ts_equal(n->text, result->text))
      abort();
  }
  if (size <= 1048576) {
    char *frame = ts_alloc(size + 8);
    uint32_t len = size;
    memcpy(frame, "\1\0\0\0", 4);
    memcpy(frame + 4, &len, 4);
    if (size)
      memcpy(frame + 8, data, size);
    ts_decode((ts_str){frame, size + 8});
  }
  ts_reset();
  return 0;
}
