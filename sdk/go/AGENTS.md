# TerraScale Go SDK agent rules (`sdk/go/`)

These rules apply to the `github.com/TerraScale/terrascale/sdk/go` module in `sdk/go/`. They extend the root `AGENTS.md`; every root rule still applies here (zero comments, 800-line limit, no new `.md` files, direct pushes to `main`, production-ready before every push).

## Package shape

- Module `github.com/TerraScale/terrascale/sdk/go`, package `terrascale`, `go 1.24`. `go.mod` has no `require` lines: standard library only, and it must stay that way.
- Builds with `CGO_ENABLED=0` for every `GOOS`/`GOARCH`. Never add cgo, `unsafe`, build tags or generated code.
- 100% wire parity with `sdk/ts/src`: routes, verbs, query names, JSON tags, headers and error codes match the TypeScript SDK exactly.

## Code rules

- **Zero comments** in `.go` files: no `//`, no `/* */`, no doc comments and no `//go:` directives.
- **Every `.go` file is at most 800 lines.** Split by concern (`collection.go` / `collection_schema.go`, `live_session.go` / `live_session_conn.go`) before a file reaches the limit.
- `gofmt -l .` prints nothing and `go vet` is clean.
- Every call takes `context.Context` first and returns `(value, error)`. Optional inputs are pointer fields or `*Options` structs where `nil` means the server default; `Ptr`, `Bool` and `Int` build them inline.
- A `*Client`, `*Database` and `*Collection[T]` are safe for concurrent use. `QueryBuilder[T]` is immutable: every method returns a clone.

## Invariants

- Every SDK failure is a `*SdkError` (`Kind`, `Category`, `Status`, `Code`, `Message`, `RequestID`, `RetryAfterSeconds`, `HasRetryAfter`). Expected failures never panic. `412` and `409` map to `CategoryConflict`; `feature_unavailable`, `billing_not_configured`, `provider_not_configured` and `tiering_disabled` are never retryable.
- Path segments go through `pathOf`, `scopedPath` and `keyPath`: an empty, `.` or `..` segment, `\` or a control character fails with `validation_error` before any request.
- Never mutate caller maps or slices. `MergeUnsetPatch` returns the original map when there is nothing to merge, otherwise a shallow copy.
- JSON requests keep the timeout through the full body read. Streams (`Subscribe`, `Live`, file and backup downloads) stop the timer once headers arrive. `Timeout` `0` means `DefaultTimeout` (30s) and a negative value disables it.
- `Token` takes precedence over `APIKey`. `WithToken` and `WithHeaders` return a new client that shares the config and connection pool and copies the current bookmark.
- `CausalBookmark` is lock-free (`atomic.Pointer`), parses once and allocates only on a successful swap.
- The SSE parser scans with `bytes.IndexByte`, strips the BOM once, ignores NUL ids and caps lines and events at 8 MiB.
- Pagination (`StreamCursorPages`, `StreamPages`, `StreamItems`) returns `iter.Seq2`, stops on an error, an empty cursor or a repeated cursor.
- Live: `sameRecord` structural diffs (never `json.Marshal` for equality), lazy `LiveSnapshot.ByID`, at most 16 queries per session (`DefaultMaxQueriesPerSession`), `LiveQueryCache` grace 300 ms (`DefaultLiveCacheGrace`). Live queries reject `Offset` and `Cursor`.
- `VerifyWebhookSignature` compares every `v1=` candidate with `hmac.Equal` and enforces a 300 s tolerance by default.

## Docs

Public API changes update `src/TerraScale.Docs/Pages/Views/SdkGoPage.razor` and the `src/TerraScale.Docs/Pages/ViewModels/SdkGoSnippets*.cs` files in the same change, and new headings are added to the `sdk-go` entry in `DocsCatalog.cs`. Snippets compile against the current API, contain zero comments, and every `.cs` and `.razor` file stays at most 800 lines.

## Verification

Run from `sdk/go/` before every push that touches it:

1. `gofmt -l .` prints nothing.
2. `CGO_ENABLED=0 go vet ./...`
3. `CGO_ENABLED=1 go test -race -count=1 -parallel 46 ./...` (`-race` needs cgo).
4. `CGO_ENABLED=0 go test -bench=. -benchmem -benchtime=200ms -run '^$' ./...`

Then run the root verification from the repository root: `bash scripts/verify.sh --e2e`.
