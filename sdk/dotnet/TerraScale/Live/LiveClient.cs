using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;

namespace TerraScale;

public sealed partial class LiveClient : IAsyncDisposable
{
    private readonly Lock _gate = new();
    private readonly List<LiveQueryCore> _queries = [];
    private readonly CancellationTokenSource _disposed = new();
    private readonly CancellationToken _disposedToken;
    private readonly ITimer _debounce;
    private readonly ITimer _resync;
    private readonly ValidationFailed? _optionsFailure;
    private TaskCompletionSource _wake = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CancellationTokenSource? _connection;
    private Task? _loop;
    private LiveStatus _status = LiveStatus.Connecting;
    private LiveWatermark? _watermark;
    private LiveError? _terminalError;
    private bool _terminated;
    private int _generation;
    private int _settledGeneration;
    private int _connectionGeneration = -1;
    private int _disposeState;

    internal LiveClient(DatabaseClient database, LiveSessionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.Debounce, TimeSpan.Zero, nameof(options));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.ReconnectDelay, TimeSpan.Zero, nameof(options));
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxReconnectDelay, options.ReconnectDelay, nameof(options));
        ArgumentOutOfRangeException.ThrowIfNegative(options.MaxReconnectAttempts, nameof(options));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.MutationTimeout, TimeSpan.Zero, nameof(options));
        Database = database;
        _optionsFailure = ServerSentEventReader.EventLimitFailure(options.MaxEventBytes, "LiveSessionOptions.MaxEventBytes");
        Options = options;
        TimeProvider = database.Transport.TimeProvider;
        _disposedToken = _disposed.Token;
        _debounce = TimeProvider.CreateTimer(
            static state => ((LiveClient)state!).OnDebounceElapsed(),
            this,
            Timeout.InfiniteTimeSpan,
            Timeout.InfiniteTimeSpan);
        _resync = TimeProvider.CreateTimer(
            static state => ((LiveClient)state!).OnResyncElapsed(),
            this,
            Timeout.InfiniteTimeSpan,
            Timeout.InfiniteTimeSpan);
    }

    public DatabaseClient Database { get; }

    public LiveSessionOptions Options { get; }

    internal bool EndsOnRejection { get; init; }

    public LiveStatus Status
    {
        get
        {
            lock (_gate)
            {
                return _status;
            }
        }
    }

    public LiveWatermark? Watermark => LatestWatermark;

    public IReadOnlyList<string> QueryNames
    {
        get
        {
            lock (_gate)
            {
                return [.. _queries.Select(static query => query.Name)];
            }
        }
    }

    internal TimeProvider TimeProvider { get; }

    internal LiveWatermark? LatestWatermark
    {
        get
        {
            lock (_gate)
            {
                return _watermark;
            }
        }
    }

    internal string LivePath => $"{Database.Path}/live";

    public LiveQuery<T> Query<T>(string name, string collection, Func<LiveQueryBuilder, LiveQueryBuilder>? configure = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        return RegisterRows(name, collection, LiveSpecs.Rows(collection, configure), TypedFactory<T>(collection, null));
    }

    public LiveQuery<T> Query<T>(
        string name,
        string collection,
        JsonTypeInfo<T> typeInfo,
        Func<LiveQueryBuilder, LiveQueryBuilder>? configure = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(typeInfo);
        return RegisterRows(name, collection, LiveSpecs.Rows(collection, configure), TypedFactory(collection, typeInfo));
    }

    public LiveQuery<T> Query<T>(string collection, Func<LiveQueryBuilder, LiveQueryBuilder>? configure = null) =>
        RegisterRows(null, collection, LiveSpecs.Rows(collection, configure), TypedFactory<T>(collection, null));

    public LiveQuery<T> Query<T>(string collection, JsonTypeInfo<T> typeInfo, Func<LiveQueryBuilder, LiveQueryBuilder>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);
        return RegisterRows(null, collection, LiveSpecs.Rows(collection, configure), TypedFactory(collection, typeInfo));
    }

    public LiveQuery<T> Query<T>(Func<LiveQueryBuilder, LiveQueryBuilder>? configure = null) =>
        Query<T>(DatabaseClient.CollectionNameOf<T>(), configure);

    public LiveQuery<T> Query<T>(JsonTypeInfo<T> typeInfo, Func<LiveQueryBuilder, LiveQueryBuilder>? configure = null) =>
        Query(DatabaseClient.CollectionNameOf<T>(), typeInfo, configure);

    public LiveQuery Query(string name, string collection, Func<LiveQueryBuilder, LiveQueryBuilder>? configure = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        return RegisterRows(name, collection, LiveSpecs.Rows(collection, configure), UntypedFactory(collection));
    }

    public LiveQuery Query(string collection, Func<LiveQueryBuilder, LiveQueryBuilder>? configure = null) =>
        RegisterRows(null, collection, LiveSpecs.Rows(collection, configure), UntypedFactory(collection));

    public LiveQuery<T> Document<T>(
        string name,
        string collection,
        string id,
        IEnumerable<string>? include = null,
        IEnumerable<string>? select = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        return RegisterRows(name, collection, LiveSpecs.Document(collection, id, include, select), TypedFactory<T>(collection, null));
    }

    public LiveQuery<T> Document<T>(
        string name,
        string collection,
        string id,
        JsonTypeInfo<T> typeInfo,
        IEnumerable<string>? include = null,
        IEnumerable<string>? select = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(typeInfo);
        return RegisterRows(name, collection, LiveSpecs.Document(collection, id, include, select), TypedFactory(collection, typeInfo));
    }

    public LiveQuery<T> Document<T>(string id, IEnumerable<string>? include = null, IEnumerable<string>? select = null)
    {
        var collection = DatabaseClient.CollectionNameOf<T>();
        return RegisterRows(null, collection, LiveSpecs.Document(collection, id, include, select), TypedFactory<T>(collection, null));
    }

    public LiveQuery Document(
        string name,
        string collection,
        string id,
        IEnumerable<string>? include = null,
        IEnumerable<string>? select = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        return RegisterRows(name, collection, LiveSpecs.Document(collection, id, include, select), UntypedFactory(collection));
    }

    public LiveQuery<T> Search<T>(string name, string collection, SearchRequest request)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        return RegisterRows(name, collection, LiveSpecs.Search(collection, request), TypedFactory<T>(collection, null));
    }

    public LiveQuery<T> Search<T>(string name, string collection, SearchRequest request, JsonTypeInfo<T> typeInfo)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(typeInfo);
        return RegisterRows(name, collection, LiveSpecs.Search(collection, request), TypedFactory(collection, typeInfo));
    }

    public LiveQuery<T> Search<T>(SearchRequest request)
    {
        var collection = DatabaseClient.CollectionNameOf<T>();
        return RegisterRows(null, collection, LiveSpecs.Search(collection, request), TypedFactory<T>(collection, null));
    }

    public LiveQuery Search(string name, string collection, SearchRequest request)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        return RegisterRows(name, collection, LiveSpecs.Search(collection, request), UntypedFactory(collection));
    }

    public LiveAggregateQuery Aggregate(string name, string collection, AggregateRequest request)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        var spec = LiveSpecs.Aggregate(collection, request);
        return Register(name, collection, (resolved, created) => new LiveAggregateQuery(this, resolved, collection, created), spec, static query => query.Core);
    }

    public LiveAggregateQuery Aggregate(string name, string collection, Func<AggregateBuilder, AggregateBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        return Aggregate(name, collection, configure(Database.Collection(collection).Aggregate()).ToRequest());
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposeState, 1) != 0)
        {
            return;
        }
        await _disposed.CancelAsync().ConfigureAwait(false);
        await _debounce.DisposeAsync().ConfigureAwait(false);
        await _resync.DisposeAsync().ConfigureAwait(false);
        TaskCompletionSource wake;
        Task? loop;
        List<LiveQueryCore> cores;
        List<PendingMutation> settling;
        lock (_gate)
        {
            wake = _wake;
            loop = _loop;
            cores = [.. _queries];
            _queries.Clear();
            settling = [.. _settling];
            _settling.Clear();
            _status = LiveStatus.Closed;
        }
        wake.TrySetResult();
        if (loop is not null)
        {
            await loop.ConfigureAwait(false);
        }
        foreach (var core in cores)
        {
            core.Close(null);
        }
        AbortSettling(settling);
        _disposed.Dispose();
    }

    internal void Remove(LiveQueryCore core)
    {
        bool removed;
        lock (_gate)
        {
            removed = _queries.Remove(core);
            if (removed)
            {
                _generation++;
            }
        }
        core.Close(null);
        if (removed)
        {
            EvaluateSettled();
            ScheduleReopen();
        }
    }

    private Func<string, JsonObject, LiveQuery<T>> TypedFactory<T>(string collection, JsonTypeInfo<T>? typeInfo) =>
        (name, spec) => new LiveQuery<T>(
            this,
            name,
            typeInfo is null ? Database.Collection<T>(collection) : Database.Collection(collection, typeInfo),
            spec);

    private Func<string, JsonObject, LiveQuery> UntypedFactory(string collection) =>
        (name, spec) => new LiveQuery(this, name, Database.Collection(collection), spec);

    private LiveQuery<T> RegisterRows<T>(string? name, string collection, JsonObject spec, Func<string, JsonObject, LiveQuery<T>> create) =>
        Register(name, collection, create, spec, static query => query.Core);

    private LiveQuery RegisterRows(string? name, string collection, JsonObject spec, Func<string, JsonObject, LiveQuery> create) =>
        Register(name, collection, create, spec, static query => query.Core);

    private TQuery Register<TQuery>(
        string? name,
        string collection,
        Func<string, JsonObject, TQuery> create,
        JsonObject spec,
        Func<TQuery, LiveQueryCore> coreOf)
    {
        ArgumentException.ThrowIfNullOrEmpty(collection);
        TQuery query;
        LiveQueryCore core;
        LiveError? terminal;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposeState) != 0, this);
            var resolved = name ?? NextName(collection);
            if (_queries.Exists(existing => string.Equals(existing.Name, resolved, StringComparison.Ordinal)))
            {
                throw new ArgumentException($"A live query named '{resolved}' is already registered.", nameof(name));
            }
            query = create(resolved, spec);
            core = coreOf(query);
            terminal = _terminated ? _terminalError : null;
            if (!_terminated)
            {
                _queries.Add(core);
                _generation++;
                _loop ??= Task.Run(RunAsync, CancellationToken.None);
            }
        }
        if (terminal is not null)
        {
            core.Close(terminal);
            return query;
        }
        ScheduleReopen();
        return query;
    }

    private string NextName(string collection)
    {
        if (!_queries.Exists(existing => string.Equals(existing.Name, collection, StringComparison.Ordinal)))
        {
            return collection;
        }
        for (var suffix = 2; ; suffix++)
        {
            var candidate = string.Create(CultureInfo.InvariantCulture, $"{collection}_{suffix}");
            if (!_queries.Exists(existing => string.Equals(existing.Name, candidate, StringComparison.Ordinal)))
            {
                return candidate;
            }
        }
    }

    private void ScheduleReopen()
    {
        if (Volatile.Read(ref _disposeState) != 0)
        {
            return;
        }
        if (Options.Debounce <= TimeSpan.Zero)
        {
            OnDebounceElapsed();
            return;
        }
        try
        {
            _debounce.Change(Options.Debounce, Timeout.InfiniteTimeSpan);
        }
        catch (ObjectDisposedException)
        {
        }
    }

    internal void RequestResync(int faults)
    {
        if (Volatile.Read(ref _disposeState) != 0)
        {
            return;
        }
        try
        {
            _resync.Change(FullJitter(faults), Timeout.InfiniteTimeSpan);
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void OnResyncElapsed()
    {
        lock (_gate)
        {
            if (Volatile.Read(ref _disposeState) != 0 || _terminated)
            {
                return;
            }
            _generation++;
        }
        ScheduleReopen();
    }

    private void OnDebounceElapsed()
    {
        TaskCompletionSource wake;
        CancellationTokenSource? stale = null;
        lock (_gate)
        {
            _settledGeneration = _generation;
            if (_connection is { } active && _connectionGeneration != _generation)
            {
                stale = active;
            }
            wake = _wake;
            _wake = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        if (stale is not null)
        {
            try
            {
                stale.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
        wake.TrySetResult();
    }
}
