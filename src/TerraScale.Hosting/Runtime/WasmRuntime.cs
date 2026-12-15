using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Wasmtime;
using Wasmtime.Components;
using WasmEngine = Wasmtime.Engine;

namespace TerraScale.Hosting;

public readonly union WasmCompileResult(CompiledApp, HostingError);

public sealed class WasmRuntime : IDisposable
{
    private readonly WasmEngine engine = new(new Config()
        .WithComponentModel(true)
        .WithFuelConsumption(true)
        .WithWasmThreads(false)
        .WithMemory64(false));

    public WasmCompileResult Compile(byte[] component)
    {
        if (component is not { Length: > 0 and <= HostingLimits.MaxComponentBytes })
        {
            return HostingError.Invalid("The application component size is invalid.");
        }

        Component? compiled = null;
        try
        {
            compiled = Component.FromBytes(engine, component);
            var handle = compiled.GetExport("handle");
            if (handle is null)
            {
                return HostingError.Invalid("The application must export handle.");
            }

            var app = new CompiledApp(engine, compiled, handle);
            compiled = null;
            return app;
        }
        catch (Exception error) when (error is WasmtimeException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            return HostingError.Invalid("The application component is invalid.");
        }
        finally
        {
            compiled?.Dispose();
        }
    }

    public void Dispose() => engine.Dispose();
}

public sealed class CompiledApp : IDisposable
{
    private static readonly JsonSerializerOptions ComponentInput = new(HostingJson.Options)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private const ulong MaxRandomBytes = 4096;

    private readonly WasmEngine engine;
    private readonly Component component;
    private readonly ComponentExport handle;

    internal CompiledApp(WasmEngine engine, Component component, ComponentExport handle)
    {
        this.engine = engine;
        this.component = component;
        this.handle = handle;
    }

    public AppReplyResult Invoke(AppRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        try
        {
            if (Encoding.UTF8.GetByteCount(request.Body) > HostingLimits.MaxRequestBytes)
            {
                return HostingError.Invalid("The application request body is too large.");
            }

            var input = JsonSerializer.SerializeToElement(request, ComponentInput);
            if (JsonMarshal.GetRawUtf8Value(input.GetProperty("fields")).Length > HostingLimits.MaxRequestBytes
                || JsonMarshal.GetRawUtf8Value(input.GetProperty("state")).Length > HostingLimits.MaxStateBytes
                || JsonMarshal.GetRawUtf8Value(input.GetProperty("shared")).Length > HostingLimits.MaxStateBytes
                || JsonMarshal.GetRawUtf8Value(input.GetProperty("documents")).Length > HostingLimits.MaxStateBytes
                || JsonMarshal.GetRawUtf8Value(input.GetProperty("results")).Length > HostingLimits.MaxStateBytes
                || JsonMarshal.GetRawUtf8Value(input).Length > 3 * HostingLimits.MaxStateBytes + 2 * HostingLimits.MaxRequestBytes)
            {
                return HostingError.Invalid("The application request is too large.");
            }

            using var linker = new ComponentLinker(engine);
            using (var root = linker.Root())
            using (var environment = root.AddInstance("wasi:cli/environment@0.3.2"))
            {
                environment.DefineFunction("get-environment", static (_, results) =>
                {
                    if (results.Length == 1)
                    {
                        results[0] = ComponentValue.List([]);
                    }
                });
            }
            using (var root = linker.Root())
            using (var clock = root.AddInstance("wasi:clocks/monotonic-clock@0.3.2"))
            {
                clock.DefineFunction("now", static (_, results) =>
                {
                    if (results.Length == 1)
                    {
                        results[0] = ComponentValue.U64((ulong)Stopwatch.GetElapsedTime(0).Ticks * 100UL);
                    }
                });
            }
            var randomLimitExceeded = false;
            using (var root = linker.Root())
            using (var random = root.AddInstance("wasi:random/random@0.3.2"))
            {
                random.DefineFunction("get-random-u64", static (_, results) =>
                {
                    if (results.Length == 1)
                    {
                        Span<byte> bytes = stackalloc byte[sizeof(ulong)];
                        RandomNumberGenerator.Fill(bytes);
                        results[0] = ComponentValue.U64(BitConverter.ToUInt64(bytes));
                    }
                });
                random.DefineFunction("get-random-bytes", (arguments, results) =>
                {
                    if (results.Length == 1)
                    {
                        var requested = arguments.Length == 1 ? arguments[0].AsU64() : 0;
                        randomLimitExceeded |= requested > MaxRandomBytes;
                        var length = randomLimitExceeded ? 0 : (int)requested;
                        var bytes = RandomNumberGenerator.GetBytes(length);
                        var items = new ComponentValue[length];
                        for (var i = 0; i < length; i++)
                        {
                            items[i] = ComponentValue.U8(bytes[i]);
                        }
                        results[0] = ComponentValue.List(items);
                    }
                });
            }

            using var store = new Store(engine) { Fuel = 100_000_000 };
            store.SetLimits(memorySize: 64 * 1024 * 1024, tableElements: 16_384, instances: 16, tables: 8, memories: 1);
            var function = linker.Instantiate(store, component).GetFunction(handle);
            if (function is not { ParameterCount: 1, HasResult: true })
            {
                return HostingError.Invalid("The application must export handle(request: string) -> string.");
            }

            var result = function.Call(ComponentValue.String(input.GetRawText()));
            if (randomLimitExceeded || result is not { Kind: ComponentValueKind.String })
            {
                return HostingError.Failed();
            }

            var output = result.AsString();
            if (Encoding.UTF8.GetByteCount(output) > HostingLimits.MaxResponseBytes)
            {
                return HostingError.Failed();
            }

            return JsonSerializer.Deserialize<AppReply>(output, HostingJson.Options) is { } reply
                ? reply
                : HostingError.Failed();
        }
        catch (Exception error) when (error is WasmtimeException or JsonException or ArgumentException
            or InvalidOperationException or NotSupportedException or OverflowException)
        {
            return HostingError.Failed();
        }
    }

    public void Dispose()
    {
        handle.Dispose();
        component.Dispose();
    }
}
