using System.Runtime.InteropServices;
using System.Text;
using Extism.Sdk;

namespace TerraScale.Hosting;

public sealed partial class ExtismModules
{
    private const int PagesPerMb = 16;
    private const int MaxWasm32Pages = 65_536;
    private const long FuelPerMillisecond = 100_000L;
    private const long MinFuelLimit = 100_000L;
    private const long MaxFuelLimit = 60_000_000_000L;

    private static ReadOnlySpan<byte> CoreWasmHeader => [0x00, 0x61, 0x73, 0x6d, 0x01, 0x00, 0x00, 0x00];

    private static readonly Lock NativeEnvGate = new();

    private readonly Dictionary<string, IAppHostModule> hostModules;
    private readonly string cacheRoot;
    private readonly Lock cacheGate = new();
    private bool cacheConfigured;

    public ExtismModules(IEnumerable<IAppHostModule> hostModules, string dataDirectory)
    {
        ArgumentNullException.ThrowIfNull(hostModules);
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);

        this.hostModules = new Dictionary<string, IAppHostModule>(StringComparer.Ordinal);
        foreach (var module in hostModules)
        {
            ArgumentNullException.ThrowIfNull(module);
            if (string.IsNullOrWhiteSpace(module.Name))
            {
                throw new ArgumentException("Host module name must not be empty.", nameof(hostModules));
            }

            if (!this.hostModules.TryAdd(module.Name, module))
            {
                throw new ArgumentException($"Duplicate host module '{module.Name}'.", nameof(hostModules));
            }
        }

        cacheRoot = Path.GetFullPath(Path.Combine(dataDirectory, "extism-cache"));
    }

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

        if (!TryEnsureCacheConfigured())
        {
            return HostingError.Storage();
        }

        var manifest = new Manifest(new ByteArrayWasmSource(wasm, "main"))
        {
            Timeout = null,
            MemoryOptions = new MemoryOptions
            {
                MaxPages = ComputeMaxPages(limits.MemoryMb),
                MaxVarBytes = 0,
                MaxHttpResponseBytes = 0,
            },
        };

        var options = new PluginIntializationOptions
        {
            WithWasi = true,
            FuelLimit = ComputeFuelLimit(limits.TimeoutMs),
        };

        HostFunction[] functions = ExtismHostBridge.CreateFunctions(hostModules);
        try
        {
            var compiled = new CompiledPlugin(manifest, functions, options);
            return new ExtismModule(compiled, functions);
        }
        catch (ExtismException)
        {
            DisposeFunctions(functions);
            return HostingError.Invalid("The application module could not be compiled.");
        }
        catch
        {
            DisposeFunctions(functions);
            throw;
        }
    }

    private bool TryEnsureCacheConfigured()
    {
        if (Volatile.Read(ref cacheConfigured))
        {
            return true;
        }

        lock (cacheGate)
        {
            if (cacheConfigured)
            {
                return true;
            }

            try
            {
                var cacheDir = Path.Combine(cacheRoot, "wasmtime");
                var configPath = Path.Combine(cacheRoot, "cache.toml");
                Directory.CreateDirectory(cacheDir);

                var escapedDir = cacheDir.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);
                var toml = $"[cache]\ndirectory = \"{escapedDir}\"\ncleanup-interval = \"1d\"\nfiles-total-size-soft-limit = \"512Mi\"\n";
                var tempPath = Path.Combine(cacheRoot, $"cache.{Guid.NewGuid():N}.tmp");
                File.WriteAllText(tempPath, toml, new UTF8Encoding(false));
                File.Move(tempPath, configPath, overwrite: true);

                SetNativeCacheConfig(configPath);
                Volatile.Write(ref cacheConfigured, true);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }
    }

    private static void SetNativeCacheConfig(string configPath)
    {
        lock (NativeEnvGate)
        {
            Environment.SetEnvironmentVariable("EXTISM_CACHE_CONFIG", configPath);
            if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            {
                _ = SetEnv("EXTISM_CACHE_CONFIG", configPath, 1);
            }
        }
    }

    [LibraryImport("libc", EntryPoint = "setenv", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int SetEnv(string name, string value, int overwrite);

    private static int ComputeMaxPages(int memoryMb)
    {
        long pages = (long)memoryMb * PagesPerMb;
        return (int)Math.Min(pages, MaxWasm32Pages);
    }

    private static long ComputeFuelLimit(int timeoutMs)
    {
        long scaled = (long)timeoutMs * FuelPerMillisecond;
        return Math.Clamp(scaled, MinFuelLimit, MaxFuelLimit);
    }

    private static void DisposeFunctions(HostFunction[] functions)
    {
        foreach (var function in functions)
        {
            function.Dispose();
        }
    }
}
