using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using NATS.Client.Core;
using TerraScale.Engine;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Consistency;

public sealed partial class StrongAuthority : IStrongCommits, IServerInitializer, IHostedService, IDisposable
{
    public const string UnavailableCode = "strong_owner_unavailable";
    public const string UndecidedCode = "strong_outcome_unknown";
    public const string NotOfferedCode = "strong_consistency_unavailable";

    private const string LogSuffix = ".log";
    private const string CleanMarker = "clean";
    private const long PowerLossSequenceGap = 1_000_000_000;

    private static readonly TimeSpan Promise = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan LeaseUse = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan TurnTimeout = TimeSpan.FromSeconds(5);

    private readonly ServerConfig _config;
    private readonly PeerDiscovery _discovery;
    private readonly ReplicationCoordinator _replication;
    private readonly SystemStore _systemStore;
    private readonly DocumentEngine _engine;
    private readonly RegionProxyClient _proxy;
    private readonly StrongPeerClient _peers;
    private readonly StrongOwners? _owners;
    private readonly ILogger<StrongAuthority> _logger;
    private readonly TimeProvider _time;
    private readonly string _directory;
    private readonly string _incarnation = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12));
    private readonly ConcurrentDictionary<string, StrongDatabase> _databases = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, StrongDatabase> _byEngineKey = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, StrongDatabase> _local = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, KnownMode> _modes = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _stop = new();
    private readonly IDisposable _deleted;
    private readonly CancellationTokenRegistration _stopping;

    private Task? _loop;
    private Task _handingOff = Task.CompletedTask;
    private int _isStopping;
    private int _disposed;

    public StrongAuthority(
        ServerConfig config,
        ReplicationConfig replicationConfig,
        PeerDiscovery discovery,
        ReplicationCoordinator replication,
        SystemStore systemStore,
        DocumentEngine engine,
        RegionProxyClient proxy,
        LiveDatabasePin pins,
        IHostApplicationLifetime lifetime,
        ILogger<StrongAuthority> logger,
        TimeProvider time,
        INatsConnection? nats = null)
    {
        _config = config;
        _discovery = discovery;
        _replication = replication;
        _systemStore = systemStore;
        _engine = engine;
        _proxy = proxy;
        pins.SetConsistencyChecker(_byEngineKey.ContainsKey);
        _logger = logger;
        _time = time;
        _startedAt = time.GetTimestamp();
        _peers = new StrongPeerClient(replicationConfig, time);
        _owners = nats is null
            ? null
            : new StrongOwners(nats, config.IsProduction || Environment.GetEnvironmentVariable("TS_NATS_REPLICAS") == "3" ? 3 : 1, time);
        _directory = Path.Combine(config.DataDirectory, "strong");
        _deleted = engine.AddDatabaseDeletedListener(deleted => _modes.TryRemove(deleted.DatabaseKey, out _));
        _stopping = lifetime.ApplicationStopping.Register(static state => ((StrongAuthority)state!).BeginStop(), this);
        engine.UseStrongCommits(this);
    }

    public int Order => 20;

    internal string Incarnation => _incarnation;

    internal bool AcceptsRoles => Volatile.Read(ref _isStopping) == 0 && !_replication.Retirement.Sealed && _replication.IsQueueNodeReady;

    private bool Alone => _owners is null && !_discovery.IsConfigured;

    public async ValueTask<StartupOutcome> InitializeServerAsync(CancellationToken cancellationToken)
    {
        try
        {
            Directory.CreateDirectory(_directory);
            var marker = Path.Combine(_directory, CleanMarker);
            var clean = File.Exists(marker);
            File.Delete(marker);
            _engine.NotePowerLosses(ReadPowerLosses(clean));
            foreach (var path in Directory.EnumerateFiles(_directory, "*" + LogSuffix))
            {
                var log = StrongLog.Open(path);
                if ((log.Entry ?? log.Next) is not { } entry)
                {
                    log.Delete();
                    continue;
                }

                var key = Path.GetFileNameWithoutExtension(path);
                var state = new StrongDatabase(key, SystemStore.ResolveEngineKey(entry.ProjectId, entry.DatabaseName), entry.ProjectId, entry.DatabaseId, entry.DatabaseName, entry.Region, entry.Epoch, entry.Region is null, _time.GetTimestamp())
                {
                    Log = log,
                    Entry = entry,
                    Index = log.LastIndex,
                };
                if (entry.Region is not null && await _systemStore.GetDatabaseByNameAsync(entry.ProjectId, entry.DatabaseName, cancellationToken) is DatabaseInfo known)
                {
                    state.DeliversQueues = IsHome(known, entry.Region);
                }

                _databases[key] = state;
                _byEngineKey[state.EngineKey] = state;
                _local[KeyOf(entry.ProjectId, entry.DatabaseId, null)] = state;
                _modes[state.EngineKey] = new KnownMode(true, entry.Epoch, entry.DatabaseId);
                if (!clean && _engine.DatabaseExists(state.EngineKey))
                {
                    if (await _engine.SkipOpLogSequenceAsync(state.EngineKey, PowerLossSequenceGap, 0, cancellationToken) is { } failure)
                    {
                        return new StartupFailed(nameof(StrongAuthority), failure.Detail);
                    }

                    if (await _engine.ReadLogLifeAsync(state.EngineKey, keep: true, cancellationToken) is StorageFailure unread)
                    {
                        return new StartupFailed(nameof(StrongAuthority), unread.Detail);
                    }
                }
            }

            LoadChanges();
            return new StartupReady();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return new StartupFailed(nameof(StrongAuthority), ex.Message);
        }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (!Alone)
        {
            _loop = Task.Run(() => RunAsync(_stop.Token), CancellationToken.None);
        }

        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        BeginStop();
        try
        {
            await _handingOff.WaitAsync(TimeSpan.FromSeconds(8), _time, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            LogHandoffUnfinished(_logger);
        }

        await _stop.CancelAsync().ConfigureAwait(false);
        if (_loop is { } loop)
        {
            try
            {
                await loop.WaitAsync(TimeSpan.FromSeconds(3), _time, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
            {
                LogHandoffUnfinished(_logger);
                return;
            }
        }

        try
        {
            foreach (var engineKey in _modes.Where(static mode => mode.Value.IsStrong).Select(static mode => mode.Key).Union(_databases.Values.Select(static state => state.EngineKey)))
            {
                _engine.FlushDatabaseToDisk(engineKey);
            }

            await File.WriteAllTextAsync(Path.Combine(_directory, CleanMarker), _incarnation, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogStoreFault(_logger, "stop", ex.Message);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _deleted.Dispose();
        _stopping.Dispose();
        _stop.Cancel();
        _stop.Dispose();
        _peers.Dispose();
        _recruits.Dispose();
        foreach (var state in _databases.Values)
        {
            state.Dispose();
        }
    }

    public bool IsKnownEventual(string databaseKey) =>
        _modes.TryGetValue(databaseKey, out var known) && !known.IsStrong && !IsChanging(databaseKey);

    public async ValueTask<bool?> IsStrongAsync(string databaseKey, CancellationToken cancellationToken)
    {
        if (IsChanging(databaseKey))
        {
            return true;
        }

        if (_modes.TryGetValue(databaseKey, out var known))
        {
            return known.IsStrong;
        }

        if (SplitEngineKey(databaseKey) is not { } split)
        {
            return false;
        }

        var found = await _systemStore.GetDatabaseByNameAsync(split.ProjectId, split.Name, cancellationToken).ConfigureAwait(false);
        return found switch
        {
            DatabaseInfo database => Note(database),
            SystemNotFound => false,
            SystemStorageError => null,
        };
    }

    internal bool Note(DatabaseInfo database)
    {
        var engineKey = SystemStore.ResolveEngineKey(database.ProjectId, database.Name);
        if (_modes.TryGetValue(engineKey, out var known) && string.Equals(known.DatabaseId, database.Id, StringComparison.Ordinal))
        {
            if (known.Epoch > database.ConsistencyEpoch || (known.Epoch == database.ConsistencyEpoch && known.IsStrong == database.IsStrong))
            {
                return known.IsStrong;
            }
        }

        _modes[engineKey] = new KnownMode(database.IsStrong, database.ConsistencyEpoch, database.Id);
        return database.IsStrong;
    }

    private bool IsOutdated(DatabaseInfo database) =>
        _modes.TryGetValue(SystemStore.ResolveEngineKey(database.ProjectId, database.Name), out var known)
        && known.Epoch > database.ConsistencyEpoch
        && string.Equals(known.DatabaseId, database.Id, StringComparison.Ordinal);

    private readonly record struct KnownMode(bool IsStrong, long Epoch, string DatabaseId);

    internal static string KeyOf(string projectId, string databaseId, string? region, long epoch = 0)
    {
        var name = region is null ? $"{projectId}:{databaseId}" : $"{projectId}:{databaseId}:{region}";
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(epoch == 0 ? name : string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{name}#{epoch}"))));
    }

    internal static string HomeRegion(DatabaseInfo database) =>
        database.Regions.Count == 0 ? string.Empty : database.Regions.Min(StringComparer.Ordinal)!.ToLowerInvariant();

    internal static bool IsHome(DatabaseInfo database, string? region) =>
        !database.IsRegional || string.Equals(HomeRegion(database), region, StringComparison.OrdinalIgnoreCase);

    internal bool DeliversQueuesHere(DatabaseInfo database) => IsHome(database, _config.Region);

    private string? ScopeOf(DatabaseInfo database) => database.IsRegional ? _config.Region.ToLowerInvariant() : null;

    internal StrongDatabase StateFor(DatabaseInfo database) => StateFor(database, ScopeOf(database));

    private StrongDatabase StateFor(DatabaseInfo database, string? region)
    {
        var key = KeyOf(database.ProjectId, database.Id, region, database.ConsistencyEpoch);
        IReadOnlyList<string> regions = region is null ? database.Regions : [region];
        if (_databases.TryGetValue(key, out var known))
        {
            known.Regions = regions;
            known.DeliversQueues = IsHome(database, region);
            return known;
        }

        var state = _databases.GetOrAdd(key, static (k, arg) => new StrongDatabase(
            k, SystemStore.ResolveEngineKey(arg.Database.ProjectId, arg.Database.Name), arg.Database.ProjectId, arg.Database.Id, arg.Database.Name,
            arg.Region, arg.Database.ConsistencyEpoch, IsHome(arg.Database, arg.Region), arg.Now),
            (Database: database, Region: region, Now: _time.GetTimestamp()));
        state.Regions = regions;
        if (string.Equals(region, ScopeOf(database), StringComparison.Ordinal) && !IsOutdated(database))
        {
            _byEngineKey[state.EngineKey] = state;
            _local[KeyOf(database.ProjectId, database.Id, null)] = state;
        }

        return state;
    }

    internal StrongDatabase? FindLocal(string queueKey) => _local.GetValueOrDefault(queueKey);

    internal StrongDatabase? Find(string key) => _databases.GetValueOrDefault(key);

    private StrongLog LogOf(StrongDatabase state)
    {
        if (state.Log is { } open)
        {
            return open;
        }

        Directory.CreateDirectory(_directory);
        return state.Log = StrongLog.Open(Path.Combine(_directory, state.Key + LogSuffix));
    }

    private bool IsMine(StrongOwner? entry) =>
        entry is not null
        && string.Equals(entry.Owner, _config.Node, StringComparison.Ordinal)
        && string.Equals(entry.Incarnation, _incarnation, StringComparison.Ordinal);

    private bool AllowsHere(StrongDatabase state) => DatabaseRegions.AllowsRegion(state.Regions ?? [], _config.Region);

    private void StepDown(StrongDatabase state, string reason, bool expected = false)
    {
        if (!state.Serving)
        {
            return;
        }

        state.Serving = false;
        state.Leased = false;
        state.Proven = false;
        if (expected || Volatile.Read(ref _isStopping) != 0 || _replication.Retirement.Sealed)
        {
            LogSteppedDownExpected(_logger, state.EngineKey, state.Mode, state.Entry?.Term ?? 0, reason);
        }
        else
        {
            LogSteppedDown(_logger, state.EngineKey, state.Mode, state.Entry?.Term ?? 0, reason);
        }
    }

    private void BeginStop()
    {
        if (Interlocked.Exchange(ref _isStopping, 1) == 0)
        {
            _handingOff = Task.Run(HandOffAllAsync);
        }
    }

    private static (string ProjectId, string Name)? SplitEngineKey(string databaseKey)
    {
        if (!databaseKey.StartsWith("p_", StringComparison.Ordinal))
        {
            return null;
        }

        var separator = databaseKey.IndexOf('_', 2);
        return separator > 2 && separator < databaseKey.Length - 1 ? (databaseKey[2..separator], databaseKey[(separator + 1)..]) : null;
    }

    [LoggerMessage(7666, LogLevel.Information, "Database {DatabaseKey} ({Mode}) is served here at term {Term} with backup {Backup}")]
    private static partial void LogServing(ILogger logger, string databaseKey, string mode, long term, string backup);

    [LoggerMessage(7660, LogLevel.Information, "Database {DatabaseKey} ({Mode}) stopped being served here at term {Term}: {Reason}")]
    private static partial void LogSteppedDownExpected(ILogger logger, string databaseKey, string mode, long term, string reason);

    [LoggerMessage(7661, LogLevel.Warning, "Database {DatabaseKey} ({Mode}) stopped being served here at term {Term}: {Reason}")]
    private static partial void LogSteppedDown(ILogger logger, string databaseKey, string mode, long term, string reason);

    [LoggerMessage(7664, LogLevel.Warning, "Database {DatabaseKey} ({Mode}) could not be taken over: {Reason}")]
    private static partial void LogTakeOverFailed(ILogger logger, string databaseKey, string mode, string reason);

    [LoggerMessage(7665, LogLevel.Information, "Database {DatabaseKey} ({Mode}) takeover yielded to {Owner} at term {Term}")]
    private static partial void LogTakeOverYielded(ILogger logger, string databaseKey, string mode, string owner, long term);

    [LoggerMessage(7667, LogLevel.Warning, "Strong consistency storage failed during {Step}: {Reason}")]
    private static partial void LogStoreFault(ILogger logger, string step, string reason);

    [LoggerMessage(7668, LogLevel.Warning, "Some regional or strong databases were not handed to another server before this one stopped")]
    private static partial void LogHandoffUnfinished(ILogger logger);

    [LoggerMessage(7669, LogLevel.Error, "Strong consistency maintenance failed for {DatabaseKey}")]
    private static partial void LogTickFailed(ILogger logger, string databaseKey, Exception exception);
}
