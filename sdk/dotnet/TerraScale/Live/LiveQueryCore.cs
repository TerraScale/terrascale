using System.Text.Json;
using System.Text.Json.Nodes;

namespace TerraScale;

internal sealed class LiveTouch(bool existed, string? hashBefore, LiveSlot? slot = null)
{
    public bool Existed { get; } = existed;

    public string? HashBefore { get; } = hashBefore;

    public LiveSlot? Slot { get; set; } = slot;

    public bool Repositioned { get; set; }
}

internal sealed class LiveJournal(LiveStore store)
{
    private const int MaxTouched = 64;

    private readonly Dictionary<string, LiveTouch> _touched = new(StringComparer.Ordinal);

    public long Epoch { get; private set; } = 1;

    public bool Full { get; private set; } = true;

    public IReadOnlyList<LiveSlot> Order => store.Order;

    public IReadOnlyDictionary<string, LiveTouch> Touched => _touched;

    public bool Contains(string id) => store.Contains(id);

    public List<LiveRow<StoredDocument>> Rows() => store.Rows();

    public void Restart()
    {
        _touched.Clear();
        Full = false;
        Epoch++;
    }

    public void Overflow()
    {
        Full = true;
        _touched.Clear();
    }

    public LiveTouch? Touch(string id, LiveSlot? before)
    {
        if (Full)
        {
            return null;
        }
        if (_touched.TryGetValue(id, out var touch))
        {
            if (before is not null)
            {
                touch.Slot ??= before;
            }
            return touch;
        }
        if (_touched.Count >= MaxTouched)
        {
            Overflow();
            return null;
        }
        touch = new LiveTouch(before is not null, before?.Hash, before);
        _touched[id] = touch;
        return touch;
    }
}

internal sealed record LiveRowsFull(IReadOnlyList<LiveRow<StoredDocument>> Rows);

internal sealed record LiveRowsIncremental(LiveJournal Journal);

internal readonly union LiveRowsSource(LiveRowsFull, LiveRowsIncremental);

internal sealed record LiveRowsSnapshot(
    LiveRowsSource Source,
    IReadOnlyDictionary<string, IReadOnlyList<LiveFieldPatch>> Patches,
    bool HasData,
    long? Total,
    LiveStatus Status,
    LiveWatermark? Watermark,
    LiveError? Error);

internal sealed record LiveAggregateSnapshot(
    IReadOnlyList<IReadOnlyDictionary<string, JsonElement>> Rows,
    bool HasData,
    LiveStatus Status,
    LiveWatermark? Watermark,
    LiveError? Error);

internal readonly record struct LiveQueryHealth(bool HoldsSettle, LiveWatermark? Position);

internal interface ILiveView
{
    bool HasFeedSubscribers { get; }

    void NotifyChanged();

    void Complete();

    void Fault(LiveError error);
}

internal interface ILiveRowsView : ILiveView
{
    void Publish(LiveRowsSnapshot snapshot);
}

internal interface ILiveAggregateView : ILiveView
{
    void Publish(LiveAggregateSnapshot snapshot);
}

internal abstract class LiveQueryCore
{
    private readonly ILiveView _view;
    private bool _dirty;
    private bool _excluded;
    private bool _closed;
    private bool _faulted;
    private bool _appliedSincePublish;
    private bool _queryError;
    private int _faults;

    protected LiveQueryCore(LiveClient session, string name, string collection, JsonObject spec, ILiveView view)
    {
        Session = session;
        Name = name;
        Collection = collection;
        Spec = spec;
        _view = view;
    }

    public LiveClient Session { get; }

    public string Name { get; }

    public string Collection { get; }

    public JsonObject Spec { get; }

    public bool HasFeedSubscribers => _view.HasFeedSubscribers;

    protected Lock Gate { get; } = new();

    protected LiveStatus Status { get; private set; } = LiveStatus.Connecting;

    protected LiveError? Error { get; private set; }

    protected LiveWatermark? Position { get; private set; }

    protected abstract bool HasData { get; }

    protected bool HealthyLocked => HasData && ActiveLocked;

    protected bool IsClosedLocked => _closed;

    private bool ActiveLocked => !_queryError && !_closed && !_excluded && !_faulted && Status != LiveStatus.Error;

    private bool WaitingLocked => !HasData && ActiveLocked;

    public LiveRequestEntry? CaptureEntry()
    {
        lock (Gate)
        {
            if (_excluded || _closed)
            {
                return null;
            }
            _faulted = false;
            return new LiveRequestEntry(Name, Spec, CaptureResumeLocked());
        }
    }

    public LiveApplyOutcome Advance(LiveQueryFrame? frame, LiveWatermark? position)
    {
        LiveApplyOutcome result = LiveApplied.Empty;
        var faulted = false;
        lock (Gate)
        {
            if (_closed || _excluded || _faulted)
            {
                return LiveApplied.Empty;
            }
            if (frame is not null)
            {
                try
                {
                    result = ApplyLocked(frame) switch
                    {
                        LiveApplied applied => MarkApplied(applied, position),
                        LiveIntegrityFailed failed => failed,
                    };
                }
                catch (Exception ex)
                {
                    FaultLocked(ex);
                    faulted = true;
                }
            }
            else if (position is not null && HealthyLocked)
            {
                Position = position;
            }
        }
        if (faulted)
        {
            _view.NotifyChanged();
        }
        return result;
    }

    public LiveQueryHealth Health()
    {
        lock (Gate)
        {
            return new LiveQueryHealth(HealthyLocked || WaitingLocked, HealthyLocked ? Position : null);
        }
    }

    public void InvalidateResume()
    {
        lock (Gate)
        {
            InvalidateResumeLocked();
        }
    }

    internal virtual IReadOnlyList<IReadOnlyDictionary<string, JsonElement>>? TryReuseAggregate(ReadOnlySpan<byte> rawAggregate) => null;

    public void Flush()
    {
        bool publish;
        lock (Gate)
        {
            publish = _dirty && !_closed;
            if (publish)
            {
                PublishLocked();
            }
        }
        if (publish)
        {
            _view.NotifyChanged();
        }
    }

    public void OnOpened() => Transition(() =>
    {
        if (_excluded || _queryError)
        {
            return false;
        }
        Status = HasData ? LiveStatus.Live : LiveStatus.Connecting;
        Error = null;
        return true;
    });

    public void OnDisconnected(LiveError? error) => Transition(() =>
    {
        if (_excluded || _queryError)
        {
            return false;
        }
        Status = LiveStatus.Reconnecting;
        Error = error ?? Error;
        return true;
    });

    public void OnServerError(LiveError error) => Transition(() =>
    {
        Status = LiveStatus.Error;
        Error = error;
        _queryError = true;
        _excluded |= !error.Retryable;
        return true;
    });

    public void OnFailure(LiveError error) => Transition(() =>
    {
        if (_excluded)
        {
            return false;
        }
        Status = LiveStatus.Error;
        Error = error;
        return true;
    });

    public void Close(LiveError? error)
    {
        lock (Gate)
        {
            if (_closed)
            {
                return;
            }
            Status = LiveStatus.Closed;
            Error = error ?? Error;
            PublishLocked();
            _closed = true;
        }
        AbortPending();
        _view.NotifyChanged();
        _view.Complete();
    }

    protected abstract LiveResume? CaptureResumeLocked();

    protected abstract void InvalidateResumeLocked();

    protected abstract LiveApplyOutcome ApplyLocked(LiveQueryFrame frame);

    protected abstract void PublishSnapshotLocked();

    protected virtual void AbortPending()
    {
    }

    protected void PublishLocked()
    {
        _dirty = false;
        if (_faulted)
        {
            return;
        }
        try
        {
            PublishSnapshotLocked();
            if (_appliedSincePublish)
            {
                _appliedSincePublish = false;
                _faults = 0;
            }
        }
        catch (Exception ex)
        {
            FaultLocked(ex);
        }
    }

    private LiveApplyOutcome MarkApplied(LiveApplied applied, LiveWatermark? position)
    {
        Status = LiveStatus.Live;
        Error = null;
        _queryError = false;
        Position = position ?? Position;
        _dirty = true;
        _appliedSincePublish = true;
        return applied;
    }

    private void FaultLocked(Exception exception)
    {
        _dirty = false;
        _faulted = true;
        _appliedSincePublish = false;
        _faults++;
        Status = _closed ? LiveStatus.Closed : LiveStatus.Error;
        Error = new LiveError(
            LiveErrorCodes.QueryFailed,
            $"Live query '{Name}' failed and will resync: {LiveClient.Describe(exception)}",
            Retryable: true);
        InvalidateResumeLocked();
        _view.Fault(Error);
        if (!_closed)
        {
            Session.RequestResync(_faults);
        }
    }

    private void Transition(Func<bool> change)
    {
        bool publish;
        lock (Gate)
        {
            publish = !_closed && change();
            if (publish)
            {
                PublishLocked();
            }
        }
        if (publish)
        {
            _view.NotifyChanged();
        }
    }
}

internal sealed partial class LiveRowsCore : LiveQueryCore
{
    private static readonly IReadOnlyDictionary<string, IReadOnlyList<LiveFieldPatch>> NoPatches =
        new Dictionary<string, IReadOnlyList<LiveFieldPatch>>(StringComparer.Ordinal);

    private readonly LiveStore _store = new();
    private readonly List<PendingMutation> _pending = [];
    private readonly ILiveRowsView _view;
    private readonly CollectionClient _collection;
    private IReadOnlyDictionary<string, IReadOnlyList<LiveFieldPatch>> _patches = NoPatches;
    private bool _digestTrusted = true;
    private bool _lastPublishComplete;

    public LiveRowsCore(LiveClient session, string name, CollectionClient collection, JsonObject spec, ILiveRowsView view)
        : base(session, name, collection.Name, spec, view)
    {
        _view = view;
        _collection = collection;
    }

    protected override bool HasData => _store.HasData;

    protected override LiveResume? CaptureResumeLocked() => _store.CaptureResume();

    protected override void InvalidateResumeLocked() => _store.Invalidate();

    protected override LiveApplyOutcome ApplyLocked(LiveQueryFrame frame)
    {
        var outcome = _store.Apply(frame, _digestTrusted, Name, out var digestMatched);
        return outcome switch
        {
            LiveApplied applied => CommitApplied(frame, applied, digestMatched),
            LiveIntegrityFailed failed => failed,
        };
    }

    protected override void PublishSnapshotLocked()
    {
        var journal = _store.Journal;
        LiveRowsSource source = _lastPublishComplete && !journal.Full
            ? new LiveRowsIncremental(journal)
            : new LiveRowsFull(_store.Rows());
        var patches = _patches;
        _patches = NoPatches;
        try
        {
            _view.Publish(new LiveRowsSnapshot(source, patches, _store.HasData, _store.Total, Status, Position, Error));
            journal.Restart();
            _lastPublishComplete = true;
        }
        catch
        {
            journal.Overflow();
            _lastPublishComplete = false;
            throw;
        }
    }

    protected override void AbortPending()
    {
        List<PendingMutation> aborted;
        lock (Gate)
        {
            aborted = [.. _pending];
            _pending.Clear();
        }
        foreach (var pending in aborted)
        {
            pending.Settled.TrySetResult(false);
        }
    }

    private LiveApplyOutcome CommitApplied(LiveQueryFrame frame, LiveApplied applied, bool digestMatched)
    {
        if (frame.Reset && frame.Digest is not null)
        {
            _digestTrusted = digestMatched;
        }
        _patches = applied.Patches;
        return applied;
    }
}

internal sealed class LiveAggregateCore : LiveQueryCore
{
    private readonly ILiveAggregateView _view;
    private IReadOnlyList<IReadOnlyDictionary<string, JsonElement>> _rows = [];
    private string? _digest;
    private bool _hasData;

    public LiveAggregateCore(LiveClient session, string name, string collection, JsonObject spec, ILiveAggregateView view)
        : base(session, name, collection, spec, view) => _view = view;

    protected override bool HasData => _hasData;

    protected override LiveResume? CaptureResumeLocked() => _hasData && _digest is { } digest ? new LiveResume(digest, []) : null;

    protected override void InvalidateResumeLocked() => _digest = null;

    internal override IReadOnlyList<IReadOnlyDictionary<string, JsonElement>>? TryReuseAggregate(ReadOnlySpan<byte> rawAggregate)
    {
        return Volatile.Read(ref _rows) is LiveAggregateRows existing && existing.RawUtf8.SequenceEqual(rawAggregate)
            ? existing
            : null;
    }

    protected override LiveApplyOutcome ApplyLocked(LiveQueryFrame frame)
    {
        if (frame.Aggregate is { } rows)
        {
            Volatile.Write(ref _rows, rows);
        }
        else if (frame.Reset)
        {
            Volatile.Write(ref _rows, []);
        }
        _digest = frame.Digest ?? _digest;
        _hasData = true;
        return LiveApplied.Empty;
    }

    protected override void PublishSnapshotLocked() =>
        _view.Publish(new LiveAggregateSnapshot(_rows, _hasData, Status, Position, Error));
}

internal static class LiveEvents
{
    public static void Raise(Action? handlers)
    {
        if (handlers is null)
        {
            return;
        }
        if (handlers.HasSingleTarget)
        {
            try
            {
                handlers();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
            }
            return;
        }
        foreach (var handler in handlers.GetInvocationList())
        {
            try
            {
                ((Action)handler)();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
            }
        }
    }
}
