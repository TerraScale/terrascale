using System.Buffers.Text;
using System.Security.Cryptography;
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
    private long _openedAt;
    private long _openedTime;
    private ITimer? _openTimer;
    private LiveWatermark? _sentWatermark;
    private int _disposed;

    internal LiveStreamSession(LiveRegistry registry, LiveOpenRequest request)
    {
        _registry = registry;
        _request = request;
        _config = registry.Config;
        _timeProvider = registry.TimeProvider;
        Id = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(16));
    }

    public string Id { get; }

    internal string? Owner => _request.Identity.Caller;

    internal IReadOnlyList<LiveSharedQuery> Shared => _shared;

    public void Signal() => _pending.Writer.TryWrite(true);

    public void RequestWatermark() => _database?.RequestWatermark(this);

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
        _openTimer?.Dispose();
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

    internal void Bind(RealtimeLease lease, LiveDatabase database, IReadOnlyList<LiveSharedQuery> shared, long openedAt, bool pinned)
    {
        var plan = _request.Plan.Queries;
        var slots = new Slot[plan.Count];
        for (var i = 0; i < plan.Count; i++)
        {
            slots[i] = new Slot(plan[i].Alias, plan[i].Spec, shared[i], plan[i].Resume);
        }

        _lease = lease;
        _openedAt = openedAt;
        _openedTime = _timeProvider.GetTimestamp();
        _openTimer = _timeProvider.CreateTimer(static state => ((LiveStreamSession)state!).Signal(), this, _config.MaxTickInterval, Timeout.InfiniteTimeSpan);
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

        public LiveQueryError? Cleared { get; set; }

        public LiveWatermark? Through { get; set; }

        public LiveWatermark? Advertised { get; set; }

        public int Rows { get; set; }

        public long Bytes { get; set; }
    }
}
