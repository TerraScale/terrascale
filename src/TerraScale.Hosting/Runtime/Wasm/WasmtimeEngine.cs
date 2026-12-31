using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
using System.Text;
using TerraScale.Hosting.Runtime.Wasm.Native;

namespace TerraScale.Hosting;

public sealed record WasmtimeEngineOptions
{
    public nuint MaxWasmStackBytes { get; init; } = 512 * 1024;
    public int EpochTickMs { get; init; } = 10;
    public bool ParallelCompilation { get; init; } = true;
    public bool MemoryInitCow { get; init; } = true;
    public bool EnableSimd { get; init; } = true;
    public bool EnableBulkMemory { get; init; } = true;
    public bool EnableMultiValue { get; init; } = true;
    public bool EnableExceptionProfile { get; init; }
    public bool ConsumeFuel { get; init; }
    public bool UsePoolingAllocator { get; init; }
    public uint PoolingTotalInstances { get; init; } = 64;
    public nuint PoolingMaxMemoryBytes { get; init; } = 128 * 1024 * 1024;
    public nuint PoolingTableElements { get; init; } = 100_000;
    public uint PoolingMaxUnusedWarmSlots { get; init; } = 4;
    public nuint PoolingLinearMemoryKeepResident { get; init; } = 64 * 1024;
    public nuint PoolingTableKeepResident { get; init; }
}

public sealed partial class WasmtimeEngine : IDisposable
{
    private readonly WasmtimeEngineHandle handle;
    private readonly ManualResetEventSlim stopSignal = new(false);
    private readonly Thread tickerThread;
    private readonly int epochTickMs;
    private long currentEpoch;
    private int disposed;

    public WasmtimeEngine(WasmtimeEngineOptions? options = null)
        : this(options, false)
    {
    }

    internal bool UsesExceptions { get; }

    internal WasmtimeEngine(WasmtimeEngineOptions? options, bool exceptions)
    {
        UsesExceptions = exceptions;
        Options = options ?? new WasmtimeEngineOptions();
        if (Options.EpochTickMs <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "EpochTickMs must be positive.");
        }

        if (Options.MaxWasmStackBytes < 64 * 1024)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MaxWasmStackBytes must be at least 64 KiB.");
        }

        NativeMemoryTuning.ConfigureOnce();
        if (Options.ParallelCompilation && OperatingSystem.IsLinux())
        {
            var workers = Math.Clamp(Environment.ProcessorCount / 2, 1, 6);
            _ = SetEnvironment("RAYON_NUM_THREADS", workers.ToString(CultureInfo.InvariantCulture), 0);
        }

        epochTickMs = Options.EpochTickMs;
        ConfigFingerprint = BuildConfigFingerprint(Options) + (exceptions ? ";exceptions=1;gc-support=1" : string.Empty);
        CpuFingerprint = BuildCpuFingerprint();

        var config = WasmtimeNative.ConfigNew();
        if (config == 0)
        {
            throw new InvalidOperationException("Failed to allocate Wasmtime config.");
        }

        nint poolingConfig = 0;
        var configConsumed = false;
        try
        {
            WasmtimeNative.ConfigStrategySet(config, WasmtimeConstants.StrategyCranelift);
            WasmtimeNative.ConfigCraneliftOptLevelSet(config, WasmtimeConstants.OptLevelSpeed);
            WasmtimeNative.ConfigProfilerSet(config, WasmtimeConstants.ProfilingStrategyNone);
            WasmtimeNative.ConfigDebugInfoSet(config, false);
            WasmtimeNative.ConfigConsumeFuelSet(config, Options.ConsumeFuel);
            WasmtimeNative.ConfigEpochInterruptionSet(config, true);
            WasmtimeNative.ConfigMaxWasmStackSet(config, Options.MaxWasmStackBytes);
            WasmtimeNative.ConfigParallelCompilationSet(config, Options.ParallelCompilation);
            WasmtimeNative.ConfigMemoryInitCowSet(config, Options.MemoryInitCow);
            WasmtimeNative.ConfigSignalsBasedTrapsSet(config, true);
            WasmtimeNative.ConfigNativeUnwindInfoSet(config, true);

            WasmtimeNative.ConfigWasmThreadsSet(config, false);
            WasmtimeNative.ConfigSharedMemorySet(config, false);
            WasmtimeNative.ConfigWasmTailCallSet(config, false);
            WasmtimeNative.ConfigWasmFunctionReferencesSet(config, false);
            WasmtimeNative.ConfigWasmGcSet(config, false);
            WasmtimeNative.ConfigGcSupportSet(config, exceptions);
            WasmtimeNative.ConfigWasmReferenceTypesSet(config, true);
            WasmtimeNative.ConfigWasmSimdSet(config, Options.EnableSimd);
            WasmtimeNative.ConfigWasmRelaxedSimdSet(config, false);
            WasmtimeNative.ConfigWasmBulkMemorySet(config, Options.EnableBulkMemory);
            WasmtimeNative.ConfigWasmMultiValueSet(config, Options.EnableMultiValue);
            WasmtimeNative.ConfigWasmMultiMemorySet(config, false);
            WasmtimeNative.ConfigWasmMemory64Set(config, false);
            WasmtimeNative.ConfigWasmWideArithmeticSet(config, false);
            WasmtimeNative.ConfigWasmExceptionsSet(config, exceptions);
            WasmtimeNative.ConfigWasmCustomPageSizesSet(config, false);
            WasmtimeNative.ConfigWasmCompactImportsSet(config, false);
            WasmtimeNative.ConfigWasmStackSwitchingSet(config, false);
            WasmtimeNative.ConfigWasmComponentModelSet(config, false);

            if (Options.UsePoolingAllocator)
            {
                poolingConfig = WasmtimeNative.PoolingConfigNew();
                if (poolingConfig == 0)
                {
                    throw new InvalidOperationException("Failed to allocate Wasmtime pooling config.");
                }

                var instances = Math.Max(1u, Options.PoolingTotalInstances);
                WasmtimeNative.PoolingConfigTotalCoreInstancesSet(poolingConfig, instances);
                WasmtimeNative.PoolingConfigTotalMemoriesSet(poolingConfig, instances);
                WasmtimeNative.PoolingConfigTotalTablesSet(poolingConfig, instances * 2);
                WasmtimeNative.PoolingConfigTotalComponentInstancesSet(poolingConfig, 0);
                WasmtimeNative.PoolingConfigTotalGcHeapsSet(poolingConfig, 0);
                WasmtimeNative.PoolingConfigMaxMemoriesPerModuleSet(poolingConfig, 1);
                WasmtimeNative.PoolingConfigMaxTablesPerModuleSet(poolingConfig, 2);
                WasmtimeNative.PoolingConfigMaxMemorySizeSet(poolingConfig, Options.PoolingMaxMemoryBytes);
                WasmtimeNative.PoolingConfigTableElementsSet(poolingConfig, Options.PoolingTableElements);
                WasmtimeNative.PoolingConfigMaxUnusedWarmSlotsSet(poolingConfig, Options.PoolingMaxUnusedWarmSlots);
                WasmtimeNative.PoolingConfigLinearMemoryKeepResidentSet(poolingConfig, Options.PoolingLinearMemoryKeepResident);
                WasmtimeNative.PoolingConfigTableKeepResidentSet(poolingConfig, Options.PoolingTableKeepResident);
                WasmtimeNative.PoolingAllocationStrategySet(config, poolingConfig);
            }

            configConsumed = true;
            var enginePtr = WasmtimeNative.EngineNewWithConfig(config);
            if (enginePtr == 0)
            {
                throw new InvalidOperationException("Failed to initialize Wasmtime engine.");
            }

            handle = new WasmtimeEngineHandle(enginePtr);
        }
        catch
        {
            if (!configConsumed)
            {
                WasmtimeNative.ConfigDelete(config);
            }

            throw;
        }
        finally
        {
            if (poolingConfig != 0)
            {
                WasmtimeNative.PoolingConfigDelete(poolingConfig);
            }
        }

        tickerThread = new Thread(EpochTickerLoop)
        {
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal,
            Name = "terrascale-wasmtime-epoch",
        };
        tickerThread.Start();
    }

    public WasmtimeEngineOptions Options { get; }

    public string ConfigFingerprint { get; }

    public string CpuFingerprint { get; }

    public long CurrentEpoch => Volatile.Read(ref currentEpoch);

    public int EpochTickMs => epochTickMs;

    internal WasmtimeEngineHandle Handle
    {
        get
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
            return handle;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        stopSignal.Set();
        if (tickerThread.IsAlive && tickerThread.ManagedThreadId != Environment.CurrentManagedThreadId)
        {
            tickerThread.Join(TimeSpan.FromSeconds(2));
        }

        stopSignal.Dispose();
        handle.Dispose();
    }

    private void EpochTickerLoop()
    {
        var addedRef = false;
        try
        {
            handle.DangerousAddRef(ref addedRef);
            var enginePtr = handle.DangerousGetHandle();
            while (!stopSignal.Wait(epochTickMs))
            {
                WasmtimeNative.EngineIncrementEpoch(enginePtr);
                Interlocked.Increment(ref currentEpoch);
            }
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            if (addedRef)
            {
                handle.DangerousRelease();
            }
        }
    }

    [LibraryImport("libc", EntryPoint = "setenv", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int SetEnvironment(string name, string value, int overwrite);

    private static string BuildConfigFingerprint(WasmtimeEngineOptions options)
    {
        var sb = new StringBuilder(160);
        sb.Append("v=").Append(WasmtimeConstants.Version);
        sb.Append(";strat=cranelift;opt=speed");
        sb.Append(";stack=").Append(((ulong)options.MaxWasmStackBytes).ToString(CultureInfo.InvariantCulture));
        sb.Append(";cow=").Append(options.MemoryInitCow ? '1' : '0');
        sb.Append(";simd=").Append(options.EnableSimd ? '1' : '0');
        sb.Append(";bulk=").Append(options.EnableBulkMemory ? '1' : '0');
        sb.Append(";mv=").Append(options.EnableMultiValue ? '1' : '0');
        sb.Append(";ref=1;gc=0");
        sb.Append(";fuel=").Append(options.ConsumeFuel ? '1' : '0');
        sb.Append(";epoch=1;sig=1;unwind=1");
        return sb.ToString();
    }

    private static string BuildCpuFingerprint()
    {
        var sb = new StringBuilder(128);
        sb.Append(RuntimeInformation.OSArchitecture);
        sb.Append('|').Append(RuntimeInformation.ProcessArchitecture);
        sb.Append('|').Append(OperatingSystem.IsLinux() ? "linux" : OperatingSystem.IsMacOS() ? "macos" : OperatingSystem.IsWindows() ? "windows" : "other");

        if (X86Base.IsSupported)
        {
            sb.Append("|x86:");
            if (Sse42.IsSupported)
            {
                sb.Append("sse42,");
            }

            if (Popcnt.IsSupported)
            {
                sb.Append("popcnt,");
            }

            if (Lzcnt.IsSupported)
            {
                sb.Append("lzcnt,");
            }

            if (Bmi1.IsSupported)
            {
                sb.Append("bmi1,");
            }

            if (Bmi2.IsSupported)
            {
                sb.Append("bmi2,");
            }

            if (Avx.IsSupported)
            {
                sb.Append("avx,");
            }

            if (Avx2.IsSupported)
            {
                sb.Append("avx2,");
            }

            if (Fma.IsSupported)
            {
                sb.Append("fma,");
            }

            if (System.Runtime.Intrinsics.X86.Aes.IsSupported)
            {
                sb.Append("aes,");
            }

            if (Pclmulqdq.IsSupported)
            {
                sb.Append("pclmul,");
            }

            if (Avx512F.IsSupported)
            {
                sb.Append("avx512f,");
            }

            if (Avx512BW.IsSupported)
            {
                sb.Append("avx512bw,");
            }

            if (Avx512F.VL.IsSupported)
            {
                sb.Append("avx512vl,");
            }
        }
        else if (ArmBase.IsSupported)
        {
            sb.Append("|arm:");
            if (AdvSimd.IsSupported)
            {
                sb.Append("neon,");
            }

            if (System.Runtime.Intrinsics.Arm.Aes.IsSupported)
            {
                sb.Append("aes,");
            }

            if (Crc32.IsSupported)
            {
                sb.Append("crc32,");
            }

            if (Dp.IsSupported)
            {
                sb.Append("dp,");
            }

            if (Sha1.IsSupported)
            {
                sb.Append("sha1,");
            }

            if (Sha256.IsSupported)
            {
                sb.Append("sha256,");
            }

            if (Rdm.IsSupported)
            {
                sb.Append("rdm,");
            }
        }

        return sb.ToString();
    }
}
