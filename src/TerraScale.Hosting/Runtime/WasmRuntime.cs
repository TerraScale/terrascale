using System.Diagnostics;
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

    private readonly ComponentLinker linker;

    public WasmRuntime()
    {
        try
        {
            linker = CompiledApp.CreateLinker(engine);
        }
        catch
        {
            engine.Dispose();
            throw;
        }
    }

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

            var app = new CompiledApp(engine, linker, compiled, handle);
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

    public void Dispose()
    {
        linker.Dispose();
        engine.Dispose();
    }
}

public sealed class CompiledApp : IDisposable
{
    private static readonly JsonSerializerOptions ComponentInput = new(HostingJson.Options)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private const int MaxRandomBytes = 4096;
    private const int MaxInputBytes = 3 * HostingLimits.MaxStateBytes + 2 * HostingLimits.MaxRequestBytes;

    [ThreadStatic]
    private static Invocation? current;

    private readonly WasmEngine engine;
    private readonly ComponentLinker linker;
    private readonly Component component;
    private readonly ComponentExport handle;

    internal CompiledApp(WasmEngine engine, ComponentLinker linker, Component component, ComponentExport handle)
    {
        this.engine = engine;
        this.linker = linker;
        this.component = component;
        this.handle = handle;
    }

    internal static ComponentLinker CreateLinker(WasmEngine engine)
    {
        var linker = new ComponentLinker(engine);
        try
        {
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
                random.DefineFunction("get-random-bytes", static (arguments, results) =>
                {
                    if (results.Length == 1)
                    {
                        var invocation = current ?? throw new InvalidOperationException("Random bytes require an active invocation.");
                        var requested = arguments.Length == 1 ? arguments[0].AsU64() : 0;
                        invocation.RandomLimitExceeded |= requested > MaxRandomBytes;
                        var length = invocation.RandomLimitExceeded ? 0 : (int)requested;
                        Span<byte> bytes = stackalloc byte[MaxRandomBytes];
                        bytes = bytes[..length];
                        RandomNumberGenerator.Fill(bytes);
                        var items = new ComponentValue[length];
                        for (var i = 0; i < length; i++)
                        {
                            items[i] = ComponentValue.U8(bytes[i]);
                        }
                        results[0] = ComponentValue.List(items);
                    }
                });
            }

            return linker;
        }
        catch
        {
            linker.Dispose();
            throw;
        }
    }

    public AppReplyResult Invoke(AppRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var previous = current;
        var invocation = new Invocation();
        try
        {
            if (Encoding.UTF8.GetByteCount(request.Body) > HostingLimits.MaxRequestBytes)
            {
                return HostingError.Invalid("The application request body is too large.");
            }

            var input = JsonSerializer.SerializeToUtf8Bytes(request, ComponentInput);
            if (!WithinInputLimits(input))
            {
                return HostingError.Invalid("The application request is too large.");
            }

            current = invocation;
            using var store = new Store(engine) { Fuel = 100_000_000 };
            store.SetLimits(memorySize: 64 * 1024 * 1024, tableElements: 16_384, instances: 16, tables: 8, memories: 1);
            var function = linker.Instantiate(store, component).GetFunction(handle);
            if (function is not { ParameterCount: 1, HasResult: true })
            {
                return HostingError.Invalid("The application must export handle(request: string) -> string.");
            }

            var result = function.Call(ComponentValue.String(Encoding.UTF8.GetString(input)));
            if (invocation.RandomLimitExceeded || result is not { Kind: ComponentValueKind.String })
            {
                return HostingError.Failed();
            }

            var output = result.AsString();
            if (output.Length > HostingLimits.MaxResponseBytes || Encoding.UTF8.GetByteCount(output) > HostingLimits.MaxResponseBytes)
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
        finally
        {
            current = previous;
        }
    }

    private static bool WithinInputLimits(ReadOnlySpan<byte> input)
    {
        if (input.Length > MaxInputBytes)
        {
            return false;
        }

        var reader = new Utf8JsonReader(input);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
        {
            return false;
        }

        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            var limit = reader.ValueTextEquals("fields"u8) ? HostingLimits.MaxRequestBytes
                : reader.ValueTextEquals("state"u8) || reader.ValueTextEquals("shared"u8)
                    || reader.ValueTextEquals("documents"u8) || reader.ValueTextEquals("results"u8) ? HostingLimits.MaxStateBytes
                : int.MaxValue;
            reader.Read();
            var start = reader.TokenStartIndex;
            reader.Skip();
            if (reader.BytesConsumed - start > limit)
            {
                return false;
            }
        }

        return true;
    }

    public void Dispose()
    {
        handle.Dispose();
        component.Dispose();
    }

    private sealed class Invocation
    {
        public bool RandomLimitExceeded { get; set; }
    }
}
