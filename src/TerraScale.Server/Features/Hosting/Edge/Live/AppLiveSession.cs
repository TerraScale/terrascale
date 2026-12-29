using System.Text.Json;
using TerraScale.Hosting;
using TerraScale.Server.Features.Hosting.Observe.Errors;
using TerraScale.Server.Features.Hosting.Rooms;
using TerraScale.Server.Features.Realtime;

namespace TerraScale.Server.Features.Hosting.Edge.Live;

internal readonly record struct AppLiveAttached;
internal readonly union AppLiveAttachOutcome(AppLiveAttached, RealtimeCapacityExceeded, AppLiveInvalid);

internal sealed class AppLiveRunner : IAppLiveWatchReceiver, IAppRoomListener, IDisposable
{
    private readonly AppKey _key;
    private readonly string _renderExport;
    private readonly AppCaller? _renderUser;
    private readonly AppTenant? _tenant;
    private string? _guestRoom;
    private readonly string _path;
    private readonly string _query;
    private readonly string _initialVersion;
    private readonly int _parallelRenderLimit;
    private readonly IAppEdgeInvoker _invoker;
    private readonly AppLiveWatchHub _watchHub;
    private readonly AppRooms _rooms;
    private readonly AppLiveRenderLimiter _limiter;
    private readonly AppLiveOptions _options;
    private readonly AppLiveWakeQueue _wakeQueue;
    private readonly Action<AppLiveFrame> _deliver;
    private readonly Action<string, string> _terminate;
    private readonly CancellationTokenSource _cts;
    private readonly Lock _stateLock = new();
    private readonly List<IDisposable> _subscriptions = [];
    private readonly HashSet<(string EngineKey, string Collection, string Binding)> _attachedWatches = [];
    private readonly byte[] _initialFullWire;
    private readonly byte[] _initialSignalsWire;
    private readonly byte[] _initialHtmlWire;
    private JsonElement _state;
    private int _consecutiveFailures;
    private int _disposed;

    internal ErrorSink? Errors { get; set; }

    public AppLiveRunner(
        AppKey key,
        string renderExport,
        AppCaller? renderUser,
        AppTenant? tenant,
        string path,
        string query,
        string initialVersion,
        int manifestConcurrency,
        JsonElement initialState,
        byte[] initialFullWire,
        byte[] initialSignalsWire,
        byte[] initialHtmlWire,
        IAppEdgeInvoker invoker,
        AppLiveWatchHub watchHub,
        AppRooms rooms,
        AppLiveRenderLimiter limiter,
        AppLiveOptions options,
        Action<AppLiveFrame> deliver,
        Action<string, string> terminate,
        CancellationToken parentToken)
    {
        _key = key;
        _renderExport = renderExport;
        _renderUser = renderUser;
        _tenant = tenant;
        _path = path;
        _query = query;
        _initialVersion = initialVersion;
        _parallelRenderLimit = Math.Clamp(manifestConcurrency, 1, Math.Max(1, options.MaxParallelRendersPerApp));
        _state = initialState;
        _initialFullWire = initialFullWire;
        _initialSignalsWire = initialSignalsWire;
        _initialHtmlWire = initialHtmlWire;
        _invoker = invoker;
        _watchHub = watchHub;
        _rooms = rooms;
        _limiter = limiter;
        _options = options;
        _wakeQueue = new AppLiveWakeQueue(options.MaxMergedChanges);
        _deliver = deliver;
        _terminate = terminate;
        _cts = CancellationTokenSource.CreateLinkedTokenSource(parentToken);
    }

    public AppLiveAttachOutcome Attach(IReadOnlyList<AppLiveWatchTarget> targets, string? room, string? guestRoom)
    {
        _guestRoom ??= guestRoom;
        var added = new List<IDisposable>(targets.Count + (room is null ? 0 : 1));
        var addedKeys = new List<(string EngineKey, string Collection, string Binding)>(targets.Count);
        try
        {
            for (var i = 0; i < targets.Count; i++)
            {
                var target = targets[i];
                var watchKey = (target.Target.EngineKey, target.Collection, target.BindingName);
                lock (_stateLock)
                {
                    if (_attachedWatches.Contains(watchKey))
                    {
                        continue;
                    }
                }

                switch (_watchHub.Attach(target, this))
                {
                    case IDisposable sub:
                        added.Add(sub);
                        addedKeys.Add(watchKey);
                        break;
                    case RealtimeCapacityExceeded capacity:
                        DisposeList(added);
                        return capacity;
                }
            }

            if (room is { Length: > 0 })
            {
                switch (_rooms.TryJoin(_key, room, this))
                {
                    case RoomJoined joined:
                        added.Add(joined.Subscription);
                        break;
                    case RoomJoinRejected rejected:
                        DisposeList(added);
                        return rejected.Reason is RoomRejectReason.RoomLimitReached or RoomRejectReason.ListenerLimitReached
                            ? new RealtimeCapacityExceeded(_rooms.Options.MaxListenersPerRoom, RealtimeAdmission.CapacityRetryAfter) { Scope = "room" }
                            : new AppLiveInvalid(rejected.Message);
                }
            }

            lock (_stateLock)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    DisposeList(added);
                    return new AppLiveAttached();
                }

                for (var i = 0; i < added.Count; i++)
                {
                    _subscriptions.Add(added[i]);
                }

                for (var i = 0; i < addedKeys.Count; i++)
                {
                    _attachedWatches.Add(addedKeys[i]);
                }
            }

            return new AppLiveAttached();
        }
        catch
        {
            DisposeList(added);
            throw;
        }
    }

    public void TriggerCatchup(IReadOnlyList<AppLiveChangeItem>? recentChanges, bool opaque)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        AppLiveWakeBatch? batch;
        if (opaque || recentChanges is null || recentChanges.Count == 0)
        {
            batch = _wakeQueue.EnqueueOpaqueChange(isCatchup: true);
        }
        else
        {
            batch = _wakeQueue.EnqueueChanges(recentChanges, isCatchup: true);
        }

        if (batch is not null)
        {
            StartDrain(batch);
        }
    }

    public void OnWatchChange(string bindingName, string collection, string docId, string op)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (_wakeQueue.EnqueueChange(new AppLiveChangeItem(bindingName, collection, docId, op)) is { } batch)
        {
            StartDrain(batch);
        }
    }

    public void OnWatchOpaque(string bindingName, string collection)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (_wakeQueue.EnqueueOpaqueChange(isCatchup: false) is { } batch)
        {
            StartDrain(batch);
        }
    }

    public void Receive(AppRoomMessage message)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (_wakeQueue.EnqueueMessage(message) is { } batch)
        {
            StartDrain(batch);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _wakeQueue.Close();
        IDisposable[] subs;
        lock (_stateLock)
        {
            subs = [.. _subscriptions];
            _subscriptions.Clear();
            _attachedWatches.Clear();
        }

        for (var i = 0; i < subs.Length; i++)
        {
            subs[i].Dispose();
        }

        try
        {
            _cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        _cts.Dispose();
    }

    private void StartDrain(AppLiveWakeBatch firstBatch) =>
        _ = Task.Run(() => RunDrainLoopAsync(firstBatch));

    private async Task RunDrainLoopAsync(AppLiveWakeBatch firstBatch)
    {
        var batch = firstBatch;
        var ct = _cts.Token;
        try
        {
            while (batch is not null && !ct.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
            {
                var entered = await _limiter.EnterAsync(_key, _parallelRenderLimit, ct).ConfigureAwait(false);
                if (!entered)
                {
                    _wakeQueue.Close();
                    return;
                }

                var shouldStop = false;
                try
                {
                    shouldStop = await ExecuteRenderAsync(batch, ct).ConfigureAwait(false);
                }
                finally
                {
                    _limiter.Exit(_key);
                }

                if (shouldStop || ct.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
                {
                    _wakeQueue.Close();
                    return;
                }

                batch = _wakeQueue.CompleteAndTakeNext();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _wakeQueue.Close();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            CaptureError("live_render_failed", "The live update stopped unexpectedly.");
            EmitFailure("render_failed", "The application failed to render an update.", retryable: true);
            _wakeQueue.Close();
        }
    }

    private async ValueTask<bool> ExecuteRenderAsync(AppLiveWakeBatch batch, CancellationToken ct)
    {
        JsonElement currentState;
        lock (_stateLock)
        {
            currentState = _state;
        }

        var version = _watchHub.GetCurrentVersion(_key, _initialVersion);
        var meta = AppLiveWire.BuildRenderInput(
            batch.EventKind,
            batch.Changes,
            batch.Message,
            currentState,
            _renderUser,
            _tenant,
            _path,
            _query,
            version,
            _guestRoom);

        var callResult = await _invoker.InvokeCurrentAsync(
            _key,
            AppTrigger.Live,
            _renderUser,
            _tenant,
            new AppCall(_renderExport, meta),
            ct).ConfigureAwait(false);

        return callResult switch
        {
            HostingError error => HandleHostingError(error),
            AppCallOutput output => HandleRenderOutput(batch, output),
        };
    }

    private bool HandleRenderOutput(AppLiveWakeBatch batch, AppCallOutput output) =>
        AppLiveDirectiveParser.ParseRenderOutput(output.Meta) switch
        {
            AppLiveInvalid invalid => HandleInvalidOutput(invalid),
            AppLiveRenderOutput rendered => ApplyRenderOutput(batch, rendered),
        };

    private bool ApplyRenderOutput(AppLiveWakeBatch batch, AppLiveRenderOutput rendered)
    {
        _consecutiveFailures = 0;
        if (rendered.HasState)
        {
            lock (_stateLock)
            {
                _state = rendered.State;
            }
        }

        if (batch.IsCatchup && !rendered.ShouldClose && MatchesInitialPaint(rendered.WireBytes))
        {
            return false;
        }

        if (rendered.HasEvents || rendered.ShouldClose)
        {
            _deliver(new AppLiveFrame(rendered.WireBytes, rendered.ShouldClose));
        }

        return rendered.ShouldClose;
    }

    private bool HandleHostingError(HostingError error)
    {
        if (string.Equals(error.Code, "app_not_found", StringComparison.Ordinal))
        {
            _terminate(RealtimeEventTypes.Closed, "app_deleted");
            return true;
        }

        if (string.Equals(error.Code, "app_busy", StringComparison.Ordinal))
        {
            var busyBytes = AppLiveWire.EncodeErrorEvent("app_busy", "The application is temporarily busy.", retryable: true);
            _deliver(new AppLiveFrame(busyBytes, CloseAfter: false, IsError: true));
            return false;
        }

        var code = error.Code switch
        {
            "app_timeout" => "render_timeout",
            "app_memory_limit" => "render_memory_limit",
            "app_missing_export" => "render_missing_export",
            _ => "render_failed",
        };
        return EmitFailure(code, "The application failed to render an update.", retryable: true);
    }

    private bool HandleInvalidOutput(AppLiveInvalid invalid)
    {
        CaptureError("live_render_invalid", invalid.Reason);
        return EmitFailure("render_invalid", "The application returned an invalid live update.", retryable: false);
    }

    private void CaptureError(string code, string message) => Errors?.Capture(new ErrorCapture(
        _key,
        _watchHub.GetCurrentVersion(_key, _initialVersion),
        AppTrigger.Live,
        code,
        message,
        Method: "LIVE",
        RoutePath: _path,
        Status: StatusCodes.Status502BadGateway,
        ErrorCode: code,
        TenantId: _tenant?.Id,
        UserId: _renderUser?.Id));

    private bool EmitFailure(string code, string message, bool retryable)
    {
        var failures = ++_consecutiveFailures;
        var closeAfter = failures >= _options.MaxConsecutiveRenderFailures;
        var bytes = AppLiveWire.EncodeErrorEvent(code, message, retryable && !closeAfter);
        _deliver(new AppLiveFrame(bytes, closeAfter, IsError: true));
        return closeAfter;
    }

    private bool MatchesInitialPaint(byte[] wireBytes)
    {
        if (wireBytes.Length == 0)
        {
            return true;
        }

        if (_initialFullWire.Length > 0 && wireBytes.AsSpan().SequenceEqual(_initialFullWire))
        {
            return true;
        }

        if (_initialHtmlWire.Length > 0 && wireBytes.AsSpan().SequenceEqual(_initialHtmlWire))
        {
            return true;
        }

        return _initialSignalsWire.Length > 0 && wireBytes.AsSpan().SequenceEqual(_initialSignalsWire);
    }

    private static void DisposeList(List<IDisposable> items)
    {
        for (var i = 0; i < items.Count; i++)
        {
            items[i].Dispose();
        }
    }
}

internal sealed class AppLiveSharedGroup : IDisposable
{
    private readonly Lock _lock = new();
    private AppLiveClientSink[] _subscribers = [];
    private AppLiveFrame? _latestFrame;
    private int _disposed;

    public AppLiveSharedGroup(
        AppLiveShareKey shareKey,
        AppKey appKey,
        string renderExport,
        AppTenant? tenant,
        string path,
        string query,
        string initialVersion,
        int manifestConcurrency,
        JsonElement initialState,
        byte[] initialFullWire,
        byte[] initialSignalsWire,
        byte[] initialHtmlWire,
        IAppEdgeInvoker invoker,
        AppLiveWatchHub watchHub,
        AppRooms rooms,
        AppLiveRenderLimiter limiter,
        AppLiveOptions options,
        CancellationToken stoppingToken)
    {
        ShareKey = shareKey;
        AppKey = appKey;
        Runner = new AppLiveRunner(
            appKey,
            renderExport,
            renderUser: null,
            tenant,
            path,
            query,
            initialVersion,
            manifestConcurrency,
            initialState,
            initialFullWire,
            initialSignalsWire,
            initialHtmlWire,
            invoker,
            watchHub,
            rooms,
            limiter,
            options,
            Broadcast,
            TerminateAll,
            stoppingToken);
    }

    public AppLiveShareKey ShareKey { get; }
    public AppKey AppKey { get; }
    public AppLiveRunner Runner { get; }

    public bool TryAddSubscriber(AppLiveClientSink sink, out AppLiveFrame? latestFrame)
    {
        lock (_lock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                latestFrame = null;
                return false;
            }

            _subscribers = [.. _subscribers, sink];
            latestFrame = _latestFrame;
            return true;
        }
    }

    public int RemoveSubscriber(AppLiveClientSink sink)
    {
        lock (_lock)
        {
            var index = Array.IndexOf(_subscribers, sink);
            if (index < 0)
            {
                return _subscribers.Length;
            }

            var next = new AppLiveClientSink[_subscribers.Length - 1];
            Array.Copy(_subscribers, 0, next, 0, index);
            Array.Copy(_subscribers, index + 1, next, index, _subscribers.Length - index - 1);
            _subscribers = next;
            return next.Length;
        }
    }

    public void Broadcast(AppLiveFrame frame)
    {
        AppLiveClientSink[] snapshot;
        lock (_lock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            if (!frame.IsError && !frame.CloseAfter && !frame.Bytes.IsEmpty)
            {
                _latestFrame = frame;
            }

            snapshot = _subscribers;
        }

        for (var i = 0; i < snapshot.Length; i++)
        {
            snapshot[i].TryEnqueue(frame);
        }
    }

    public void TerminateAll(string eventType, string reason)
    {
        AppLiveClientSink[] snapshot;
        lock (_lock)
        {
            snapshot = _subscribers;
        }

        for (var i = 0; i < snapshot.Length; i++)
        {
            snapshot[i].Terminate(eventType, reason);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Runner.Dispose();
    }
}
