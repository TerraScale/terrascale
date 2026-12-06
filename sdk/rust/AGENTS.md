# TerraScale Rust SDK agent rules (`sdk/rust/`)

These rules apply to the `terrascale-sdk` crate in `sdk/rust/`. They extend the root `AGENTS.md`; every root rule still applies here (zero comments, 800-line limit, no new `.md` files, direct pushes to `main`, production-ready before every push).

## Commands

Run from `sdk/rust/`:

1. `cargo test --jobs 46`
2. `cargo clippy --all-targets -- -D warnings`

Both must pass with zero warnings before every push that touches `sdk/rust/`. Use `cargo build --release --jobs 46` only to check the release profile. Never add `doctest = true`, a `build.rs` or proc-macro dependencies; they slow down every test cycle.

## Build speed contract

- `.cargo/config.toml` fixes `jobs = 46`. The `dev` and `test` profiles use `opt-level = 0`, `debug = "line-tables-only"`, `split-debuginfo = "unpacked"`, `codegen-units = 256` and `incremental = true`. The `release` profile uses `opt-level = 3`, `lto = "thin"` and `codegen-units = 1`. Never relax these settings.
- `[lib] doctest = false`. Every test is a `#[cfg(test)]` unit test under `src/tests/`. They run against in-process fakes (a local TCP mock for HTTP and SSE, and paused Tokio time for timers), never against a real server, and the suite finishes in well under a second.
- Dependencies stay lean: `reqwest` (rustls, http2, gzip, stream), `tokio`, `serde`, `serde_json` (`raw_value`), `bytes`, `futures-core`, `futures-util`, `hmac`, `sha2`, `subtle`. Do not add a dependency for something std or these crates already cover (ULIDs, ISO timestamps, base64url and hex are hand-written).

## Code rules

- **Zero comments** in `.rs` and `.toml` files: no `//`, `///`, `//!`, `/* */` and no `#` comment lines.
- **Every `.rs` file is at most 800 lines.** Split by concern (`models.rs` / `models_account.rs`, `live/session.rs` / `live/session_loop.rs`) before a file reaches the limit.
- **Panic-free library code.** `unsafe_code` is forbidden. `clippy::unwrap_used`, `clippy::expect_used` and `clippy::panic` are denied, and `clippy.toml` allows them only in tests. Do not index slices directly: use `get`, `split_first`, `chunks_exact` or `try_from` unless a bound check on the line just before guarantees the index. Mutex poisoning is recovered with `unwrap_or_else(PoisonError::into_inner)`.
- **Results, not panics.** Every fallible public API returns `SdkResult<T>` (`Result<T, SdkError>`). `SdkError` carries `kind`, `category`, `status`, `code`, `message`, `request_id` and `retry_after_seconds`. Caller input problems are `ErrorKind::Invalid` (`validation_error`, `invalid_document`, `invalid_request`).
- Validate paths before sending (`path_of`, `scoped_path`, `key_path`): an empty, `.` or `..` segment, `\` or a control character is an error, never a request.
- Wire names are API. Enums serialize PascalCase (`Eq`, `Asc`, `Count`), fields camelCase, `filter` is sent as `where` and `alias` as `as`.

## Hot-path invariants

- **Timeouts.** JSON calls wrap send plus body read in `tokio::time::timeout`. Streaming calls (`stream`, `subscribe`, `live`, downloads) apply the timeout to headers only. Never set a `reqwest` client timeout, because it would also cut long streams.
- **Bookmarks.** `BookmarkTracker` compares the raw header first and only parses when it differs. A candidate wins when its `hlc` is greater, or when the `hlc` is equal and its `seq` is greater.
- **`SseParser`** scans bytes with `position`, handles `\r\n`, a bare `\r` and a `\r` split across chunks, strips a UTF-8 BOM once (even when split across chunks), ignores `id` values that contain NUL, and keeps `retry` sticky.
- **Change events** keep the exact `hlc` text from the wire (`RawValue`), never a lossy `u64` or `f64`.
- **`$unset`.** `merge_unset_fields` validates and deduplicates in order. `encode_patch` takes the zero-copy fast path when there is nothing to merge.
- **Pagination.** `stream_cursor_pages` stops on an error, `hasMore == false`, an empty cursor or a repeated cursor (cycle guard). Later pages clear `offset` and set `cursor`. `first()` sends `limit = 1` and `includeTotal = false`.

## Live engine

- One `LiveSession` multiplexes at most 16 queries (`DEFAULT_MAX_QUERIES_PER_SESSION`) over one `POST {db}/live` stream. The background task is spawned only inside a Tokio runtime. Without one, the session reports `LiveStatus::Error` instead of panicking.
- Dropping the last `LiveSession` handle closes the session. `session.own(query)` ties a single-query session's lifetime to that query.
- `StoreCore` is untyped (`LiveRow<Value>` behind `Arc`). Typed views (`LiveQuery<T>`) decode only rows whose `Arc` changed. A `Value` view shares the raw cell with zero copies. Unchanged publishes reuse the previous items `Arc`. `LiveSnapshot::by_id` is built lazily on first access. Aggregate rows are compared structurally and the previous `Arc` is reused when they are equal.
- Every non-aggregate frame that carries `d` is verified with SHA-256 over the documented digest layout. A mismatch resyncs without `resume`. A mismatch on a `reset` frame disables verification for the session.
- Optimistic mutations use ULID ids. They overlay pending rows, settle when the watermark `vv[origin] >= seq` from the write's bookmark, roll back on failure, and turn `Stale` after `settle_timeout`.
- `LiveQueryCache` deduplicates by `canonical_key(kind, collection, payload)` (serde_json maps are key-sorted and names are excluded), pools sessions, ref-counts with idempotent `RetainGuard`s, disposes after the 300 ms grace (`DEFAULT_LIVE_CACHE_GRACE`), and closes idle pools.

## Webhooks

`verify_webhook_signature` parses `t=` and every `v1=` entry, enforces the tolerance window (default 300 s) and compares every candidate in constant time with `subtle`.
