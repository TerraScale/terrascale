using System.Collections.Frozen;
using TerraScale.Hosting.Runtime.Wasm.Native;

namespace TerraScale.Hosting;

public sealed class WasmtimeModules : IDisposable
{
    private static ReadOnlySpan<byte> CoreWasmHeader => [0x00, 0x61, 0x73, 0x6d, 0x01, 0x00, 0x00, 0x00];

    private readonly WasmtimeEngine engine;
    private readonly bool ownsEngine;
    private readonly Lazy<WasmtimeModules>? exceptionModules;
    private readonly WasmHostBridge hostBridge;
    private readonly WasmCompileCache compileCache;
    private readonly TimeProvider time;
    private readonly Lock lifetime = new();
    private int references = 1;
    private bool disposed;

    public WasmtimeModules(
        IEnumerable<IAppHostModule> hostModules,
        string dataDirectory,
        TimeProvider? time = null,
        WasmtimeEngineOptions? engineOptions = null,
        long maxCacheBytes = WasmCompileCache.DefaultMaxBytes)
        : this(
            new WasmtimeEngine(engineOptions),
            ownsEngine: true,
            hostModules,
            dataDirectory,
            time,
            maxCacheBytes)
    {
    }

    public WasmtimeModules(
        WasmtimeEngine engine,
        IEnumerable<IAppHostModule> hostModules,
        string dataDirectory,
        TimeProvider? time = null,
        long maxCacheBytes = WasmCompileCache.DefaultMaxBytes)
        : this(
            engine,
            ownsEngine: false,
            hostModules,
            dataDirectory,
            time,
            maxCacheBytes)
    {
    }

    private WasmtimeModules(
        WasmtimeEngine engine,
        bool ownsEngine,
        IEnumerable<IAppHostModule> hostModules,
        string dataDirectory,
        TimeProvider? time,
        long maxCacheBytes,
        WasmCompileCache? sharedCache = null)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(hostModules);
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);

        this.engine = engine;
        this.ownsEngine = ownsEngine;
        this.time = time ?? TimeProvider.System;

        var map = new Dictionary<string, IAppHostModule>(StringComparer.Ordinal);
        try
        {
            foreach (var module in hostModules)
            {
                ArgumentNullException.ThrowIfNull(module);
                if (string.IsNullOrWhiteSpace(module.Name))
                {
                    throw new ArgumentException("Host module name must not be empty.", nameof(hostModules));
                }

                if (!map.TryAdd(module.Name, module))
                {
                    throw new ArgumentException($"Duplicate host module '{module.Name}'.", nameof(hostModules));
                }
            }

            hostBridge = new WasmHostBridge(engine, map);
            var cacheDir = Path.GetFullPath(Path.Combine(dataDirectory, "wasmtime-cache"));
            compileCache = sharedCache ?? new WasmCompileCache(cacheDir, this.time, maxCacheBytes);
            if (engine.Options.EnableExceptionProfile && !engine.Options.UsePoolingAllocator && !engine.UsesExceptions)
            {
                exceptionModules = new Lazy<WasmtimeModules>(() => new WasmtimeModules(
                    new WasmtimeEngine(engine.Options, true), true, map.Values, dataDirectory, this.time, maxCacheBytes, compileCache));
            }
        }
        catch
        {
            hostBridge?.Dispose();
            if (ownsEngine)
            {
                engine.Dispose();
            }

            throw;
        }
    }

    public WasmtimeEngine Engine => engine;

    public WasmCompileCache CompileCache => compileCache;

    public AppModuleResult Compile(byte[] wasm, AppModuleSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return Compile(wasm, source.Manifest.Limits);
    }

    public AppModuleResult Compile(byte[] wasm, AppManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return Compile(wasm, manifest.Limits);
    }

    public AppModuleResult Compile(byte[] wasm, AppManifestLimits limits)
    {
        ArgumentNullException.ThrowIfNull(limits);
        lock (lifetime)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            references++;
        }

        var transferred = false;
        try
        {
            if (exceptionModules is not null && wasm is { Length: <= AppPlatformLimits.MaxModuleBytes }
                && wasm.AsSpan().StartsWith(CoreWasmHeader)
                && WasmExceptionTags.HasDefinedTag(wasm.AsSpan(CoreWasmHeader.Length)))
            {
                return exceptionModules.Value.Compile(wasm, limits);
            }

            var result = CompileCore(wasm, limits);
            transferred = result is IAppModule;
            return result;
        }
        finally
        {
            if (!transferred)
            {
                ReleaseReference();
            }
        }
    }

    private AppModuleResult CompileCore(byte[] wasm, AppManifestLimits limits)
    {
        if (wasm is null || wasm.Length < CoreWasmHeader.Length)
        {
            return HostingError.Invalid("The application module is empty or truncated.");
        }

        if (wasm.Length > AppPlatformLimits.MaxModuleBytes)
        {
            return HostingError.Invalid("The application module exceeds the maximum allowed size.");
        }

        if (!wasm.AsSpan(0, CoreWasmHeader.Length).SequenceEqual(CoreWasmHeader))
        {
            return HostingError.Invalid("The application module must be a core WebAssembly 1.0 binary.");
        }

        if (limits.MemoryMb <= 0 || limits.TimeoutMs <= 0)
        {
            return HostingError.Invalid("The application limits are invalid.");
        }

        var cacheKey = compileCache.ComputeKey(wasm, engine);
        var loadedFromCache = compileCache.TryLoad(engine, cacheKey, out var moduleHandle);
        if (!loadedFromCache || moduleHandle is null)
        {
            var compileError = CompileFresh(wasm, out moduleHandle);
            if (compileError is not null || moduleHandle is null)
            {
                return compileError ?? HostingError.Invalid("The application module could not be compiled.");
            }
        }

        try
        {
            var validationError = ValidateModule(moduleHandle, out var handlerExports, out var initExportName);
            if (validationError is not null)
            {
                moduleHandle.Dispose();
                return validationError;
            }

            var preError = InstantiatePre(moduleHandle, out var instancePre);
            if (preError is not null || instancePre is null)
            {
                moduleHandle.Dispose();
                return preError ?? HostingError.Invalid("The application module could not be linked.");
            }

            if (!loadedFromCache)
            {
                _ = compileCache.TryStore(moduleHandle, cacheKey);
                NativeMemoryTuning.TryTrim();
            }

            return new WasmtimeModule(
                this,
                moduleHandle,
                instancePre,
                limits,
                handlerExports,
                initExportName,
                time,
                hostBridge.LogModule);
        }
        catch
        {
            moduleHandle.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        lock (lifetime)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
        }

        ReleaseReference();
    }

    internal void ReleaseReference()
    {
        lock (lifetime)
        {
            if (--references != 0)
            {
                return;
            }
        }

        if (exceptionModules is { IsValueCreated: true })
        {
            exceptionModules.Value.Dispose();
        }

        hostBridge.Dispose();
        if (ownsEngine)
        {
            engine.Dispose();
        }
    }

    private unsafe HostingError? CompileFresh(byte[] wasm, out WasmtimeModuleHandle? moduleHandle)
    {
        moduleHandle = null;
        var engineHandle = engine.Handle;
        var addedRef = false;
        try
        {
            engineHandle.DangerousAddRef(ref addedRef);
            fixed (byte* ptr = wasm)
            {
                var err = WasmtimeNative.ModuleNew(
                    engineHandle.DangerousGetHandle(),
                    ptr,
                    (nuint)wasm.Length,
                    out var modPtr);
                if (err != 0 || modPtr == 0)
                {
                    var detail = WasmtimeNative.TakeErrorMessage(err);
                    NativeMemoryTuning.TryTrim();
                    var msg = string.IsNullOrWhiteSpace(detail)
                        ? "The application module could not be compiled."
                        : $"The application module could not be compiled: {WasmtimeFaults.Truncate(detail)}";
                    return HostingError.Invalid(msg);
                }

                moduleHandle = new WasmtimeModuleHandle(modPtr);
                return null;
            }
        }
        finally
        {
            if (addedRef)
            {
                engineHandle.DangerousRelease();
            }
        }
    }

    private unsafe HostingError? ValidateModule(
        WasmtimeModuleHandle moduleHandle,
        out FrozenSet<string> handlerExports,
        out string? initExportName)
    {
        handlerExports = FrozenSet<string>.Empty;
        initExportName = null;

        var addedRef = false;
        try
        {
            moduleHandle.DangerousAddRef(ref addedRef);
            var modPtr = moduleHandle.DangerousGetHandle();

            WasmtimeNative.ModuleImports(modPtr, out var imports);
            try
            {
                for (nuint i = 0; i < imports.Size; i++)
                {
                    var imp = imports.Data[i];
                    var modName = WasmtimeNative.ReadUtf8(WasmtimeNative.ImporttypeModule(imp));
                    var fieldName = WasmtimeNative.ReadUtf8(WasmtimeNative.ImporttypeName(imp));
                    var extType = WasmtimeNative.ImporttypeType(imp);
                    var kind = WasmtimeNative.ExterntypeKind(extType);

                    if (kind != WasmtimeConstants.WasmExternFunc
                        || !hostBridge.IsSupportedImport(modName, fieldName))
                    {
                        return HostingError.Invalid($"Unsupported import '{modName}.{fieldName}'.");
                    }
                }
            }
            finally
            {
                WasmtimeNative.ImporttypeVecDelete(ref imports);
            }

            var hasMemory = false;
            var hasInitialize = false;
            var hasCallCtors = false;
            var handlers = new HashSet<string>(StringComparer.Ordinal);

            WasmtimeNative.ModuleExports(modPtr, out var exports);
            try
            {
                for (nuint i = 0; i < exports.Size; i++)
                {
                    var exp = exports.Data[i];
                    var name = WasmtimeNative.ReadUtf8(WasmtimeNative.ExporttypeName(exp));
                    var extType = WasmtimeNative.ExporttypeType(exp);
                    var kind = WasmtimeNative.ExterntypeKind(extType);

                    if (string.Equals(name, "_start", StringComparison.Ordinal))
                    {
                        return HostingError.Invalid("The application module must not export '_start'. Build as a reactor module.");
                    }

                    if (string.Equals(name, "memory", StringComparison.Ordinal))
                    {
                        if (kind != WasmtimeConstants.WasmExternMemory)
                        {
                            return HostingError.Invalid("The application export 'memory' must be a 32-bit linear memory.");
                        }

                        var memType = WasmtimeNative.ExterntypeAsMemorytypeConst(extType);
                        if (WasmtimeNative.MemorytypeIs64(memType) || WasmtimeNative.MemorytypeIsShared(memType))
                        {
                            return HostingError.Invalid("The application export 'memory' must be an unshared 32-bit linear memory.");
                        }

                        hasMemory = true;
                        continue;
                    }

                    if (string.Equals(name, "_initialize", StringComparison.Ordinal))
                    {
                        if (kind != WasmtimeConstants.WasmExternFunc
                            || !WasmtimeNative.IsVoidToVoid(WasmtimeNative.ExterntypeAsFunctypeConst(extType)))
                        {
                            return HostingError.Invalid("The application export '_initialize' must have signature () -> ().");
                        }

                        hasInitialize = true;
                        continue;
                    }

                    if (string.Equals(name, "__wasm_call_ctors", StringComparison.Ordinal))
                    {
                        if (kind != WasmtimeConstants.WasmExternFunc
                            || !WasmtimeNative.IsVoidToVoid(WasmtimeNative.ExterntypeAsFunctypeConst(extType)))
                        {
                            return HostingError.Invalid("The application export '__wasm_call_ctors' must have signature () -> ().");
                        }

                        hasCallCtors = true;
                        continue;
                    }

                    if (kind != WasmtimeConstants.WasmExternFunc || IsToolchainExport(name))
                    {
                        continue;
                    }

                    if (!WasmtimeNative.IsHandler(WasmtimeNative.ExterntypeAsFunctypeConst(extType)))
                    {
                        return HostingError.Invalid($"The application export '{name}' must have signature () -> i32.");
                    }

                    handlers.Add(name);
                }
            }
            finally
            {
                WasmtimeNative.ExporttypeVecDelete(ref exports);
            }

            if (!hasMemory)
            {
                return HostingError.Invalid("The application module must export a 32-bit linear memory named 'memory'.");
            }

            if (!handlers.Contains("handle"))
            {
                return HostingError.Invalid("The application module must export a handler named 'handle' with signature () -> i32.");
            }

            initExportName = hasInitialize ? "_initialize" : (hasCallCtors ? "__wasm_call_ctors" : null);
            handlerExports = handlers.ToFrozenSet(StringComparer.Ordinal);
            return null;
        }
        finally
        {
            if (addedRef)
            {
                moduleHandle.DangerousRelease();
            }
        }
    }

    private static bool IsToolchainExport(string name) =>
        name is "malloc" or "free" or "calloc" or "realloc"
            or "fminimum" or "fminimumf" or "fmaximum" or "fmaximumf"
            or "asyncify_start_unwind" or "asyncify_stop_unwind"
            or "asyncify_start_rewind" or "asyncify_stop_rewind" or "asyncify_get_state";

    private HostingError? InstantiatePre(WasmtimeModuleHandle moduleHandle, out WasmtimeInstancePreHandle? instancePre)
    {
        instancePre = null;
        var linkerHandle = hostBridge.Linker;
        var addedLinker = false;
        var addedModule = false;
        try
        {
            linkerHandle.DangerousAddRef(ref addedLinker);
            moduleHandle.DangerousAddRef(ref addedModule);
            var err = WasmtimeNative.LinkerInstantiatePre(
                linkerHandle.DangerousGetHandle(),
                moduleHandle.DangerousGetHandle(),
                out var prePtr);
            if (err != 0 || prePtr == 0)
            {
                var detail = WasmtimeNative.TakeErrorMessage(err);
                var msg = string.IsNullOrWhiteSpace(detail)
                    ? "The application module could not be linked."
                    : $"The application module could not be linked: {WasmtimeFaults.Truncate(detail)}";
                return HostingError.Invalid(msg);
            }

            instancePre = new WasmtimeInstancePreHandle(prePtr);
            return null;
        }
        finally
        {
            if (addedModule)
            {
                moduleHandle.DangerousRelease();
            }

            if (addedLinker)
            {
                linkerHandle.DangerousRelease();
            }
        }
    }
}
