using System.Security.Cryptography;

namespace TerraScale.Hosting;

public sealed partial class AppPrecompiler
{
    private async Task RunBlobPrecompileAsync(AppKey key, string sha256, AppModuleSource source, CancellationToken token)
    {
        try
        {
            if (_memoryBudget.IsUnderPressure())
            {
                return;
            }

            var peek = await _blobs.OpenAsync(key, sha256, 0, 8, token).ConfigureAwait(false);
            if (peek is HostingError)
            {
                return;
            }

            var isWasm = false;
            if (peek is AppBlobContent headerContent)
            {
                await using (headerContent.ConfigureAwait(false))
                {
                    var header = new byte[8];
                    var read = await headerContent.Content.ReadAtLeastAsync(header, 8, throwOnEndOfStream: false, token).ConfigureAwait(false);
                    isWasm = read == 8 && AppReleaseDigest.HasCoreWasmMagic(header);
                }
            }

            if (!isWasm)
            {
                return;
            }

            var bytesOutcome = await ReadAndVerifyBlobAsync(key, sha256, token).ConfigureAwait(false);
            if (bytesOutcome is byte[] verified)
            {
                StartOrJoinFlight(sha256, verified, source, highPriority: false, out _);
            }
        }
        catch (Exception)
        {
        }
        finally
        {
            Interlocked.Decrement(ref _blobReads);
        }
    }

    private async ValueTask<HostingResult> CompileIntoStagingAsync(
        string sha256,
        byte[] verified,
        AppModuleSource source,
        bool highPriority,
        CancellationToken cancellationToken)
    {
        _ = StartOrJoinFlight(sha256, verified, source, highPriority, out var flight);
        return await flight.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private bool StartOrJoinFlight(
        string sha256,
        byte[] verified,
        AppModuleSource source,
        bool highPriority,
        out CompileFlight flight)
    {
        lock (_stateGate)
        {
            if (_disposed != 0)
            {
                flight = CompileFlight.Completed(HostingError.Busy());
                return false;
            }

            if (_inFlight.TryGetValue(sha256, out var existing))
            {
                Interlocked.Increment(ref _dedupHitCount);
                flight = existing;
                return false;
            }

            flight = new CompileFlight();
            _inFlight.Add(sha256, flight);
        }

        var job = new CompileJob(verified, source, sha256, highPriority, flight, DirectCompletion: null);
        if (!EnqueueJob(job, highPriority))
        {
            FinishFlight(sha256, flight, HostingError.Busy());
            return false;
        }

        return true;
    }

    private Task<AppModuleResult> CompileDirectAsync(
        byte[] module,
        AppModuleSource source,
        bool highPriority,
        CancellationToken token)
    {
        var completion = new TaskCompletionSource<AppModuleResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (token.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
        {
            completion.TrySetResult(HostingError.Busy());
            return completion.Task;
        }

        var job = new CompileJob(module, source, source.ModuleSha256, highPriority, Flight: null, DirectCompletion: completion);
        if (!EnqueueJob(job, highPriority))
        {
            completion.TrySetResult(HostingError.Busy());
        }

        return completion.Task;
    }

    private bool EnqueueJob(CompileJob job, bool highPriority)
    {
        lock (_queueGate)
        {
            if (_closing || _highQueue.Count + _normalQueue.Count >= _maxReadyModules
                || _queuedBytes + job.ModuleBytes.Length > Math.Max(AppPlatformLimits.MaxModuleBytes, _memoryBudget.CacheBudgetBytes / 2))
            {
                return false;
            }

            _queuedBytes += job.ModuleBytes.Length;
            if (highPriority)
            {
                _highQueue.Enqueue(job);
            }
            else
            {
                _normalQueue.Enqueue(job);
            }
        }

        _workSignal.Release();
        return true;
    }

    private void WorkerLoop()
    {
        NativeMemoryTuning.TryLowerCurrentThreadPriority(CompileWorkerNiceness);
        try
        {
            while (true)
            {
                _workSignal.Wait();
                CompileJob? job = null;
                lock (_queueGate)
                {
                    if (_highQueue.Count > 0)
                    {
                        job = _highQueue.Dequeue();
                    }
                    else if (_normalQueue.Count > 0)
                    {
                        job = _normalQueue.Dequeue();
                    }
                    else if (_closing)
                    {
                        return;
                    }

                    if (job is not null)
                    {
                        _queuedBytes -= job.ModuleBytes.Length;
                    }
                }

                if (job is not null)
                {
                    ExecuteJob(job);
                }
            }
        }
        finally
        {
            if (Interlocked.Decrement(ref _aliveWorkers) == 0)
            {
                _workersStopped.TrySetResult();
            }
        }
    }

    private void ExecuteJob(CompileJob job)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            CompleteJobError(job, HostingError.Busy());
            return;
        }

        AppMemoryBudget.MemoryLease? compileLease = null;
        try
        {
            if (job.DirectCompletion is null)
            {
                if (!job.HighPriority && _memoryBudget.IsUnderPressure())
                {
                    FinishFlight(job.Sha256, job.Flight!, HostingError.Busy());
                    return;
                }

                var scratch = _memoryBudget.EstimateCompileScratchBytes(job.ModuleBytes.Length);
                var wait = job.HighPriority ? PrecompileMemoryWait : TimeSpan.Zero;
                try
                {
                    var leaseTask = _memoryBudget.AcquireCompileAsync(scratch, wait, _shutdown.Token);
                    compileLease = leaseTask.IsCompletedSuccessfully
                        ? leaseTask.Result
                        : leaseTask.AsTask().GetAwaiter().GetResult();
                }
                catch (OperationCanceledException)
                {
                    FinishFlight(job.Sha256, job.Flight!, HostingError.Busy());
                    return;
                }

                if (compileLease is null)
                {
                    FinishFlight(job.Sha256, job.Flight!, HostingError.Busy());
                    return;
                }
            }

            Interlocked.Increment(ref _compileCount);
            var result = InvokeCompileSafe(job.ModuleBytes, job.Source);
            if (job.DirectCompletion is { } direct)
            {
                direct.TrySetResult(result);
                return;
            }

            switch (result)
            {
                case IAppModule module:
                    var stagedKey = new StagedKey(job.Sha256, job.Source.Manifest.Limits.MemoryMb, job.Source.Manifest.Limits.TimeoutMs);
                    StoreStaged(stagedKey, module, job.ModuleBytes.Length);
                    FinishFlight(job.Sha256, job.Flight!, new HostingSuccess());
                    break;
                case HostingError error:
                    FinishFlight(job.Sha256, job.Flight!, error);
                    break;
            }
        }
        finally
        {
            compileLease?.Dispose();
        }
    }

    private AppModuleResult InvokeCompileSafe(byte[] wasm, AppModuleSource source)
    {
        try
        {
            return _compile(wasm, source);
        }
        catch (Exception)
        {
            return HostingError.Invalid("The application module could not be compiled.");
        }
    }

    private void CompleteJobError(CompileJob job, HostingError error)
    {
        if (job.DirectCompletion is { } direct)
        {
            direct.TrySetResult(error);
            return;
        }

        if (job.Flight is not null)
        {
            FinishFlight(job.Sha256, job.Flight, error);
        }
    }

    private void FinishFlight(string sha256, CompileFlight flight, HostingResult result)
    {
        lock (_stateGate)
        {
            if (_inFlight.TryGetValue(sha256, out var current) && ReferenceEquals(current, flight))
            {
                _inFlight.Remove(sha256);
            }
        }

        flight.Complete(result);
    }

    private CompileFlight? TryGetInFlight(string sha256)
    {
        lock (_stateGate)
        {
            return _inFlight.TryGetValue(sha256, out var flight) ? flight : null;
        }
    }

    private bool HasStaged(StagedKey key)
    {
        lock (_stateGate)
        {
            return _staged.ContainsKey(key);
        }
    }

    private bool TryTakeStaged(StagedKey key, out IAppModule module)
    {
        StagedEntry? taken = null;
        lock (_stateGate)
        {
            if (_staged.TryGetValue(key, out var node))
            {
                _staged.Remove(key);
                _stagedLru.Remove(node);
                taken = node.Value;
            }
        }

        if (taken is not null)
        {
            if (taken.ChargeBytes > 0)
            {
                _memoryBudget.ReleaseCache(taken.ChargeBytes);
            }

            module = taken.Module;
            return true;
        }

        module = null!;
        return false;
    }

    private void StoreStaged(StagedKey key, IAppModule module, int rawWasmBytes)
    {
        var chargeBytes = AppMemoryBudget.EstimateCompiledModuleBytes(rawWasmBytes);
        if (!_memoryBudget.TryReserveSpeculative(chargeBytes))
        {
            DisposeModuleSafe(module);
            return;
        }

        List<StagedEntry>? toDispose = null;
        var disposeNew = false;
        var now = _time.GetUtcNow();

        lock (_stateGate)
        {
            if (_disposed != 0)
            {
                disposeNew = true;
            }
            else
            {
                if (_staged.TryGetValue(key, out var existing))
                {
                    _staged.Remove(key);
                    _stagedLru.Remove(existing);
                    toDispose ??= [];
                    toDispose.Add(existing.Value);
                }

                var node = _stagedLru.AddFirst(new StagedEntry(key, module, chargeBytes, now + _readyTtl));
                _staged.Add(key, node);

                while (_staged.Count > _maxReadyModules && _stagedLru.Last is { } oldest && !ReferenceEquals(oldest, node))
                {
                    _stagedLru.RemoveLast();
                    _staged.Remove(oldest.Value.Key);
                    toDispose ??= [];
                    toDispose.Add(oldest.Value);
                }
            }
        }

        if (disposeNew)
        {
            _memoryBudget.ReleaseCache(chargeBytes);
            DisposeModuleSafe(module);
        }

        ReleaseStagedEntries(toDispose);
    }

    private long ReclaimStaged(long neededBytes, bool aggressive)
    {
        List<StagedEntry>? evicted = null;
        long freed = 0;

        lock (_stateGate)
        {
            while (_stagedLru.Last is { } oldest)
            {
                _stagedLru.RemoveLast();
                _staged.Remove(oldest.Value.Key);
                evicted ??= [];
                evicted.Add(oldest.Value);
                freed += oldest.Value.ChargeBytes;
                if (!aggressive && neededBytes > 0 && freed >= neededBytes)
                {
                    break;
                }
            }
        }

        ReleaseStagedEntries(evicted);
        return freed;
    }

    private void SweepExpiredStaged()
    {
        List<StagedEntry>? expired = null;
        var now = _time.GetUtcNow();

        lock (_stateGate)
        {
            var node = _stagedLru.Last;
            while (node is not null)
            {
                var prev = node.Previous;
                if (node.Value.ExpiresAt <= now)
                {
                    _stagedLru.Remove(node);
                    _staged.Remove(node.Value.Key);
                    expired ??= [];
                    expired.Add(node.Value);
                }

                node = prev;
            }
        }

        ReleaseStagedEntries(expired);
    }

    private void DisposeAllStaged()
    {
        List<StagedEntry>? all = null;
        lock (_stateGate)
        {
            if (_stagedLru.Count > 0)
            {
                all = new List<StagedEntry>(_stagedLru.Count);
                foreach (var item in _stagedLru)
                {
                    all.Add(item);
                }

                _staged.Clear();
                _stagedLru.Clear();
            }
        }

        ReleaseStagedEntries(all);
    }

    private void ReleaseStagedEntries(List<StagedEntry>? entries)
    {
        if (entries is null)
        {
            return;
        }

        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            if (entry.ChargeBytes > 0)
            {
                _memoryBudget.ReleaseCache(entry.ChargeBytes);
            }

            DisposeModuleSafe(entry.Module);
        }
    }

    private void InitiateWorkerShutdown()
    {
        List<CompileJob>? cancelled = null;
        lock (_queueGate)
        {
            if (_closing)
            {
                return;
            }

            _closing = true;
            while (_highQueue.Count > 0)
            {
                cancelled ??= [];
                cancelled.Add(_highQueue.Dequeue());
            }

            while (_normalQueue.Count > 0)
            {
                cancelled ??= [];
                cancelled.Add(_normalQueue.Dequeue());
            }
        }

        _workSignal.Release(_workers.Length);

        if (cancelled is not null)
        {
            for (var i = 0; i < cancelled.Count; i++)
            {
                CompleteJobError(cancelled[i], HostingError.Busy());
            }
        }
    }

    private AppManifestLimits ResolveHintLimits(AppKey key)
    {
        if (_resolveHints is null)
        {
            return DefaultPrecompileLimits;
        }

        try
        {
            return _resolveHints(key) ?? DefaultPrecompileLimits;
        }
        catch (Exception)
        {
            return DefaultPrecompileLimits;
        }
    }

    private static AppModuleSource BuildHintSource(AppKey key, string sha256, AppManifestLimits limits)
    {
        var manifest = new AppManifest(
            Abi: 2,
            Name: key.Name,
            Wire: AbiFormat.Json,
            Instances: AppInstances.Fresh,
            Limits: limits,
            Databases: new Dictionary<string, AppDatabaseBinding>(StringComparer.Ordinal),
            Buckets: new Dictionary<string, AppBucketBinding>(StringComparer.Ordinal),
            Routes: [],
            Assets: null,
            Uploads: [],
            FetchAllow: [],
            SocketOrigins: [],
            Crons: [],
            Queues: []);
        return new AppModuleSource(key, sha256, sha256, manifest);
    }

    private async ValueTask<BlobBytesResult> ReadAndVerifyBlobAsync(AppKey key, string sha256, CancellationToken cancellationToken)
    {
        var opened = await _blobs.OpenAsync(key, sha256, 0, null, cancellationToken).ConfigureAwait(false);
        return opened switch
        {
            AppBlobContent ready => await ReadContentAsync(ready, sha256, cancellationToken).ConfigureAwait(false),
            HostingError error => error,
        };
    }

    private static async ValueTask<BlobBytesResult> ReadContentAsync(
        AppBlobContent content,
        string sha256,
        CancellationToken cancellationToken)
    {
        await using (content.ConfigureAwait(false))
        {
            if (content.Bytes is < 8 or > AppPlatformLimits.MaxModuleBytes)
            {
                return HostingError.Invalid("The application module size is invalid.");
            }

            var bytes = new byte[(int)content.Bytes];
            var read = await content.Content.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false);
            if (read != bytes.Length || await content.Content.ReadAsync(new byte[1], cancellationToken).ConfigureAwait(false) != 0)
            {
                return HostingError.Invalid("The application module size is invalid.");
            }

            if (!AppReleaseDigest.HasCoreWasmMagic(bytes))
            {
                return HostingError.Invalid("The application module must be a core WebAssembly 1.0 binary.");
            }

            var actual = Convert.ToHexStringLower(SHA256.HashData(bytes));
            if (!string.Equals(actual, sha256, StringComparison.Ordinal))
            {
                return HostingError.Invalid("The application module digest does not match.");
            }

            return bytes;
        }
    }

    private static void DisposeModuleSafe(IAppModule module)
    {
        try
        {
            module.Dispose();
        }
        catch (Exception)
        {
        }
    }

    private static bool TryNormalizeDigest(string sha256, out string normalized)
    {
        if (sha256 is not { Length: 64 })
        {
            normalized = "";
            return false;
        }

        Span<char> chars = stackalloc char[64];
        for (var i = 0; i < 64; i++)
        {
            var c = sha256[i];
            if (c is >= '0' and <= '9' or >= 'a' and <= 'f')
            {
                chars[i] = c;
            }
            else if (c is >= 'A' and <= 'F')
            {
                chars[i] = (char)(c + ('a' - 'A'));
            }
            else
            {
                normalized = "";
                return false;
            }
        }

        normalized = new string(chars);
        return true;
    }

    private readonly union BlobBytesResult(byte[], HostingError);

    private readonly record struct StagedKey(string Sha256, int MemoryMb, int TimeoutMs);

    private readonly record struct WarmModuleKey(
        AppKey Key,
        string Sha256,
        int MemoryMb,
        int TimeoutMs,
        string Version,
        AppInstanceConfig Instances,
        bool TenancyRequired);

    private sealed record StagedEntry(StagedKey Key, IAppModule Module, long ChargeBytes, DateTimeOffset ExpiresAt);

    private sealed class CompileFlight
    {
        private readonly TaskCompletionSource<HostingResult> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<HostingResult> Task => _completion.Task;

        public void Complete(HostingResult result) => _completion.TrySetResult(result);

        public static CompileFlight Completed(HostingResult result)
        {
            var flight = new CompileFlight();
            flight.Complete(result);
            return flight;
        }
    }

    private sealed record CompileJob(
        byte[] ModuleBytes,
        AppModuleSource Source,
        string Sha256,
        bool HighPriority,
        CompileFlight? Flight,
        TaskCompletionSource<AppModuleResult>? DirectCompletion);
}
