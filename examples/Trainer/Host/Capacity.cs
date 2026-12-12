using System.Diagnostics;
using System.Security.Cryptography;
using Wasmtime;
using Wasmtime.Components;

internal sealed partial class Capacity : IDisposable
{
    private readonly Engine engine = new(new Config().WithComponentModel(true).WithFuelConsumption(true));
    private readonly Lock gate = new();
    private readonly ILogger<Capacity> logger;
    private readonly string path;
    private Component active;

    public Capacity(IHostEnvironment host, ILogger<Capacity> logger)
    {
        this.logger = logger;
        path = Path.Combine(host.ContentRootPath, "../Rules/bin/published/Rules.wasm");
        active = Load();
    }

    public int Available(int capacity, int booked)
    {
        lock (gate)
        {
            return Call(active, capacity, booked);
        }
    }

    public bool Deploy()
    {
        Component next;
        try
        {
            next = Load();
        }
        catch (Exception error) when (error is WasmtimeException or IOException or InvalidOperationException or ArgumentException)
        {
            Rejected(logger, error);
            return false;
        }

        Component previous;
        lock (gate)
        {
            previous = active;
            active = next;
        }
        previous.Dispose();
        return true;
    }

    private Component Load()
    {
        var start = Stopwatch.GetTimestamp();
        var bytes = File.ReadAllBytes(path);
        var candidate = Component.FromBytes(engine, bytes);
        try
        {
            if (Call(candidate, 8, 3) != 5 || Call(candidate, 1, 1) != 0 || Call(candidate, 501, 0) != -1)
            {
                throw new InvalidOperationException("Invalid capacity rules.");
            }
            if (logger.IsEnabled(LogLevel.Information))
            {
                var milliseconds = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                var version = Convert.ToHexString(SHA256.HashData(bytes))[..12];
                Prepared(logger, version, milliseconds);
            }
            return candidate;
        }
        catch
        {
            candidate.Dispose();
            throw;
        }
    }

    private int Call(Component component, int capacity, int booked)
    {
        using var linker = new ComponentLinker(engine);
        using (var root = linker.Root())
        using (var environment = root.AddInstance("wasi:cli/environment@0.3.2"))
        {
            environment.DefineFunction("get-environment", static (_, results) => results[0] = ComponentValue.List([]));
        }
        using var store = new Store(engine) { Fuel = 1_000_000 };
        store.SetLimits(32 * 1024 * 1024);
        var instance = linker.Instantiate(store, component);
        var function = instance.GetFunction("available") ?? throw new InvalidOperationException("Missing available export.");
        return function.Call(ComponentValue.S32(capacity), ComponentValue.S32(booked))?.AsS32() ?? -1;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Prepared {Version} in {Milliseconds:F2} ms")]
    private static partial void Prepared(ILogger logger, string version, double milliseconds);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Rejected component, retaining current version")]
    private static partial void Rejected(ILogger logger, Exception error);

    public void Dispose()
    {
        active.Dispose();
        engine.Dispose();
    }
}
