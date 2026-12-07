# TerraScale .NET SDK agent rules (`sdk/dotnet/`)

These rules apply to `TerraScale.Sdk` and `TerraScale.Sdk.Generators`. They extend the root `AGENTS.md`. Every root rule still applies, except the two carve-outs in the next section, which hold only inside `sdk/dotnet/`.

## Carve-outs from the root rules

- **Native AOT and trimming are required here.** The root "No Native AOT or trimming constraints" rule does not apply to the SDK. `TerraScale.Sdk` is a NuGet package consumed by AOT, trimmed and JIT apps alike.
- **Source-generated JSON is required here.** The root "Do not write `*JsonContext` classes" rule does not apply to the SDK. SDK wire DTOs are serialized through the source-generated `SdkWireJsonContext`. `DefaultJsonTypeInfoResolver` is never the SDK's default resolver.
- Everything else in the root file applies unchanged: exhaustive `readonly union` outcomes, zero comments, the 800-line limit, `TimeProvider`, `System.Threading.Lock`, `TreatWarningsAsErrors=true`, no `.md` files outside the allowed paths, and direct pushes to `main`.

## Native AOT and trimming first

- `TerraScale.Sdk.csproj` keeps `<IsAotCompatible>true</IsAotCompatible>`, `<IsTrimmable>true</IsTrimmable>`, `<EnableTrimAnalyzer>true</EnableTrimAnalyzer>` and `<EnableAotAnalyzer>true</EnableAotAnalyzer>`. Never remove or weaken them.
- Every change builds with 0 warnings under `TreatWarningsAsErrors=true`, including `IL2026`, `IL2091`, `IL3050` and every other `IL2xxx`/`IL3xxx` trim and AOT warning.
- Never silence a trim or AOT warning with `#pragma warning disable`, `<NoWarn>`, `[UnconditionalSuppressMessage]` or `[DynamicDependency]` to hide reflection. Fix the root cause, or move the code behind the explicit reflection boundary below.
- Never add `Type.GetType(string)`, `Activator.CreateInstance`, `MakeGenericType`, `MakeGenericMethod`, `Expression.Compile`, `System.Reflection.Emit` or `dynamic` to SDK code paths.

## Reflection only where it genuinely makes sense

### Zero reflection by default

- Every SDK wire DTO (requests, responses, change events, live frames, failures) is registered on `SdkWireJsonContext` and serialized through its `JsonTypeInfo<T>`. Adding a wire type means adding a `[JsonSerializable]` entry to `SdkWireJsonContext` in the same change.
- Consumer generic document APIs (`Collection<T>`, `Live.Query<T>`, `TransactionBuilder.Create<T>`, typed subscriptions and every other `T`-shaped entry point) resolve `JsonTypeInfo<T>` in this fixed order:
  1. An explicit `JsonTypeInfo<T>` argument.
  2. `TerraScaleClientOptions.TypeInfoResolver`, the consumer's own STJ `JsonSerializerContext` or resolver chain.
  3. `TerraScaleCodecRegistry`, populated at module initialization by codecs that `TerraScale.Sdk.Generators` emits.
  4. `SdkWireJsonContext`, for SDK-owned types such as `JsonObject`, `JsonElement` and primitives.
- A type that resolves nowhere fails fast with `NotSupportedException` from `TerraScaleCodecRegistry` naming the type and listing the four fixes. Never fall back to reflection silently.
- Collection names resolve from `[TerraScaleCollection("name")]` through `TerraScaleCodecRegistry.TryGetCollectionName<T>`. Overloads that omit the collection name use only that path.

### Explicit opt-in reflection boundary

- Reflection is allowed only inside public entry points annotated with both `[RequiresUnreferencedCode]` and `[RequiresDynamicCode]`, currently `SdkJson.CreateReflectionResolver()` and `SdkJson.CreateReflectionOptions()`. They exist for JIT callers with dynamic or exotic runtime shapes.
- Annotations propagate. A caller of a reflection entry point is either annotated the same way or is consumer code that accepted the warning.
- Never reference `DefaultJsonTypeInfoResolver`, `JsonSerializerOptions.Default`, or any reflection API from constructors, static initializers, default options, hot paths, or internal wire code. When a consumer never calls a reflection entry point, the trimmer and ILC must remove the reflection code completely.

### `IReadOnlyDictionary<string, object?>`

- Dictionaries of boxed values are written by the reflection-free `SdkDynamicWriter` on `Utf8JsonWriter`. It handles `null`, `string`, `bool`, every numeric primitive, `decimal`, `DateTime`, `DateTimeOffset`, `Guid`, `JsonElement`, `JsonNode`, and nested dictionaries and lists of those.
- A boxed arbitrary POCO fails fast with an error that points the caller to `Collection<T>` or `JsonObject`. Never resolve its runtime type through reflection.

## Source generator rules (`TerraScale.Sdk.Generators`)

- Targets `netstandard2.0`, implements `IIncrementalGenerator` only, and keeps `<EnforceExtendedAnalyzerRules>true</EnforceExtendedAnalyzerRules>`. Never implement `ISourceGenerator`.
- Pipeline models are value-equatable records. Collections in models use `EquatableArray<T>`. Never put `ISymbol`, `SyntaxNode`, `Compilation` or `Location` in a model; carry plain strings and a value-equatable location record instead, so incremental caching works.
- Use `ForAttributeWithMetadataName` for `TerraScale.Sdk.TerraScaleDocumentAttribute` and `TerraScale.Sdk.TerraScaleCollectionAttribute`.
- Emit direct `System.Text.Json` codecs: a sealed `TerraScaleDocumentCodec<T>` subclass reading with `Utf8JsonReader`, writing with `Utf8JsonWriter`, and caching property names as `static readonly JsonEncodedText`. Roslyn generators cannot chain into the STJ source generator in the same compilation, so the SDK generator never emits `[JsonSerializable]` contexts for consumer types.
- Emitted codecs honour `[JsonPropertyName]`, `[JsonIgnore]`, `[JsonRequired]`, camelCase defaults, `required` members, primary constructors and init-only properties, and register through a `[ModuleInitializer]` calling `TerraScaleCodecRegistry.Register<T>` and `RegisterCollectionName<T>`.
- Generated files are `// <auto-generated/>` with `#nullable enable`, the single allowed exception to the zero-comments rule because the compiler requires the marker. Hand-written generator source has zero comments.
- Ship the generator inside `TerraScale.Sdk.nupkg` at `analyzers/dotnet/cs/TerraScale.Sdk.Generators.dll`. The generator project stays `<IsPackable>false</IsPackable>` and is referenced with `ReferenceOutputAssembly="false"`.
- Diagnostics use the `TSDK` prefix and the `TerraScale.Sdk` category. `TSDK001` to `TSDK004` are defined. Every new or changed diagnostic is recorded in `AnalyzerReleases.Unshipped.md`, and moves to `AnalyzerReleases.Shipped.md` when a package version ships. The two analyzer release files are tooling inputs read by `Microsoft.CodeAnalysis.Analyzers`, so updating them is part of changing a diagnostic.

## Performance invariants

- `TypedDocument<T>` and `TypedQueryPage<T>` deserialize in a single UTF-8 pass from the response bytes. Never parse into `StoredDocument`, call `SerializeToElement`, then `Deserialize<T>` again.
- `FilterValue` is a zero-allocation tagged struct. Never box a filter value or call `SerializeToElement` per value.
- HTTP JSON request bodies are written to pooled `ArrayPool<byte>` buffers and returned to the pool after the send. `$unset` patching runs in a single pass over the request body.
- `LivePatcher` patches top-level keys of the cached dictionary directly. Never round-trip a whole document through `JsonNode` or `JsonDocument` to apply a patch.
- Path validation is span-based in `SdkPath.Validate`. SSE parsing works on UTF-8 bytes and never decodes a whole frame to `string` before splitting lines.
- Do not add LINQ, closures, or per-call allocations on request, response, SSE or live patch hot paths.

## Public API rules

- Every SDK outcome is a `readonly union` whose failure case is `ApiFailure`. A new failure mode is a new union case.
- Docs and samples switch exhaustively with no `_ =>` arm. Public API changes update `src/TerraScale.Docs/Pages/Views/SdkDotnetPage.razor` and `src/TerraScale.Docs/Pages/ViewModels/SdkDotnetSnippets.cs` in the same change.
- Every `.cs` file is at most 800 lines, including generator source.
- Use `TimeProvider` for time and `System.Threading.Lock` for locking.

## Verification

Run all of these from the repository root before every push that touches `sdk/dotnet/`:

1. `dotnet build sdk/dotnet/TerraScale.Sdk.slnx -c Release -warnaserror`
2. `dotnet pack sdk/dotnet/TerraScale.Sdk/TerraScale.Sdk.csproj -c Release -o artifacts/sdk`, then confirm `analyzers/dotnet/cs/TerraScale.Sdk.Generators.dll` is inside the `.nupkg` with `unzip -l artifacts/sdk/TerraScale.Sdk.*.nupkg`.
3. A Native AOT smoke publish of a console app that references the packed SDK and uses `[TerraScaleCollection]`, with `PublishAot=true` and `-warnaserror`. It must report 0 `IL2xxx`/`IL3xxx` warnings.
4. The root verification: `dotnet build TerraScale.slnx -c Release -warnaserror` and `bash scripts/verify.sh --e2e`.
