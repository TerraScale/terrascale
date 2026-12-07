using TerraScale.Engine;
using TerraScale.Server.Features.Projects.Members;

namespace TerraScale.Server.Infrastructure;

public sealed record CachedApiKey(
    string KeyId,
    string ProjectId,
    string Name,
    ApiKeyScopes Scopes,
    string? Prefix,
    DateTimeOffset? ExpiresAt,
    DateTimeOffset? LastUsedAt);

public sealed record CachedSession(string SessionId, string UserId, string Email, string Name, DateTimeOffset ExpiresAt);

public readonly record struct UnknownApiKey(string Reason);

public readonly record struct UnknownSession(string Reason);

public readonly record struct CredentialNotCached;

public readonly union KnownCredential(CachedApiKey, CachedSession);

public readonly union CredentialProbe(CachedApiKey, CachedSession, UnknownApiKey, UnknownSession, CredentialNotCached);

public sealed partial class AuthCache : IDisposable
{
    public static readonly TimeSpan MaxEntryAge = TimeSpan.FromSeconds(30);

    private const int MaxCredentials = 20_000;
    private const int MaxUnknownCredentials = 10_000;
    private const int MaxProjects = 10_000;
    private const int MaxDatabases = 20_000;
    private const int MaxMemberships = 20_000;

    private readonly TimeProvider _timeProvider;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, string> _sessionHashes = new(StringComparer.Ordinal);
    private readonly BoundedMap<string, KnownCredential> _credentials;
    private readonly BoundedMap<string, UnknownApiKey> _unknownKeys = new(MaxUnknownCredentials, StringComparer.Ordinal);
    private readonly BoundedMap<string, UnknownSession> _unknownSessions = new(MaxUnknownCredentials, StringComparer.Ordinal);
    private readonly BoundedMap<string, ProjectInfo> _projects = new(MaxProjects, StringComparer.Ordinal);
    private readonly BoundedMap<(string ProjectId, string Name), DatabaseInfo> _databases = new(MaxDatabases, EqualityComparer<(string, string)>.Default);
    private readonly BoundedMap<(string ProjectId, string UserId), ProjectMembership> _memberships = new(MaxMemberships, EqualityComparer<(string, string)>.Default);
    private readonly IDisposable[] _subscriptions;
    private long _generation;

    public AuthCache(DocumentEngine engine, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(timeProvider);
        _timeProvider = timeProvider;
        _credentials = new(MaxCredentials, StringComparer.Ordinal, ForgetSessionHash);
        _subscriptions =
        [
            engine.AddLocalCommitListener(OnCommitted),
            engine.AddRemoteApplyListener(OnCommitted),
            engine.AddDatabaseRestoredListener(OnRestored),
            engine.AddDatabaseDeletedListener(OnDeleted),
        ];
    }

    public long Generation => Volatile.Read(ref _generation);

    public CredentialProbe FindCredential(string tokenHash)
    {
        var now = _timeProvider.GetTimestamp();
        lock (_gate)
        {
            if (_credentials.TryGet(tokenHash, now, _timeProvider, out var known))
            {
                return known switch
                {
                    CachedApiKey key => key,
                    CachedSession session => session,
                };
            }

            if (_unknownKeys.TryGet(tokenHash, now, _timeProvider, out var unknownKey))
            {
                return unknownKey;
            }

            return _unknownSessions.TryGet(tokenHash, now, _timeProvider, out var unknownSession)
                ? unknownSession
                : new CredentialNotCached();
        }
    }

    public CachedApiKey RememberCredential(string tokenHash, CachedApiKey key, long generation)
    {
        ArgumentNullException.ThrowIfNull(key);
        Remember<string, KnownCredential>(_credentials, tokenHash, key, generation);
        return key;
    }

    public CachedSession RememberCredential(string tokenHash, CachedSession session, long generation)
    {
        ArgumentNullException.ThrowIfNull(session);
        var now = _timeProvider.GetTimestamp();
        lock (_gate)
        {
            if (generation == _generation)
            {
                _credentials.Set(tokenHash, session, now, _timeProvider);
                _sessionHashes[session.SessionId] = tokenHash;
            }
        }

        return session;
    }

    public UnknownApiKey RememberCredential(string tokenHash, UnknownApiKey unknown, long generation)
    {
        Remember(_unknownKeys, tokenHash, unknown, generation);
        return unknown;
    }

    public UnknownSession RememberCredential(string tokenHash, UnknownSession unknown, long generation)
    {
        Remember(_unknownSessions, tokenHash, unknown, generation);
        return unknown;
    }

    public ProjectInfo? FindProject(string projectId)
    {
        var now = _timeProvider.GetTimestamp();
        lock (_gate)
        {
            return _projects.TryGet(projectId, now, _timeProvider, out var project) ? project : null;
        }
    }

    public ProjectInfo RememberProject(ProjectInfo project, long generation)
    {
        ArgumentNullException.ThrowIfNull(project);
        Remember(_projects, project.Id, project, generation);
        return project;
    }

    public DatabaseInfo? FindDatabase(string projectId, string name)
    {
        var now = _timeProvider.GetTimestamp();
        lock (_gate)
        {
            return _databases.TryGet((projectId, name), now, _timeProvider, out var database) ? database : null;
        }
    }

    public DatabaseInfo RememberDatabase(DatabaseInfo database, long generation)
    {
        ArgumentNullException.ThrowIfNull(database);
        Remember(_databases, (database.ProjectId, database.Name), database, generation);
        return database;
    }

    public ProjectMembership? FindMembership(string projectId, string userId)
    {
        var now = _timeProvider.GetTimestamp();
        lock (_gate)
        {
            return _memberships.TryGet((projectId, userId), now, _timeProvider, out var membership) ? membership : null;
        }
    }

    public ProjectMembership RememberMembership(ProjectMembership membership, long generation)
    {
        ArgumentNullException.ThrowIfNull(membership);
        Remember(_memberships, (membership.ProjectId, membership.UserId), membership, generation);
        return membership;
    }

    public void Dispose()
    {
        foreach (var subscription in _subscriptions)
        {
            subscription.Dispose();
        }
    }

    private void Remember<TKey, TValue>(BoundedMap<TKey, TValue> map, TKey key, TValue value, long generation)
        where TKey : notnull
    {
        var now = _timeProvider.GetTimestamp();
        lock (_gate)
        {
            if (generation == _generation)
            {
                map.Set(key, value, now, _timeProvider);
            }
        }
    }

    private void ForgetSessionHash(string tokenHash, KnownCredential credential)
    {
        if (credential is CachedSession session
            && _sessionHashes.TryGetValue(session.SessionId, out var indexed)
            && string.Equals(indexed, tokenHash, StringComparison.Ordinal))
        {
            _sessionHashes.Remove(session.SessionId);
        }
    }

    private sealed class BoundedMap<TKey, TValue>(int capacity, IEqualityComparer<TKey> comparer, Action<TKey, TValue>? evicted = null)
        where TKey : notnull
    {
        private readonly Dictionary<TKey, (TValue Value, long Stamp)> _items = new(comparer);

        public bool TryGet(TKey key, long now, TimeProvider timeProvider, out TValue value)
        {
            if (_items.TryGetValue(key, out var entry) && timeProvider.GetElapsedTime(entry.Stamp, now) < MaxEntryAge)
            {
                value = entry.Value;
                return true;
            }

            value = default!;
            return false;
        }

        public bool Set(TKey key, TValue value, long now, TimeProvider timeProvider)
        {
            if (_items.Count >= capacity && !_items.ContainsKey(key))
            {
                foreach (var stale in _items.Where(item => timeProvider.GetElapsedTime(item.Value.Stamp, now) >= MaxEntryAge).Select(static item => item.Key).ToArray())
                {
                    Remove(stale);
                }

                if (_items.Count >= capacity)
                {
                    Clear();
                }
            }

            if (_items.Remove(key, out var replaced))
            {
                evicted?.Invoke(key, replaced.Value);
            }

            _items[key] = (value, now);
            return true;
        }

        public void Remove(TKey key)
        {
            if (_items.Remove(key, out var removed))
            {
                evicted?.Invoke(key, removed.Value);
            }
        }

        public void Clear()
        {
            if (evicted is { } notify)
            {
                foreach (var item in _items)
                {
                    notify(item.Key, item.Value.Value);
                }
            }

            _items.Clear();
        }
    }
}
