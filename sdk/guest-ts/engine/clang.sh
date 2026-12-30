#!/usr/bin/env bash
set -euo pipefail
for file in "$@"; do
  if [[ "$file" == */quickjs.c ]]; then
    [[ "$file" == "$OUT_DIR/quickjs.c" ]]
    sed -i '
      /typedef struct JSPromiseReactionData {/i extern uint64_t ts_invocation(void);
      /typedef struct JSPromiseReactionData {/a\    uint64_t invocation;
      /rd_array\[i\] = rd;/i\        rd->invocation = ts_invocation();
      /^        JS_EnqueueJob(ctx, promise_reaction_job, 5, args);/s/JS_EnqueueJob/if (rd->invocation == ts_invocation()) JS_EnqueueJob/
    ' "$file"
    grep -q 'rd->invocation = ts_invocation();' "$file"
    grep -q 'if (rd->invocation == ts_invocation())' "$file"
  fi
done
exec "$WASI_SDK/bin/clang" "-ffile-prefix-map=$OUT_DIR=/quickjs" "-ffile-prefix-map=$WASI_SDK=/wasi" "-ffile-prefix-map=$PWD=/engine" "$@"
