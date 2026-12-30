namespace TerraScale.Hosting;

public sealed partial class AppPrecompiler : IAsyncDisposable, IDisposable
{
    public const int DefaultMaxReadyModules = 16;
    public const int DefaultMaxWarmEntries = 4096;
    public static readonly TimeSpan DefaultReadyTtl = TimeSpan.FromMinutes(10);

    private const int CompileWorkerNiceness = 15;
    private static readonly TimeSpan PrecompileMemoryWait = TimeSpan.FromSeconds(10);
    private static readonly AppManifestLimits DefaultPrecompileLimits = new(128, 30_000, 16);

    private readonly IAppBlobs _blobs;
    private readonly AppModuleCompile _compile;
    private readonly TimeProvider _time;
    private readonly AppMemoryBudget _memoryBudget;
    private readonly IDisposable _reclaimer;
    private readonly Func<AppKey, AppManifestLimits?>? _resolveHints;
    private readonly int _maxParallelCompiles;
    private readonly int _maxReadyModules;
    private readonly TimeSpan _readyTtl;
    private readonly Thread[] _workers;
    private readonly Lock _queueGate = new();
    private readonly Queue<CompileJob> _highQueue = new();
    private readonly Queue<CompileJob> _normalQueue = new();
    private readonly SemaphoreSlim _workSignal = new(0);
    private readonly TaskCompletionSource _workersStopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Lock _stateGate = new();
    private readonly Dictionary<string, CompileFlight> _inFlight = new(StringComparer.Ordinal);
    private readonly Dictionary<StagedKey, LinkedListNode<StagedEntry>> _staged = [];
    private readonly LinkedList<StagedEntry> _stagedLru = new();
    private readonly WarmModuleTracker _warmModules = new(DefaultMaxWarmEntries);
    private readonly CancellationTokenSource _shutdown = new();
    private int _aliveWorkers;
    private int _blobReads;
    private long _queuedBytes;
    private bool _closing;
    private int _disposed;
    private long _compileCount;
    private long _dedupHitCount;
    private long _stagedHitCount;

    public AppPrecompiler(
        IAppBlobs blobs,
        AppModuleCompile compile,
        TimeProvider time,
        int maxParallelCompiles = 0,
        int maxReadyModules = DefaultMaxReadyModules,
        TimeSpan? readyTtl = null,
        Func<AppKey, AppManifestLimits?>? resolveHints = null,
        AppMemoryBudget? memoryBudget = null)
    {
        ArgumentNullException.ThrowIfNull(blobs);
        ArgumentNullException.ThrowIfNull(compile);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxReadyModules);

        _blobs = blobs;
        _compile = compile;
        _time = time;
        _memoryBudget = memoryBudget ?? AppMemoryBudget.Default;
        _resolveHints = resolveHints;
        _maxParallelCompiles = maxParallelCompiles > 0
            ? maxParallelCompiles
            : ComputeDefaultMaxParallelCompiles();
        _maxReadyModules = maxReadyModules;
        _readyTtl = readyTtl ?? DefaultReadyTtl;
        if (_readyTtl <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(readyTtl));
        }

        _reclaimer = _memoryBudget.RegisterReclaimer(ReclaimStaged);
        _aliveWorkers = _maxParallelCompiles;
        _workers = new Thread[_maxParallelCompiles];
        for (var i = 0; i < _maxParallelCompiles; i++)
        {
            var worker = new Thread(WorkerLoop)
            {
                IsBackground = true,
                Priority = ThreadPriority.BelowNormal,
                Name = $"terrascale-compile-{i}",
            };
            _workers[i] = worker;
            worker.Start();
        }
    }

    public int MaxParallelCompiles => _maxParallelCompiles;

    public long CompileCount => Interlocked.Read(ref _compileCount);

    public long DedupHitCount => Interlocked.Read(ref _dedupHitCount);

    public long StagedHitCount => Interlocked.Read(ref _stagedHitCount);

    public int WarmModuleCount => _warmModules.Count;

    public static int ComputeDefaultMaxParallelCompiles() => 1;

    public bool EnqueueBlob(AppKey key, string sha256)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (Volatile.Read(ref _disposed) != 0
            || _memoryBudget.IsUnderPressure()
            || !TryNormalizeDigest(sha256, out var normalized))
        {
            return false;
        }

        var limits = ResolveHintLimits(key);
        var stagedKey = new StagedKey(normalized, limits.MemoryMb, limits.TimeoutMs);
        lock (_stateGate)
        {
            if (_disposed != 0)
            {
                return false;
            }

            if (_inFlight.ContainsKey(normalized) || _staged.ContainsKey(stagedKey))
            {
                Interlocked.Increment(ref _dedupHitCount);
                return false;
            }
        }

        var source = BuildHintSource(key, normalized, limits);
        var token = _shutdown.Token;
        if (Interlocked.Increment(ref _blobReads) > _maxParallelCompiles)
        {
            Interlocked.Decrement(ref _blobReads);
            return false;
        }

        _ = Task.Run(() => RunBlobPrecompileAsync(key, normalized, source, token), CancellationToken.None);
        return true;
    }

    public bool EnqueueBlob(AppKey key, string sha256, byte[] verifiedBytes)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(verifiedBytes);
        if (Volatile.Read(ref _disposed) != 0
            || _memoryBudget.IsUnderPressure()
            || verifiedBytes.Length < 8
            || verifiedBytes.Length > AppPlatformLimits.MaxModuleBytes
            || !AppReleaseDigest.HasCoreWasmMagic(verifiedBytes)
            || !TryNormalizeDigest(sha256, out var normalized))
        {
            return false;
        }

        var limits = ResolveHintLimits(key);
        var source = BuildHintSource(key, normalized, limits);
        return StartOrJoinFlight(normalized, verifiedBytes, source, highPriority: false, out _);
    }

    public bool IsWarm(AppModuleSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!TryNormalizeDigest(source.ModuleSha256, out var normalized))
        {
            return false;
        }

        return _warmModules.Contains(CreateWarmKey(source, normalized));
    }

    public void MarkWarm(AppModuleSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!TryNormalizeDigest(source.ModuleSha256, out var normalized))
        {
            return;
        }

        _warmModules.Record(CreateWarmKey(source, normalized));
    }

    public async ValueTask<HostingResult> PrecompileAsync(AppModuleSource source, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        cancellationToken.ThrowIfCancellationRequested();

        if (Volatile.Read(ref _disposed) != 0)
        {
            return HostingError.Busy();
        }

        if (!TryNormalizeDigest(source.ModuleSha256, out var normalized))
        {
            return HostingError.Invalid("The application module digest is invalid.");
        }

        SweepExpiredStaged();
        var targetKey = new StagedKey(normalized, source.Manifest.Limits.MemoryMb, source.Manifest.Limits.TimeoutMs);
        if (HasStaged(targetKey))
        {
            return new HostingSuccess();
        }

        var existing = TryGetInFlight(normalized);
        if (existing is not null)
        {
            Interlocked.Increment(ref _dedupHitCount);
            var existingResult = await existing.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (existingResult is HostingError error)
            {
                return error;
            }

            if (HasStaged(targetKey))
            {
                return new HostingSuccess();
            }
        }

        var readOutcome = await ReadAndVerifyBlobAsync(source.Key, normalized, cancellationToken).ConfigureAwait(false);
        return readOutcome switch
        {
            byte[] verified => await CompileIntoStagingAsync(normalized, verified, source, highPriority: true, cancellationToken).ConfigureAwait(false),
            HostingError error => error,
        };
    }

    public async ValueTask<HostingResult> WarmIntoCacheAsync(
        AppModuleCache cache,
        AppModuleSource source,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(source);

        if (TryNormalizeDigest(source.ModuleSha256, out var normalized))
        {
            var existing = TryGetInFlight(normalized);
            if (existing is not null)
            {
                Interlocked.Increment(ref _dedupHitCount);
                var existingResult = await existing.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                if (existingResult is HostingError existingError)
                {
                    return existingError;
                }
            }
            else if (!IsWarm(source))
            {
                var precompiled = await PrecompileAsync(source, cancellationToken).ConfigureAwait(false);
                if (precompiled is HostingError error)
                {
                    return error;
                }
            }
        }

        var warmed = await cache.WarmAsync(source, cancellationToken).ConfigureAwait(false);
        if (warmed is HostingSuccess)
        {
            MarkWarm(source);
        }

        return warmed;
    }

    public AppModuleResult Compile(byte[] module, AppModuleSource source)
    {
        ArgumentNullException.ThrowIfNull(module);
        ArgumentNullException.ThrowIfNull(source);

        if (Volatile.Read(ref _disposed) != 0)
        {
            return HostingError.Busy();
        }

        if (!TryNormalizeDigest(source.ModuleSha256, out var normalized))
        {
            return HostingError.Invalid("The application module digest is invalid.");
        }

        SweepExpiredStaged();
        var targetKey = new StagedKey(normalized, source.Manifest.Limits.MemoryMb, source.Manifest.Limits.TimeoutMs);
        if (TryTakeStaged(targetKey, out var ready))
        {
            Interlocked.Increment(ref _stagedHitCount);
            MarkWarm(source);
            return ready;
        }

        var existing = TryGetInFlight(normalized);
        if (existing is not null)
        {
            Interlocked.Increment(ref _dedupHitCount);
            var existingOutcome = existing.Task.GetAwaiter().GetResult();
            if (existingOutcome is HostingError existingError)
            {
                return existingError;
            }

            if (TryTakeStaged(targetKey, out var awaited))
            {
                Interlocked.Increment(ref _stagedHitCount);
                MarkWarm(source);
                return awaited;
            }
        }

        var compiled = CompileDirectAsync(module, source, highPriority: true, _shutdown.Token).GetAwaiter().GetResult();
        if (compiled is IAppModule)
        {
            MarkWarm(source);
        }

        return compiled;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _reclaimer.Dispose();
        _shutdown.Cancel();
        InitiateWorkerShutdown();
        await _workersStopped.Task.ConfigureAwait(false);
        DisposeAllStaged();
        _workSignal.Dispose();
        _shutdown.Dispose();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _reclaimer.Dispose();
        _shutdown.Cancel();
        InitiateWorkerShutdown();
        foreach (var worker in _workers)
        {
            if (worker.ManagedThreadId != Environment.CurrentManagedThreadId)
            {
                worker.Join();
            }
        }

        DisposeAllStaged();
        _workSignal.Dispose();
        _shutdown.Dispose();
    }

    private static WarmModuleKey CreateWarmKey(AppModuleSource source, string normalized) =>
        new(
            source.Key,
            normalized,
            source.Manifest.Limits.MemoryMb,
            source.Manifest.Limits.TimeoutMs,
            source.Version,
            source.Manifest.EffectiveInstances,
            source.Manifest.Tenancy?.Required == true);
}
