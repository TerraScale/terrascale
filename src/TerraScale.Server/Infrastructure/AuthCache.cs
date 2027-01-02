using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using TerraScale.Engine;
using TerraScale.Server.Features.Projects.Members;

namespace TerraScale.Server.Infrastructure;

internal readonly record struct AuthTokenDigest(ulong Lo, ulong Hi)
{
    private static readonly ulong Key0;
    private static readonly ulong Key1;

    static AuthTokenDigest()
    {
        Span<byte> seed = stackalloc byte[16];
        RandomNumberGenerator.Fill(seed);
        Key0 = BinaryPrimitives.ReadUInt64LittleEndian(seed[..8]);
        Key1 = BinaryPrimitives.ReadUInt64LittleEndian(seed[8..16]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static AuthTokenDigest Compute(ReadOnlySpan<char> token) =>
        ComputeBytes(MemoryMarshal.AsBytes(token));

    public static AuthTokenDigest ComputeBytes(ReadOnlySpan<byte> data)
    {
        var v0 = 0x736f6d6570736575UL ^ Key0;
        var v1 = 0x646f72616e646f6dUL ^ Key1 ^ 0xeeUL;
        var v2 = 0x6c7967656e657261UL ^ Key0;
        var v3 = 0x7465646279746573UL ^ Key1;

        var len = data.Length;
        var blocks = len & ~7;
        for (var i = 0; i < blocks; i += 8)
        {
            var m = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(i, 8));
            v3 ^= m;
            SipRound(ref v0, ref v1, ref v2, ref v3);
            SipRound(ref v0, ref v1, ref v2, ref v3);
            v0 ^= m;
        }

        var b = (ulong)(uint)len << 56;
        var tail = data[blocks..];
        switch (len & 7)
        {
            case 7:
                b |= (ulong)tail[6] << 48;
                goto case 6;
            case 6:
                b |= (ulong)tail[5] << 40;
                goto case 5;
            case 5:
                b |= (ulong)tail[4] << 32;
                goto case 4;
            case 4:
                b |= (ulong)tail[3] << 24;
                goto case 3;
            case 3:
                b |= (ulong)tail[2] << 16;
                goto case 2;
            case 2:
                b |= (ulong)tail[1] << 8;
                goto case 1;
            case 1:
                b |= tail[0];
                break;
        }

        v3 ^= b;
        SipRound(ref v0, ref v1, ref v2, ref v3);
        SipRound(ref v0, ref v1, ref v2, ref v3);
        v0 ^= b;

        v2 ^= 0xeeUL;
        SipRound(ref v0, ref v1, ref v2, ref v3);
        SipRound(ref v0, ref v1, ref v2, ref v3);
        SipRound(ref v0, ref v1, ref v2, ref v3);
        SipRound(ref v0, ref v1, ref v2, ref v3);
        var lo = v0 ^ v1 ^ v2 ^ v3;

        v1 ^= 0xddUL;
        SipRound(ref v0, ref v1, ref v2, ref v3);
        SipRound(ref v0, ref v1, ref v2, ref v3);
        SipRound(ref v0, ref v1, ref v2, ref v3);
        SipRound(ref v0, ref v1, ref v2, ref v3);
        var hi = v0 ^ v1 ^ v2 ^ v3;

        return new AuthTokenDigest(lo, hi);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SipRound(ref ulong v0, ref ulong v1, ref ulong v2, ref ulong v3)
    {
        v0 += v1;
        v1 = BitOperations.RotateLeft(v1, 13);
        v1 ^= v0;
        v0 = BitOperations.RotateLeft(v0, 32);
        v2 += v3;
        v3 = BitOperations.RotateLeft(v3, 16);
        v3 ^= v2;
        v0 += v3;
        v3 = BitOperations.RotateLeft(v3, 21);
        v3 ^= v0;
        v2 += v1;
        v1 = BitOperations.RotateLeft(v1, 17);
        v1 ^= v2;
        v2 = BitOperations.RotateLeft(v2, 32);
    }

    public override int GetHashCode() => unchecked((int)Lo ^ (int)(Lo >> 32));
}

public sealed record CachedApiKey(
    string KeyId,
    string ProjectId,
    string Name,
    ApiKeyScopes Scopes,
    string? Prefix,
    DateTimeOffset? ExpiresAt,
    DateTimeOffset? LastUsedAt,
    ApiKeyTenantAccess? Tenants = null,
    bool ProjectDatabases = true,
    byte[]? TokenKey = null)
{
    internal AuthenticatedApiKey Identity { get; } = new(KeyId, ProjectId, Name, Scopes, Prefix)
    {
        Tenants = Tenants,
        ProjectDatabases = ProjectDatabases,
    };
}

public sealed record TokenSigner(CachedApiKey Key, bool Active);

public sealed record CachedSession(string SessionId, string UserId, string Email, string Name, DateTimeOffset ExpiresAt)
{
    public DateTimeOffset? CreatedAt { get; init; }

    public bool? EmailVerified { get; init; }
}

public sealed record CachedReadKey(
    string ProjectId,
    ApiKeyScopes Scopes,
    DateTimeOffset? ExpiresAt,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    bool Active,
    ApiKeyTenantAccess? Tenants = null);

public readonly record struct UnknownApiKey(string Reason)
{
    public string Code { get => field ?? "unauthorized"; init; }
}

public readonly record struct TenantTokenCutoff(long NotBefore);

public readonly record struct UnknownSession(string Reason);

public readonly record struct CredentialNotCached;

public readonly record struct AuthCacheEpoch(long All, long Sessions, long UnknownSessions, long UnknownKeys)
{
    public long Tenants { get; init; }

    public long Users { get; init; }
}

public readonly union KnownCredential(CachedApiKey, CachedSession);

public readonly union CredentialProbe(CachedApiKey, CachedSession, UnknownApiKey, UnknownSession, CredentialNotCached);

public sealed partial class AuthCache : IDisposable
{
    public static readonly TimeSpan MaxEntryAge = TimeSpan.FromMinutes(5);

    private const int MaxCredentials = 20_000;
    private const int MaxUnknownCredentials = 10_000;
    private const int MaxProjects = 10_000;
    private const int MaxDatabases = 20_000;
    private const int MaxMemberships = 20_000;
    private const int MaxTenants = 20_000;
    private const int MaxUsers = 20_000;

    private readonly record struct FastCredentialEntry(KnownCredential Credential, long Stamp, long Generation, long SessionGeneration);

    private readonly TimeProvider _timeProvider;
    private readonly long _maxAgeTimestamps;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, string> _sessionHashes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _userSessionHashes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, AuthTokenDigest> _hashToFastDigest = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<AuthTokenDigest, FastCredentialEntry> _fastCredentials = new();
    private readonly BoundedMap<string, KnownCredential> _credentials;
    private readonly BoundedMap<string, UnknownApiKey> _unknownKeys = new(MaxUnknownCredentials, StringComparer.Ordinal);
    private readonly BoundedMap<string, UnknownSession> _unknownSessions = new(MaxUnknownCredentials, StringComparer.Ordinal);
    private readonly BoundedMap<string, ProjectInfo> _projects = new(MaxProjects, StringComparer.Ordinal);
    private readonly BoundedMap<(string ProjectId, string Name), DatabaseInfo> _databases = new(MaxDatabases, EqualityComparer<(string, string)>.Default);
    private readonly BoundedMap<(string ProjectId, string UserId), ProjectMembership> _memberships = new(MaxMemberships, EqualityComparer<(string, string)>.Default);
    private readonly BoundedMap<string, TenantInfo> _tenants = new(MaxTenants, StringComparer.Ordinal);
    private readonly BoundedMap<string, UserInfo> _users = new(MaxUsers, StringComparer.Ordinal);
    private readonly BoundedMap<string, CachedReadKey> _readKeys = new(MaxCredentials, StringComparer.Ordinal);
    private readonly BoundedMap<string, TokenSigner> _tokenSigners = new(MaxCredentials, StringComparer.Ordinal);
    private readonly BoundedMap<string, TenantTokenCutoff> _tenantCutoffs = new(MaxTenants, StringComparer.Ordinal);
    private readonly Lock _invalidationListenersGate = new();
    private readonly List<Action<string?>> _invalidationListeners = [];
    private readonly IDisposable[] _subscriptions;
    private long _generation;
    private long _sessionGeneration;
    private long _unknownSessionGeneration;
    private long _unknownKeyGeneration;
    private long _tenantGeneration;
    private long _userGeneration;

    public AuthCache(DocumentEngine engine, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(timeProvider);
        _timeProvider = timeProvider;
        _maxAgeTimestamps = checked(timeProvider.TimestampFrequency * (MaxEntryAge.Ticks / TimeSpan.TicksPerSecond));
        _credentials = new(MaxCredentials, StringComparer.Ordinal, OnCredentialEvicted);
        _subscriptions =
        [
            engine.AddLocalCommitListener(batch => OnCommitted(batch, remote: false)),
            engine.AddRemoteApplyListener(batch => OnCommitted(batch, remote: true)),
            engine.AddDatabaseRestoredListener(OnRestored),
            engine.AddDatabaseDeletedListener(OnDeleted),
        ];
    }

    public AuthCacheEpoch Epoch => new(
        Volatile.Read(ref _generation),
        Volatile.Read(ref _sessionGeneration),
        Volatile.Read(ref _unknownSessionGeneration),
        Volatile.Read(ref _unknownKeyGeneration))
    {
        Tenants = Volatile.Read(ref _tenantGeneration),
        Users = Volatile.Read(ref _userGeneration),
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal CredentialProbe FindFastCredential(in AuthTokenDigest digest)
    {
        if (_fastCredentials.TryGetValue(digest, out var entry)
            && entry.Generation == Volatile.Read(ref _generation)
            && (entry.Credential is not CachedSession || entry.SessionGeneration == Volatile.Read(ref _sessionGeneration))
            && _timeProvider.GetTimestamp() - entry.Stamp < _maxAgeTimestamps)
        {
            return entry.Credential switch
            {
                CachedApiKey key => key,
                CachedSession session => session,
            };
        }

        return new CredentialNotCached();
    }

    internal void RememberFastCredential(in AuthTokenDigest digest, string tokenHash, KnownCredential credential, AuthCacheEpoch epoch)
    {
        var now = _timeProvider.GetTimestamp();
        lock (_gate)
        {
            if (epoch.All != _generation || (credential is CachedSession && epoch.Sessions != _sessionGeneration))
            {
                return;
            }

            if (_fastCredentials.Count >= MaxCredentials)
            {
                _fastCredentials.Clear();
                _hashToFastDigest.Clear();
            }

            _fastCredentials[digest] = new FastCredentialEntry(credential, now, _generation, _sessionGeneration);
            _hashToFastDigest[tokenHash] = digest;
        }
    }

    public CredentialProbe FindCredential(string tokenHash)
    {
        var now = _timeProvider.GetTimestamp();
        if (_credentials.TryGet(tokenHash, now, _maxAgeTimestamps, out var known))
        {
            return known switch
            {
                CachedApiKey key => key,
                CachedSession session => session,
            };
        }

        if (_unknownKeys.TryGet(tokenHash, now, _maxAgeTimestamps, out var unknownKey))
        {
            return unknownKey;
        }

        return _unknownSessions.TryGet(tokenHash, now, _maxAgeTimestamps, out var unknownSession)
            ? unknownSession
            : new CredentialNotCached();
    }

    public CachedApiKey RememberCredential(string tokenHash, CachedApiKey key, AuthCacheEpoch epoch)
    {
        ArgumentNullException.ThrowIfNull(key);
        Remember<string, KnownCredential>(_credentials, tokenHash, key, epoch);
        return key;
    }

    public CachedSession RememberCredential(string tokenHash, CachedSession session, AuthCacheEpoch epoch)
    {
        ArgumentNullException.ThrowIfNull(session);
        var now = _timeProvider.GetTimestamp();
        lock (_gate)
        {
            if (epoch.All == _generation && epoch.Sessions == _sessionGeneration)
            {
                _credentials.Set(tokenHash, session, now);
                _sessionHashes[session.SessionId] = tokenHash;
                if (!_userSessionHashes.TryGetValue(session.UserId, out var hashes))
                {
                    hashes = new HashSet<string>(StringComparer.Ordinal);
                    _userSessionHashes[session.UserId] = hashes;
                }

                hashes.Add(tokenHash);
            }
        }

        return session;
    }

    public UnknownApiKey RememberCredential(string tokenHash, UnknownApiKey unknown, AuthCacheEpoch epoch)
    {
        var now = _timeProvider.GetTimestamp();
        lock (_gate)
        {
            if (epoch.All == _generation && epoch.UnknownKeys == _unknownKeyGeneration)
            {
                _unknownKeys.Set(tokenHash, unknown, now);
            }
        }

        return unknown;
    }

    public UnknownSession RememberCredential(string tokenHash, UnknownSession unknown, AuthCacheEpoch epoch)
    {
        var now = _timeProvider.GetTimestamp();
        lock (_gate)
        {
            if (epoch.All == _generation && epoch.UnknownSessions == _unknownSessionGeneration)
            {
                _unknownSessions.Set(tokenHash, unknown, now);
            }
        }

        return unknown;
    }

    public void ForgetUnknownCredential(string tokenHash)
    {
        lock (_gate)
        {
            _unknownKeys.Remove(tokenHash);
            _unknownKeyGeneration++;
            _unknownSessions.Remove(tokenHash);
            _unknownSessionGeneration++;
        }
    }

    public ProjectInfo? FindProject(string projectId)
    {
        var now = _timeProvider.GetTimestamp();
        return _projects.TryGet(projectId, now, _maxAgeTimestamps, out var project) ? project : null;
    }

    public ProjectInfo RememberProject(ProjectInfo project, AuthCacheEpoch epoch)
    {
        ArgumentNullException.ThrowIfNull(project);
        Remember(_projects, project.Id, project, epoch);
        return project;
    }

    public DatabaseInfo? FindDatabase(string projectId, string name)
    {
        var now = _timeProvider.GetTimestamp();
        return _databases.TryGet((projectId, name), now, _maxAgeTimestamps, out var database) ? database : null;
    }

    public DatabaseInfo RememberDatabase(DatabaseInfo database, AuthCacheEpoch epoch)
    {
        ArgumentNullException.ThrowIfNull(database);
        Remember(_databases, (database.ProjectId, database.Name), database, epoch);
        return database;
    }

    public ProjectMembership? FindMembership(string projectId, string userId)
    {
        var now = _timeProvider.GetTimestamp();
        return _memberships.TryGet((projectId, userId), now, _maxAgeTimestamps, out var membership) ? membership : null;
    }

    public ProjectMembership RememberMembership(ProjectMembership membership, AuthCacheEpoch epoch)
    {
        ArgumentNullException.ThrowIfNull(membership);
        Remember(_memberships, (membership.ProjectId, membership.UserId), membership, epoch);
        return membership;
    }

    public TenantInfo? FindTenant(string projectId, string tenantId)
    {
        var now = _timeProvider.GetTimestamp();
        return _tenants.TryGet(tenantId, now, _maxAgeTimestamps, out var tenant)
            && string.Equals(tenant.ProjectId, projectId, StringComparison.Ordinal)
                ? tenant
                : null;
    }

    public TenantInfo RememberTenant(TenantInfo tenant, AuthCacheEpoch epoch)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        var now = _timeProvider.GetTimestamp();
        lock (_gate)
        {
            if (epoch.All == _generation && epoch.Tenants == _tenantGeneration)
            {
                _tenants.Set(tenant.Id, tenant, now);
            }
        }

        return tenant;
    }

    public UserInfo? FindUser(string userId)
    {
        var now = _timeProvider.GetTimestamp();
        return _users.TryGet(userId, now, _maxAgeTimestamps, out var user) ? user : null;
    }

    public UserInfo RememberUser(UserInfo user, AuthCacheEpoch epoch)
    {
        ArgumentNullException.ThrowIfNull(user);
        var now = _timeProvider.GetTimestamp();
        lock (_gate)
        {
            if (epoch.All == _generation && epoch.Users == _userGeneration)
            {
                _users.Set(user.Id, user, now);
            }
        }

        return user;
    }

    public CachedReadKey? FindReadKey(string keyId)
    {
        var now = _timeProvider.GetTimestamp();
        return _readKeys.TryGet(keyId, now, _maxAgeTimestamps, out var state) ? state : null;
    }

    public TokenSigner? FindTokenSigner(string keyId)
    {
        var now = _timeProvider.GetTimestamp();
        return _tokenSigners.TryGet(keyId, now, _maxAgeTimestamps, out var signer) ? signer : null;
    }

    public TenantTokenCutoff? FindTenantCutoff(string tenantId)
    {
        var now = _timeProvider.GetTimestamp();
        return _tenantCutoffs.TryGet(tenantId, now, _maxAgeTimestamps, out var cutoff) ? cutoff : null;
    }

    public TenantTokenCutoff RememberTenantCutoff(string tenantId, TenantTokenCutoff cutoff, AuthCacheEpoch epoch)
    {
        Remember(_tenantCutoffs, tenantId, cutoff, epoch);
        return cutoff;
    }

    public TokenSigner RememberTokenSigner(string keyId, TokenSigner signer, AuthCacheEpoch epoch)
    {
        Remember(_tokenSigners, keyId, signer, epoch);
        return signer;
    }

    public CachedReadKey RememberReadKey(string keyId, CachedReadKey state, AuthCacheEpoch epoch)
    {
        ArgumentNullException.ThrowIfNull(state);
        Remember(_readKeys, keyId, state, epoch);
        return state;
    }

    public IDisposable OnReadTokenInvalidated(Action<string?> listener)
    {
        ArgumentNullException.ThrowIfNull(listener);
        lock (_invalidationListenersGate)
        {
            _invalidationListeners.Add(listener);
        }

        return new ListenerRegistration(this, listener);
    }

    private void NotifyReadTokenInvalidated(string? callerId)
    {
        Action<string?>[]? snapshot = null;
        lock (_invalidationListenersGate)
        {
            if (_invalidationListeners.Count > 0)
            {
                snapshot = [.. _invalidationListeners];
            }
        }

        if (snapshot is null)
        {
            return;
        }

        for (var i = 0; i < snapshot.Length; i++)
        {
            snapshot[i](callerId);
        }
    }

    private sealed class ListenerRegistration(AuthCache owner, Action<string?> listener) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            lock (owner._invalidationListenersGate)
            {
                owner._invalidationListeners.Remove(listener);
            }
        }
    }

    public void Dispose()
    {
        foreach (var subscription in _subscriptions)
        {
            subscription.Dispose();
        }
    }

    private void Remember<TKey, TValue>(BoundedMap<TKey, TValue> map, TKey key, TValue value, AuthCacheEpoch epoch)
        where TKey : notnull
    {
        var now = _timeProvider.GetTimestamp();
        lock (_gate)
        {
            if (epoch.All == _generation)
            {
                map.Set(key, value, now);
            }
        }
    }

    private void OnCredentialEvicted(string tokenHash, KnownCredential credential)
    {
        if (_hashToFastDigest.Remove(tokenHash, out var digest))
        {
            _fastCredentials.TryRemove(digest, out _);
        }

        ForgetSessionHash(tokenHash, credential);
    }

    private void ForgetSessionHash(string tokenHash, KnownCredential credential)
    {
        if (credential is not CachedSession session)
        {
            return;
        }

        if (_sessionHashes.TryGetValue(session.SessionId, out var indexed) && string.Equals(indexed, tokenHash, StringComparison.Ordinal))
        {
            _sessionHashes.Remove(session.SessionId);
        }

        if (_userSessionHashes.TryGetValue(session.UserId, out var hashes) && hashes.Remove(tokenHash) && hashes.Count == 0)
        {
            _userSessionHashes.Remove(session.UserId);
        }
    }
}
