using System.Text.Json;
using System.Text.Json.Nodes;

namespace TerraScale.Sdk;

internal sealed record LiveRowsFull(IReadOnlyList<LiveRow<StoredDocument>> Rows, bool Exact);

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

    protected Lock Gate { get; } = new();

    protected LiveStatus Status { get; private set; } = LiveStatus.Connecting;

    protected LiveError? Error { get; private set; }

    protected LiveWatermark? Position { get; private set; }

    protected abstract bool HasData { get; }

    protected bool HealthyLocked => HasData && ActiveLocked;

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
            if (!faulted && HealthyLocked && Position is { } reached && DropCoveredLocked(reached))
            {
                MarkDirtyLocked();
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

    protected virtual bool DropCoveredLocked(LiveWatermark position) => false;

    protected virtual void AbortPending()
    {
    }

    protected void MarkDirtyLocked() => _dirty = true;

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

    protected void PublishAndNotify()
    {
        lock (Gate)
        {
            if (_closed)
            {
                return;
            }
            PublishLocked();
        }
        _view.NotifyChanged();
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
    private readonly OptimisticOverlay _overlay = new();
    private readonly ILiveRowsView _view;
    private readonly CollectionClient _collection;
    private IReadOnlyDictionary<string, IReadOnlyList<LiveFieldPatch>> _patches = NoPatches;
    private bool _digestTrusted = true;
    private bool _lastPublishExact;

    public LiveRowsCore(LiveClient session, string name, CollectionClient collection, JsonObject spec, ILiveRowsView view)
        : base(session, name, collection.Name, spec, view)
    {
        _view = view;
        _collection = collection;
    }

    protected override bool HasData => _store.HasData;

    protected override LiveResume? CaptureResumeLocked() => _store.CaptureResume();

    protected override void InvalidateResumeLocked() => _store.Invalidate();

    protected override bool DropCoveredLocked(LiveWatermark position) => _overlay.DropCovered(position);

    protected override LiveApplyOutcome ApplyLocked(LiveQueryFrame frame)
    {
        var outcome = _store.Apply(frame);
        return outcome switch
        {
            LiveApplied applied => Verify(frame, applied),
            LiveIntegrityFailed failed => failed,
        };
    }

    protected override void PublishSnapshotLocked()
    {
        var exact = _overlay.IsEmpty;
        var journal = _store.Journal;
        LiveRowsSource source;
        IReadOnlyDictionary<string, IReadOnlyList<LiveFieldPatch>> patches;
        bool hasRows;
        if (exact && _lastPublishExact && !journal.Full)
        {
            source = new LiveRowsIncremental(journal);
            patches = _patches;
            hasRows = _store.Order.Count > 0;
        }
        else
        {
            var visible = _overlay.Apply(_store.Rows(), _patches, out patches);
            source = new LiveRowsFull(visible, exact);
            hasRows = visible.Count > 0;
        }
        _patches = NoPatches;
        try
        {
            _view.Publish(new LiveRowsSnapshot(source, patches, _store.HasData || hasRows, _store.Total, Status, Position, Error));
            journal.Restart();
            _lastPublishExact = exact;
        }
        catch
        {
            journal.Overflow();
            _lastPublishExact = false;
            throw;
        }
    }

    protected override void AbortPending()
    {
        List<PendingMutation> aborted;
        lock (Gate)
        {
            aborted = _overlay.TakeAll();
        }
        foreach (var pending in aborted)
        {
            pending.Settled.TrySetResult(false);
        }
    }

    private LiveApplyOutcome Verify(LiveQueryFrame frame, LiveApplied applied)
    {
        if (frame.Digest is { } digest)
        {
            if (frame.Reset)
            {
                _digestTrusted = _store.Matches(digest);
            }
            else if (_digestTrusted && !_store.Matches(digest))
            {
                _store.Invalidate();
                return new LiveIntegrityFailed($"The digest of live query '{Name}' did not match after applying a delta.");
            }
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

    protected override LiveApplyOutcome ApplyLocked(LiveQueryFrame frame)
    {
        if (frame.Aggregate is { } rows)
        {
            _rows = rows;
        }
        else if (frame.Reset)
        {
            _rows = [];
        }
        _digest = frame.Digest ?? _digest;
        _hasData = true;
        return LiveApplied.Empty;
    }

    protected override void PublishSnapshotLocked() =>
        _view.Publish(new LiveAggregateSnapshot(_rows, _hasData, Status, Position, Error));
}
