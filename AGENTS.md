# TerraScale agent rules

These rules are locked. Every change must satisfy all of them before it is committed.

## Outcomes are exhaustive `readonly union` types

- Model every API error, endpoint outcome, and domain, engine, storage, S3 and SDK result as a C# `readonly union`.
- Consume unions only through exhaustive `switch` expressions. Never add a `_ =>` discard arm or a redundant `null =>` arm; the compiler must prove every case is handled.
- Never use exceptions for expected failures. A new failure mode is a new union case, so every caller fails to compile until it handles it.

## .NET 11 JIT and the async runtime

- Target `.NET 11` / C# 15 on the JIT with the runtime-async model. No Native AOT or trimming constraints.
- Do not write `System.Text.Json` source-generated `*JsonContext` classes. Each layer exposes one shared, cached `JsonSerializerOptions` backed by `DefaultJsonTypeInfoResolver`: `EngineJson.Options`, `ServerJson.Options`, `SdkJson.Options`, `AppHostJson.Options`.
- ASP.NET Core and `TerraScale.Endpoints` use the default reflection resolver configured in `Program.cs`.

## UI and assets

- Build UI from native `.razor` Blazor SSR components.
- Serve static files from `wwwroot/` through `MapStaticAssets()`.
- Never build HTML with C# string templates, and never add asset bundles such as `WebAssetBundle`.

## Dashboard and UI projects use the SDK

- `TerraScale.Ui` (shared UI components, runtime, and assets), `TerraScale.Dashboard` (console), `TerraScale.Docs` (documentation), and `TerraScale.Landing` (landing and legal pages) reference `TerraScale.Sdk` / `TerraScale.Ui` only. They never reference `TerraScale.Engine` or `TerraScale.Server` directly.
- The dashboard dogfoods the schema-full collections, relationships, and schemaless documents APIs through the SDK.

## Observability

- Logging uses built-in `Microsoft.Extensions.Logging`: `AddJsonConsole` in production, `AddSimpleConsole` in development, with `[LoggerMessage]` source-generated log methods.
- Errors and traces go to GlitchTip through `Sentry.AspNetCore`, enabled only when `TS_SENTRY_DSN` or `SENTRY_DSN` is set. Never send PII or secrets.
- Every response carries `X-Request-ID`. Unhandled exceptions return the standard `ApiError` envelope with `requestId`.

## Code quality and scale

- **Design interfaces for people.** A reader should understand a call, command or control without opening its implementation. Name the action and target in domain language. Make inputs, units, side effects, success, failure and recovery clear. Use the same terms across code, APIs, SDKs, tools, UI and docs. Keep the common path short and hide tuning behind sensible defaults.
- For queues, events and streams, make it clear who sends and receives the work, what survives a restart, when work is complete and what happens on overload, cancellation or redelivery. Distinguish saving work from waking a worker and accepting a request from finishing it.
- Review a real caller and a failure case before shipping. Remove redundant layers and keep the most efficient correct implementation behind the interface. Measure performance-sensitive changes. Preserve published contracts and update affected examples and documentation together.
- Zero comments in code, scripts and YAML. The only exception is a `#!/usr/bin/env bash` shebang on line 1.
- Every `.cs` file is at most 800 lines. Split files with partial classes or focused types.
- Use concrete DI registrations. Never use `IOptions<T>` for TerraScale configuration.
- Use `TimeProvider` for time and `System.Threading.Lock` for locking.
- `TreatWarningsAsErrors=true`. The build must report 0 warnings and 0 errors.
- **Never edit any `AGENTS.md` without the user's explicit consent.**
- **Private skills and workflows:** Save all workflows (`workflows/`) and private skills (`skills/<name>/SKILL.md`) in `TerraScale/workspace` and install/sync them across all servers using Vercel's `npx skills` CLI (`npx --yes skills add TerraScale/workspace -g --all` / `npx --yes skills update -g -y --discover`).
- **Never write `.md` files:** Agents and AI must never create, edit, or modify any `.md` file (including `README.md`, notes, plans, summaries, or handoff docs). The only exception is the static public docs website (`sites/docs/`). Answer in chat instead.
- **Never mention SQLite in anything users see:** No "SQLite" (any case) in landing pages, docs, API reference and OpenAPI descriptions, UI and console copy, meta and share tags, package descriptions and keywords, design mockups, status pages, or private skills that guide copy. Describe TerraScale as a multi-region document database with built-in auth; say "each database is isolated in its own file", "database snapshots" and "write-ahead log" instead. Internal engine code, identifiers, dependencies, tests, and internal agent docs may keep SQLite where it names the real implementation.
- **Heavily critical E2E tests only — minimal count and time:** Keep only the heavily critical end-to-end tests against real running services in `e2e/`. Never add unit, integration, contract, browser/Chromium, or exhaustive hardening test suites, mocks, or in-memory fakes. Keep test count and runtime strictly minimal (seconds, not minutes).

## Shipping directly to `main` (no PRs)

- **Never use pull requests.** Commit and push directly to `main` (fast-forward only; never force-push or delete `main`). Zero AI attribution in commits or code.
- **Production-ready before every push:** Every push to `main` builds and deploys directly to production. Never push half-finished, speculative, or unverified work — all builds (`Release -warnaserror`), policy checks, and critical E2E checks (`bash scripts/verify.sh --e2e`) must pass locally before pushing, with root-cause fixes only (no workarounds, no broken edges, no dead code).
- **Immediate recovery:** If a push breaks CD or production, fix forward or push a clean `git revert` directly to `main` immediately.

## Verification

1. `dotnet build TerraScale.slnx -c Release -warnaserror`
2. `bash scripts/verify.sh --e2e`
