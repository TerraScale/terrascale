using System.Threading.Channels;
using TerraScale.Endpoints;
using TerraScale.Endpoints.Datastar;
using TerraScale.Engine.Live;
using TerraScale.Server.Features.Realtime;

namespace TerraScale.Server.Features.Live;

public sealed record LiveStreamOptions(
    LiveDatastarFormatter? Datastar,
    LiveUsageCounter Usage,
    string RevokeReason,
    Func<CancellationToken, ValueTask<bool>> Reauthorize,
    Func<CancellationToken, ValueTask<bool>> QuotaExceeded);

public sealed partial class LiveStreamSession : IDisposable
{
    private static readonly TimeSpan TerminalFlushTimeout = TimeSpan.FromSeconds(2);

    private readonly LiveRegistry _registry;
    private readonly LiveOpenRequest _request;
    private readonly LiveConfig _config;
    private readonly TimeProvider _timeProvider;
    private readonly Lock _lock = new();
    private readonly Channel<bool> _pending = OneSlot();
    private readonly Channel<bool> _reauthorize = OneSlot();
    private RealtimeTermination? _termination;
    private RealtimeLease? _lease;
    private LiveDatabase? _database;
    private IReadOnlyList<LiveSharedQuery> _shared = [];
    private Slot[] _slots = [];
    private bool _pinned;
    private bool _initialSent;
    private LiveWatermark? _sentWatermark;
    private long _lastWatermarkFrame;
    private ITimer? _watermarkTimer;
    private int _disposed;

    internal LiveStreamSession(LiveRegistry registry, LiveOpenRequest request)
    {
        _registry = registry;
        _request = request;
        _config = registry.Config;
        _timeProvider = registry.TimeProvider;
    }

    public void Signal() => _pending.Writer.TryWrite(true);

    public void RequestReauthorization() => _reauthorize.Writer.TryWrite(true);

    public void Terminate(string eventType, string reason)
    {
        lock (_lock)
        {
            _termination ??= new RealtimeTermination(eventType, reason);
        }

        Signal();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _pending.Writer.TryComplete();
        _reauthorize.Writer.TryComplete();
        lock (_lock)
        {
            _watermarkTimer?.Dispose();
            _watermarkTimer = null;
        }

        if (_database is { } database)
        {
            _registry.Detach(this, database, _shared);
        }

        _lease?.Dispose();
        if (_pinned)
        {
            _registry.Unpin(_request.ProjectId, _request.DatabaseKey);
        }
    }

    public async Task RunAsync(SseClient sse, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sse);
        using var background = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var heartbeat = HeartbeatAsync(sse, background.Token);
        var maintenance = MaintainAsync(background.Token);
        try
        {
            await LoopAsync(sse, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (IOException)
        {
        }
        finally
        {
            await background.CancelAsync();
            await IgnoreAsync(heartbeat);
            await IgnoreAsync(maintenance);
            _request.Options.Usage.Flush();
            Dispose();
        }
    }

    private static async Task IgnoreAsync(Task task)
    {
        try
        {
            await task;
        }
        catch (Exception)
        {
        }
    }

    internal void Bind(RealtimeLease lease, LiveDatabase database, IReadOnlyList<LiveSharedQuery> shared, bool pinned)
    {
        var plan = _request.Plan.Queries;
        var slots = new Slot[plan.Count];
        for (var i = 0; i < plan.Count; i++)
        {
            slots[i] = new Slot(plan[i].Alias, plan[i].Spec, shared[i], plan[i].Resume);
        }

        _lease = lease;
        _database = database;
        _shared = shared;
        _slots = slots;
        _pinned = pinned;
    }

    private static Channel<bool> OneSlot() => Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
    {
        FullMode = BoundedChannelFullMode.DropWrite,
        SingleReader = true,
        SingleWriter = false,
        AllowSynchronousContinuations = false,
    });

    private RealtimeTermination? Termination
    {
        get
        {
            lock (_lock)
            {
                return _termination;
            }
        }
    }

    private async Task LoopAsync(SseClient sse, CancellationToken cancellationToken)
    {
        var reader = _pending.Reader;
        var datastar = _request.Options.Datastar;
        while (true)
        {
            if (Termination is { } termination)
            {
                await SendTerminalAsync(sse, termination, cancellationToken);
                return;
            }

            if (!await PublishAsync(sse, datastar, cancellationToken) || sse.IsClosed)
            {
                return;
            }

            if (!await reader.WaitToReadAsync(cancellationToken))
            {
                return;
            }

            while (reader.TryRead(out _))
            {
            }
        }
    }

    private async ValueTask<bool> PublishAsync(SseClient sse, LiveDatastarFormatter? datastar, CancellationToken cancellationToken)
    {
        if (_database is not { } database)
        {
            return true;
        }

        var view = database.Read(_shared);
        var initial = !_initialSent;
        var updates = Compute(view, initial);
        if (updates is null)
        {
            return true;
        }

        _initialSent = true;
        var watermark = view.Watermark ?? _registry.EmptyWatermark;
        var eventId = LiveWire.EventId(watermark);
        return datastar is null
            ? await PublishJsonAsync(sse, watermark, eventId, updates, initial, cancellationToken)
            : await PublishDatastarAsync(sse, datastar, eventId, updates, cancellationToken);
    }

    private async ValueTask<bool> PublishJsonAsync(
        SseClient sse,
        LiveWatermark watermark,
        string eventId,
        List<LiveQueryUpdate> updates,
        bool initial,
        CancellationToken cancellationToken)
    {
        var frame = new List<LiveFrameQuery>(updates.Count);
        foreach (var update in updates)
        {
            if (update.Delta is { } delta)
            {
                frame.Add(new LiveFrameQuery(update.Alias, delta));
            }
        }

        var changed = initial || frame.Count > 0;
        if (changed || (!LiveWire.SameWatermark(_sentWatermark, watermark) && WatermarkFrameDue()))
        {
            if (!await SendAsync(sse, LiveEvents.Live, LiveWire.LiveFrame(watermark, frame), eventId, countFrame: changed, cancellationToken))
            {
                return false;
            }

            _sentWatermark = watermark;
            if (!changed)
            {
                _lastWatermarkFrame = _timeProvider.GetTimestamp();
            }
        }

        foreach (var update in updates)
        {
            if (update.Error is { } error && !await SendAsync(sse, LiveEvents.Error, LiveWire.Error(update.Alias, error), null, countFrame: true, cancellationToken))
            {
                return false;
            }
        }

        return true;
    }

    private bool WatermarkFrameDue()
    {
        if (_lastWatermarkFrame == 0)
        {
            return true;
        }

        var wait = _config.MaxTickInterval - _timeProvider.GetElapsedTime(_lastWatermarkFrame);
        if (wait <= TimeSpan.Zero)
        {
            return true;
        }

        lock (_lock)
        {
            if (Volatile.Read(ref _disposed) == 0)
            {
                _watermarkTimer ??= _timeProvider.CreateTimer(static state => ((LiveStreamSession)state!).Signal(), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                _watermarkTimer.Change(wait, Timeout.InfiniteTimeSpan);
            }
        }

        return false;
    }

    private async ValueTask<bool> PublishDatastarAsync(SseClient sse, LiveDatastarFormatter datastar, string eventId, List<LiveQueryUpdate> updates, CancellationToken cancellationToken)
    {
        if (datastar.Build(updates) is not { } signals)
        {
            return true;
        }

        var lines = signals.ReplaceLineEndings("\n").Split('\n');
        var payload = new string[lines.Length];
        for (var i = 0; i < lines.Length; i++)
        {
            payload[i] = "signals " + lines[i];
        }

        using var deadline = new CancellationTokenSource(_config.SlowClientFlushTimeout, _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        try
        {
            await sse.SendEventAsync(DatastarWriter.PatchSignalsEvent, payload, eventId, cancellationToken: linked.Token);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return false;
        }

        _request.Options.Usage.AddFrame(LiveWire.FrameBytes(DatastarWriter.PatchSignalsEvent, eventId, "signals " + signals));
        return !sse.IsClosed;
    }

    private async ValueTask<bool> SendAsync(SseClient sse, string eventType, string data, string? eventId, bool countFrame, CancellationToken cancellationToken)
    {
        using var deadline = new CancellationTokenSource(_config.SlowClientFlushTimeout, _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        try
        {
            await sse.SendEventAsync(eventType, [data], eventId, cancellationToken: linked.Token);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return false;
        }

        var bytes = LiveWire.FrameBytes(eventType, eventId, data);
        if (countFrame)
        {
            _request.Options.Usage.AddFrame(bytes);
        }
        else
        {
            _request.Options.Usage.AddBytes(bytes);
        }

        return !sse.IsClosed;
    }

    private async ValueTask SendTerminalAsync(SseClient sse, RealtimeTermination termination, CancellationToken cancellationToken)
    {
        var data = LiveWire.Termination(termination.Reason);
        TimeSpan? retry = string.Equals(termination.EventType, LiveEvents.Shutdown, StringComparison.Ordinal) ? _config.ShutdownRetry : null;
        using var deadline = new CancellationTokenSource(TerminalFlushTimeout, _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        try
        {
            await sse.SendEventAsync(termination.EventType, [data], retry: retry, cancellationToken: linked.Token);
            _request.Options.Usage.AddFrame(LiveWire.FrameBytes(termination.EventType, null, data));
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
        }
    }

    private sealed class Slot(string alias, LiveQuerySpec spec, LiveSharedQuery shared, LiveResumeState? resume)
    {
        public string Alias { get; } = alias;

        public LiveQuerySpec Spec { get; } = spec;

        public LiveSharedQuery Shared { get; } = shared;

        public LiveResumeState? Resume { get; set; } = resume;

        public LiveQueryState? Sent { get; set; }

        public LiveQuerySnapshot? Snapshot { get; set; }

        public LiveQueryError? Error { get; set; }

        public int Rows { get; set; }

        public long Bytes { get; set; }
    }
}
