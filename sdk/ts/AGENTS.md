# TerraScale TypeScript SDK agent rules (`sdk/ts/`)

These rules apply to `@terrascale/sdk` in `sdk/ts/`. They extend the root `AGENTS.md`; every root rule still applies here (zero comments, 800-line limit, no new `.md` files, direct pushes to `main`, production-ready before every push).

## Package shape

- **Zero runtime dependencies.** `dependencies` stays absent from `package.json`. The SDK uses only platform APIs available in Node.js 20+, Bun, Deno, Cloudflare Workers, Next.js Edge and browsers: `fetch`, `Headers`, `AbortController`, `ReadableStream`, `TextDecoder`, `crypto.subtle`, `queueMicrotask`. Never add a polyfill, `node:` import or Node-only global (`Buffer`, `process`, `require`) to `src/`.
- **`react` is an optional peer.** `peerDependencies.react` is `>=18` with `peerDependenciesMeta.react.optional: true`. React is never installed in `sdk/ts/node_modules` and never added to `devDependencies`.
- **ESM only, `dist` only.** `"type": "module"`, `"sideEffects": false`, `"files": ["dist"]`. `npm pack` ships `dist/` and `package.json` only, never `src/`.
- **Three public entry points**, declared in `exports` with `types`, `import` and `default` conditions:

  | Subpath | Source | Contents |
  | --- | --- | --- |
  | `@terrascale/sdk` | `src/index.ts` | Client, collections, queries, live sessions, `LiveQueryCache`, result helpers, every type |
  | `@terrascale/sdk/signals` | `src/signals.ts` | Dependency-free signals (`signal`, `computed`, `effect`, `batch`, `untrack`, `toSignal`) |
  | `@terrascale/sdk/react` | `src/react.ts` | `TerraScaleProvider` and every React hook |

  A new public symbol is exported from exactly one of these barrels. Deep imports (`@terrascale/sdk/dist/...`) are unsupported; never document or rely on them.

## `'use client'` boundary (Next.js App Router)

- `src/react.ts` and every `src/react-*.ts` module (`react-provider.ts`, `react-hooks.ts`, `react-query.ts`) start with `'use client';` on line 1, before any import. `tsc` preserves the directive in `dist/react*.js`, which is what makes `@terrascale/sdk/react` importable from Server Component trees.
- `src/index.ts`, `src/signals.ts`, `src/live/**` and every other non-React module **never** contain `'use client'` or `'use server'`. `@terrascale/sdk` must stay isomorphic: Server Components, Route Handlers, Server Actions, middleware, Edge and Node all import it.
- Non-React modules never import from `react` or from any `react*.ts` file. The dependency direction is one way: `react*.ts` → core.
- React-facing code is SSR-safe: guard every `window`, `document` and `navigator` access with `typeof x !== 'undefined'`, and never touch them at module top level. `getServerSnapshot` returns a referentially stable value (cached per store/initial data), never a fresh object per call, or React loops forever and hydration fails.
- Hooks must survive React 18/19 StrictMode double mount: acquire in effects, release in cleanups, and rely on the `LiveQueryCache` grace TTL (`DEFAULT_LIVE_CACHE_GRACE_MS`, 300 ms) instead of closing streams synchronously.

## `react-shim.d.ts` invariant

- `src/react-shim.d.ts` is a minimal ambient `declare module 'react'` covering only the hooks and types the SDK uses (`useSyncExternalStore`, `createContext`, `createElement`, `useContext`, `useEffect`, `useMemo`, `useRef`, `useState`, `useCallback`, `ReactNode`, `Context`, and friends).
- `tsc` never emits declarations for `.d.ts` inputs, so the shim never ships and never conflicts with a consumer's `@types/react`. Keep it that way: never rename it to `.ts`, never import it explicitly, never export from it.
- When React code needs a new React API, add the narrowest signature that matches `@types/react` to the shim in the same change. Never install `@types/react`.

## TypeScript compiler contract

`tsconfig.json` is fixed. Never relax any of these flags:

- `strict`, `noUncheckedIndexedAccess`, `exactOptionalPropertyTypes`, `noImplicitOverride`, `noFallthroughCasesInSwitch`.
- `verbatimModuleSyntax`: type-only imports and exports use `import type` / `export type` or inline `type` modifiers.
- `module` and `moduleResolution` are `NodeNext`: every relative import ends in `.js` (`./result.js`, `./live/index.js`), even though the source is `.ts`.
- `types: []`, `lib: ["ES2023", "DOM"]`: no ambient Node types. DOM types exist for typing only; runtime access still needs `typeof` guards.
- Under `exactOptionalPropertyTypes`, never assign `undefined` to an optional property. Build objects with conditional spreads: `...(value === undefined ? {} : { key: value })`.
- Under `noUncheckedIndexedAccess`, handle `undefined` from every index access (`items[0] ?? null`).
- No `any`, no `@ts-ignore`, no `@ts-expect-error`, no non-null `!` on values that can really be missing.

## Code rules

- **Zero comments** in `.ts` and `.d.ts` files: no `//`, `/* */` or `/** */` JSDoc. `scripts/verify.sh` fails on any comment line outside template literals.
- **Every `.ts` file is at most 800 lines.** Split by concern (`types.ts` / `types-data.ts` / `types-account.ts`, `react-provider.ts` / `react-hooks.ts` / `react-query.ts`) before a file reaches the limit.
- **Results, not exceptions.** Every public async API resolves to `SdkResult<T>` (`{ ok: true, data } | { ok: false, error: SdkError }`). Expected failures (HTTP errors, network, timeout, abort, parse, validation) are `fail(createSdkError(...))`, never thrown. Throw only for programmer errors that cannot be represented as a result (for example a hook used outside `TerraScaleProvider`).
- New SDK-originated error codes are added to `KnownErrorCode` in `src/result.ts` in the same change. Validation of caller input uses `kind: 'invalid'` (`validation_error`, `invalid_document`); body problems use `invalid_json` / `empty_response`.
- Validate paths before sending (`pathOf`, `scopedPath`, `keyPath`): an empty, `.` or `..` segment, `\` or a control character is an `invalid` result, never a request.
- Never mutate caller-supplied objects or arrays. Copy before merging (for example `$unset` merging returns a new patch with a deduplicated list).
- Copy server JSON with prototype-pollution safety: `__proto__`, `constructor` and `prototype` keys are defined as own data properties, never assigned through `obj[key] = ...` on a plain object.
- `exports` keys, public names and option names are API. Renaming or removing one is a breaking change; add a new name instead.

## Hot-path performance invariants

These paths run per request, per SSE line or per live frame. Keep them allocation-light and never regress them:

- **No `JSON.stringify` for equality or diffing.** Aggregate rows are compared with the structural `sameRecord` helper; row identity uses server hashes.
- **`LiveSnapshot.byId` is lazy.** The `Map` is built on first access with a plain `for` loop and memoized per snapshot. Never build it eagerly.
- **Bookmarks are parsed once.** `SessionState` caches the `ParsedBookmark` beside the raw string; `observeBookmark` parses only the incoming header and compares against the cache.
- **Transport pre-normalizes.** The base URL (trailing slashes stripped) and default headers (flat `[name, value]` list) are computed once in the `Transport` constructor. `buildUrl` skips `URLSearchParams` when there are no query values. No `AbortController` is allocated when there is neither a timeout nor a caller signal.
- **JSON bodies are read under the timeout.** `json()` and `jsonWithHeaders()` keep the request timeout active through `response.text()`. Optimistic live writes use `jsonWithHeaders()` so a stalled body can never leave a mutation pending forever. Blank bodies are detected with a char-code scan, never `text.trim()`.
- **`SseParser` scans with `indexOf`.** It splits lines with `indexOf('\n')`, handles `\r\n`, `\r` and a `\r` split across chunks, strips a leading UTF-8 BOM once, ignores `id:` values containing NUL, and has a zero-array fast path for single-line `data:` events.
- **Live engine:** `copyRecord` uses a shallow spread unless a dangerous key is present; `watches` iterates `#entries` without spreading; `debounceMs: 0` connects inside the scheduling microtask without an extra `setTimeout`.
- No closures, `Array.prototype` chains or spread copies inside per-row or per-line loops when a plain `for` loop works.

## Live and React contracts

- One `LiveSession` carries at most 16 queries (`DEFAULT_MAX_QUERIES_PER_SESSION`). `LiveQueryCache` pools sessions, deduplicates by `canonicalKey(kind, collection, payload)` (recursively key-sorted, `undefined` skipped, `Date` as ISO), ref-counts with idempotent `release()`, and closes idle sessions after the grace TTL so no stream leaks.
- `LiveSession` exposes `resync()`; with `autoResync !== false` it resyncs on browser `online` and `visibilitychange` (visible) and detaches those listeners in `close()`.
- `useLive` / `useSignal` stay backward compatible: the one-argument forms keep their exact behaviour; selector forms memoize with `equals` (default `Object.is`) so `useSyncExternalStore` always receives a stable value.
- Hooks that accept `initialData` render it identically on the server and on the first client render.

## Docs

Public API changes update `src/TerraScale.Docs/Pages/Views/SdkTypeScriptPage.razor` and the `src/TerraScale.Docs/Pages/ViewModels/SdkTypeScriptSnippets*.cs` files in the same change, and new headings are added to the `sdk-typescript` entry in `DocsCatalog.cs`. Snippets compile against the current API, contain zero comments, and every `.cs` and `.razor` file stays at most 800 lines.

## Verification

Run from `sdk/ts/` before every push that touches it:

1. `npm ci` (first time only).
2. `npm run typecheck`
3. `npm run build`
4. `npm pack --dry-run --json --ignore-scripts`, then confirm the listing contains `dist/index.js`, `dist/index.d.ts`, `dist/react.js` and `dist/signals.js`, and no `src/` path.
5. `head -1 dist/react*.js` prints `'use client';` for every React module, and `grep -l "use client" dist/index.js dist/signals.js dist/live/*.js` prints nothing.

Then run the root verification from the repository root: `bash scripts/verify.sh --e2e`.
