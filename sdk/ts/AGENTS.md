# TerraScale TypeScript SDK (`sdk/ts/`)

Extends root `AGENTS.md`.
- **Zero runtime deps**, ESM only (`dist/`), optional `react >= 18` peer via ambient `src/react-shim.d.ts` (never install `react` or `@types/react`).
- **Entry points**: `.`, `./signals`, `./react`, `./jobs`, `./queues`. `'use client';` line 1 on `src/react*.ts` only; core stays isomorphic and SSR-safe.
- **Contracts**: `SdkResult<T>` (no thrown expected errors), strict `tsconfig.json` (`NodeNext` `.js` imports, no `any`/suppressions), zero comments, `<= 800` lines/file.
- **Verify**: `bun run typecheck && bun run build && bun test` + root `bash scripts/verify.sh --e2e`.
