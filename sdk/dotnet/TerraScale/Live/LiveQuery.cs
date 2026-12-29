using System.Buffers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TerraScale;

public sealed class LiveQuery<T> : ILiveRowsView, IDisposable
{
    private static readonly LiveOpFactory<TypedDocument<T>, LiveOp<T>> Factory = new(
        static (id, afterId, row) => new RowInserted<T>(id, afterId, row),
        static (id, row, patches) => new RowUpdated<T>(id, row, patches),
        static id => new RowRemoved(id),
        static (id, afterId) => new RowMoved(id, afterId));

    private readonly Lock _gate = new();
    private readonly CollectionClient<T> _collection;
    private readonly LiveRowsCore _core;
    private readonly LiveFeed<LiveChange<T>> _feed;
    private readonly LiveRowsProjection<TypedDocument<T>, LiveOp<T>> _projection;
    private readonly LiveSnapshotSignal _snapshots = new();
    private LiveResult<T> _current = new([], new Dictionary<string, TypedDocument<T>>(), null, LiveStatus.Connecting, null, null);
    private bool _hasData;

    internal LiveQuery(LiveClient session, string name, CollectionClient<T> collection, JsonObject spec)
    {
        _collection = collection;
        _feed = new(Resync);
        _projection = new(Factory, Convert);
        _core = new LiveRowsCore(session, name, collection.Untyped, spec, this);
    }

    public event Action? Changed;

    public string Name => _core.Name;

    public string Collection => _core.Collection;

    public LiveResult<T> Current
    {
        get
        {
            lock (_gate)
            {
                return _current;
            }
        }
    }

    internal LiveQueryCore Core => _core;

    public IAsyncEnumerable<LiveChange<T>> ChangesAsync(CancellationToken cancellationToken = default) => StreamAsync(cancellationToken);

    public IAsyncEnumerable<LiveResult<T>> SnapshotsAsync(CancellationToken cancellationToken = default) =>
        _snapshots.ReadAsync(() => Current, Unchanged, cancellationToken);

    private static bool Unchanged(LiveResult<T> previous, LiveResult<T> current) => LiveSnapshotComparer.Unchanged(
        previous.Items,
        current.Items,
        (previous.Total, previous.Status, previous.Watermark, previous.Error),
        (current.Total, current.Status, current.Watermark, current.Error));

    public Task<LiveMutationOutcome> InsertAsync(T document, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        var payload = LiveJson.Write((Collection: _collection, Document: document), static (writer, state) =>
        {
            if (state.Collection.Codec is { } codec)
            {
                codec.Write(writer, state.Document);
                return;
            }
            JsonSerializer.Serialize(writer, state.Document, state.Collection.TypeInfo);
        });
        if (payload.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException("The document must serialize to a JSON object.", nameof(document));
        }
        return _core.InsertAsync(payload, cancellationToken);
    }

    public Task<LiveMutationOutcome> UpdateAsync(string id, JsonObject changes, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(changes);
        return _core.UpdateAsync(id, LivePatcher.ToElement(changes), cancellationToken);
    }

    public Task<LiveMutationOutcome> UpdateAsync(
        string id,
        IReadOnlyDictionary<string, object?> changes,
        CancellationToken cancellationToken = default) =>
        _core.UpdateAsync(id, LiveChanges.ToElement(changes), cancellationToken);

    public Task<LiveMutationOutcome> DeleteAsync(string id, CancellationToken cancellationToken = default) =>
        _core.DeleteAsync(id, cancellationToken);

    public void Dispose() => _core.Session.Remove(_core);

    bool ILiveView.HasFeedSubscribers => _feed.HasSubscribers;

    void ILiveRowsView.Publish(LiveRowsSnapshot snapshot)
    {
        lock (_gate)
        {
            var hasFeed = _feed.HasSubscribers;
            var projected = _projection.Project(snapshot, hasFeed);
            var previous = _current;
            _current = new LiveResult<T>(
                projected.Items,
                projected.ById,
                snapshot.Total,
                snapshot.Status,
                snapshot.Watermark,
                snapshot.Error ?? LiveChanges.ConversionError(projected.ConversionError));
            if (snapshot.HasData && !_hasData)
            {
                _hasData = true;
                if (hasFeed)
                {
                    _feed.Write(new LiveReset<T>(_current));
                }
            }
            else if (_hasData && hasFeed && (projected.Ops.Count > 0 || previous.Total != _current.Total))
            {
                _feed.Write(new LiveDelta<T>(projected.Ops, _current.Total, _current.Watermark));
            }
            if (hasFeed && _current.Error is { } error && !Equals(error, previous.Error))
            {
                _feed.Write(new LiveFailed(error));
            }
        }
    }

    void ILiveView.NotifyChanged()
    {
        _snapshots.Notify();
        LiveEvents.Raise(Changed);
    }

    void ILiveView.Complete()
    {
        _feed.Complete();
        _snapshots.Complete();
    }

    void ILiveView.Fault(LiveError error)
    {
        lock (_gate)
        {
            _current = _current with { Status = LiveStatus.Error, Error = error };
            _feed.Write(new LiveFailed(error));
        }
        _snapshots.Notify();
    }

    private LiveChange<T> Resync() =>
        _hasData || _current.Error is not { } error ? new LiveReset<T>(_current) : new LiveFailed(error);

    private LiveConverted<TypedDocument<T>> Convert(LiveSlot slot)
    {
        if (slot.Raw is { } raw)
        {
            var buffer = SdkBuffers.Rent();
            try
            {
                raw.WriteDataUtf8(buffer);
                var span = buffer.WrittenSpan;
                var value = TypedDocumentReader.ReadValue(span, _collection.TypeInfo, _collection.Codec);
                if (value is null)
                {
                    return new(null, $"Document '{raw.Id}' deserialized to null.");
                }
                var dataCopy = span.ToArray();
                return new(new TypedDocument<T>(raw.Id, raw.CreatedAt, raw.UpdatedAt, value, new LazyJsonObjectDictionary(dataCopy)), null);
            }
            catch (Exception ex) when (ex is JsonException or NotSupportedException or FormatException or InvalidOperationException)
            {
                return new(null, $"Document '{raw.Id}' does not match {typeof(T).Name}: {ex.Message}");
            }
            finally
            {
                SdkBuffers.Return(buffer);
            }
        }
        return new(_collection.TryConvert(slot.Document, out var error), error);
    }

    private async IAsyncEnumerable<LiveChange<T>> StreamAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        System.Threading.Channels.Channel<LiveChange<T>> channel;
        lock (_gate)
        {
            channel = _feed.Subscribe(_hasData ? [new LiveReset<T>(_current)] : []);
        }
        await foreach (var change in _feed.ReadAsync(channel, cancellationToken).ConfigureAwait(false))
        {
            yield return change;
        }
    }
}

public sealed class LiveQuery : ILiveRowsView, IDisposable
{
    private static readonly LiveOpFactory<StoredDocument, LiveOp> Factory = new(
        static (id, afterId, row) => new RowInserted(id, afterId, row),
        static (id, row, patches) => new RowUpdated(id, row, patches),
        static id => new RowRemoved(id),
        static (id, afterId) => new RowMoved(id, afterId));

    private readonly Lock _gate = new();
    private readonly LiveRowsCore _core;
    private readonly LiveFeed<LiveChange> _feed;
    private readonly LiveRowsProjection<StoredDocument, LiveOp> _projection = new(Factory, static slot => new(slot.Document, null));
    private readonly LiveSnapshotSignal _snapshots = new();
    private LiveResult _current = new([], new Dictionary<string, StoredDocument>(), null, LiveStatus.Connecting, null, null);
    private bool _hasData;

    internal LiveQuery(LiveClient session, string name, CollectionClient collection, JsonObject spec)
    {
        _feed = new(Resync);
        _core = new LiveRowsCore(session, name, collection, spec, this);
    }

    public event Action? Changed;

    public string Name => _core.Name;

    public string Collection => _core.Collection;

    public LiveResult Current
    {
        get
        {
            lock (_gate)
            {
                return _current;
            }
        }
    }

    internal LiveQueryCore Core => _core;

    public IAsyncEnumerable<LiveChange> ChangesAsync(CancellationToken cancellationToken = default) => StreamAsync(cancellationToken);

    public IAsyncEnumerable<LiveResult> SnapshotsAsync(CancellationToken cancellationToken = default) =>
        _snapshots.ReadAsync(() => Current, Unchanged, cancellationToken);

    private static bool Unchanged(LiveResult previous, LiveResult current) => LiveSnapshotComparer.Unchanged(
        previous.Items,
        current.Items,
        (previous.Total, previous.Status, previous.Watermark, previous.Error),
        (current.Total, current.Status, current.Watermark, current.Error));

    public Task<LiveMutationOutcome> InsertAsync(JsonObject document, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        return _core.InsertAsync(LivePatcher.ToElement(document), cancellationToken);
    }

    public Task<LiveMutationOutcome> InsertAsync(IReadOnlyDictionary<string, object?> document, CancellationToken cancellationToken = default) =>
        _core.InsertAsync(LiveChanges.ToElement(document), cancellationToken);

    public Task<LiveMutationOutcome> UpdateAsync(string id, JsonObject changes, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(changes);
        return _core.UpdateAsync(id, LivePatcher.ToElement(changes), cancellationToken);
    }

    public Task<LiveMutationOutcome> UpdateAsync(
        string id,
        IReadOnlyDictionary<string, object?> changes,
        CancellationToken cancellationToken = default) =>
        _core.UpdateAsync(id, LiveChanges.ToElement(changes), cancellationToken);

    public Task<LiveMutationOutcome> DeleteAsync(string id, CancellationToken cancellationToken = default) =>
        _core.DeleteAsync(id, cancellationToken);

    public void Dispose() => _core.Session.Remove(_core);

    bool ILiveView.HasFeedSubscribers => _feed.HasSubscribers;

    void ILiveRowsView.Publish(LiveRowsSnapshot snapshot)
    {
        lock (_gate)
        {
            var hasFeed = _feed.HasSubscribers;
            var projected = _projection.Project(snapshot, hasFeed);
            var previous = _current;
            _current = new LiveResult(projected.Items, projected.ById, snapshot.Total, snapshot.Status, snapshot.Watermark, snapshot.Error);
            if (snapshot.HasData && !_hasData)
            {
                _hasData = true;
                if (hasFeed)
                {
                    _feed.Write(new LiveReset(_current));
                }
            }
            else if (_hasData && hasFeed && (projected.Ops.Count > 0 || previous.Total != _current.Total))
            {
                _feed.Write(new LiveDelta(projected.Ops, _current.Total, _current.Watermark));
            }
            if (hasFeed && _current.Error is { } error && !Equals(error, previous.Error))
            {
                _feed.Write(new LiveFailed(error));
            }
        }
    }

    void ILiveView.NotifyChanged()
    {
        _snapshots.Notify();
        LiveEvents.Raise(Changed);
    }

    void ILiveView.Complete()
    {
        _feed.Complete();
        _snapshots.Complete();
    }

    void ILiveView.Fault(LiveError error)
    {
        lock (_gate)
        {
            _current = _current with { Status = LiveStatus.Error, Error = error };
            _feed.Write(new LiveFailed(error));
        }
        _snapshots.Notify();
    }

    private LiveChange Resync() =>
        _hasData || _current.Error is not { } error ? new LiveReset(_current) : new LiveFailed(error);

    private async IAsyncEnumerable<LiveChange> StreamAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        System.Threading.Channels.Channel<LiveChange> channel;
        lock (_gate)
        {
            channel = _feed.Subscribe(_hasData ? [new LiveReset(_current)] : []);
        }
        await foreach (var change in _feed.ReadAsync(channel, cancellationToken).ConfigureAwait(false))
        {
            yield return change;
        }
    }
}

public sealed class LiveAggregateQuery : ILiveAggregateView, IDisposable
{
    private readonly Lock _gate = new();
    private readonly LiveAggregateCore _core;
    private readonly LiveFeed<LiveAggregateResult> _feed;
    private LiveAggregateResult _current = new([], LiveStatus.Connecting, null, null);
    private bool _hasData;

    internal LiveAggregateQuery(LiveClient session, string name, string collection, JsonObject spec)
    {
        _feed = new(() => _current);
        _core = new LiveAggregateCore(session, name, collection, spec, this);
    }

    public event Action? Changed;

    public string Name => _core.Name;

    public string Collection => _core.Collection;

    public LiveAggregateResult Current
    {
        get
        {
            lock (_gate)
            {
                return _current;
            }
        }
    }

    internal LiveQueryCore Core => _core;

    public IAsyncEnumerable<LiveAggregateResult> ChangesAsync(CancellationToken cancellationToken = default) => StreamAsync(cancellationToken);

    public void Dispose() => _core.Session.Remove(_core);

    bool ILiveView.HasFeedSubscribers => _feed.HasSubscribers;

    void ILiveAggregateView.Publish(LiveAggregateSnapshot snapshot)
    {
        lock (_gate)
        {
            var previous = _current;
            _current = new LiveAggregateResult(snapshot.Rows, snapshot.Status, snapshot.Watermark, snapshot.Error);
            _hasData |= snapshot.HasData;
            if (_hasData && _feed.HasSubscribers && (!ReferenceEquals(previous.Rows, _current.Rows) || previous.Status != _current.Status || !Equals(previous.Error, _current.Error)))
            {
                _feed.Write(_current);
            }
        }
    }

    void ILiveView.NotifyChanged() => LiveEvents.Raise(Changed);

    void ILiveView.Complete() => _feed.Complete();

    void ILiveView.Fault(LiveError error)
    {
        lock (_gate)
        {
            _current = _current with { Status = LiveStatus.Error, Error = error };
            if (_hasData)
            {
                _feed.Write(_current);
            }
        }
    }

    private async IAsyncEnumerable<LiveAggregateResult> StreamAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        System.Threading.Channels.Channel<LiveAggregateResult> channel;
        lock (_gate)
        {
            channel = _feed.Subscribe(_hasData ? [_current] : []);
        }
        await foreach (var result in _feed.ReadAsync(channel, cancellationToken).ConfigureAwait(false))
        {
            yield return result;
        }
    }
}

internal static class LiveChanges
{
    public static JsonElement ToElement(IReadOnlyDictionary<string, object?> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        return SdkDynamicWriter.ToElement(values);
    }

    public static LiveError? ConversionError(string? message) =>
        message is null ? null : new LiveError(LiveErrorCodes.InvalidDocument, message, Retryable: false);
}

internal static class LiveJson
{
    private const int InitialBytes = 512;

    private const int MaxRetainedBytes = 64 * 1024;

    [ThreadStatic]
    private static ArrayBufferWriter<byte>? _cachedBuffer;

    [ThreadStatic]
    private static Utf8JsonWriter? _cachedWriter;

    public static JsonElement Write<TState>(TState state, Action<Utf8JsonWriter, TState> write)
    {
        var buffer = _cachedBuffer ?? new ArrayBufferWriter<byte>(InitialBytes);
        var writer = _cachedWriter;
        _cachedBuffer = null;
        _cachedWriter = null;
        if (writer is null)
        {
            writer = new Utf8JsonWriter(buffer);
        }
        else
        {
            writer.Reset(buffer);
        }
        try
        {
            write(writer, state);
            writer.Flush();
            return JsonElement.Parse(buffer.WrittenSpan);
        }
        finally
        {
            if (buffer.Capacity <= MaxRetainedBytes)
            {
                buffer.ResetWrittenCount();
                writer.Reset(buffer);
                _cachedBuffer = buffer;
                _cachedWriter = writer;
            }
        }
    }
}
