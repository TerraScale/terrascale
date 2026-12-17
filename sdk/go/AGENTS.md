# TerraScale Go SDK (`sdk/go/`)

Extends root `AGENTS.md`.
- **Stdlib only** (`go 1.24`, `CGO_ENABLED=0`, no cgo/`unsafe`/codegen); wire parity with `sdk/ts`.
- **Contracts**: `context.Context` first, `*SdkError` (never panic), zero comments, `<= 800` lines/file, immutable `QueryBuilder[T]`.
- **Verify**: `test -z "$(gofmt -l .)" && CGO_ENABLED=0 go vet ./... && CGO_ENABLED=0 go build ./...` + root `bash scripts/verify.sh --e2e`.
