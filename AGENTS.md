# TerraScale

- **`.NET 11` / C# 15 JIT + runtime-async**: no Native AOT/trimming or `*JsonContext` (exception: `sdk/dotnet/`). Use shared reflection `JsonSerializerOptions` (`EngineJson`, `ServerJson`, `AppHostJson`).
- **Exhaustive `readonly union` outcomes**: model expected errors/results as `readonly union`; consume via exhaustive `switch` (no `_ =>` or `null =>` discards, no exceptions for expected failures).
- **UI**: native Blazor SSR `.razor` + `MapStaticAssets()`; no HTML string templates. `TerraScale.{Ui,Dashboard,Docs,Landing}` depend on `TerraScale.Sdk`/`TerraScale.Ui` only.
- **Code & safety**: zero comments (except `#!/usr/bin/env bash`), `<= 800` lines/file, concrete DI (no `IOptions<T>`), `TimeProvider`, `System.Threading.Lock`, 0 warnings (`TreatWarningsAsErrors=true`), never send PII or secrets to telemetry/GlitchTip.
- **Repo**: direct to `main` (no PRs, zero AI attribution), no `.md` files (except Roslyn `AnalyzerReleases.*.md`), never edit `AGENTS.md` without consent, no user-facing "SQLite", minimal critical E2E in `e2e/` only (no unit/mock/browser suites).
- **Local server**: for tests and development run the real server alone with `make local ARGS="--port 8090 --key ts_key_..."` or `make local-image`; never create test data on production.
- **Verify**: `bash scripts/verify.sh --e2e`
