using TerraScale.Engine;
using TerraScale.Engine.Query;

namespace TerraScale.Server.Features.UserPools;

public sealed partial class UserPools
{
    private const long RefreshGraceMilliseconds = 30_000;
    private const long FreshMilliseconds = 15 * 60_000;

    private static readonly PoolError InvalidSession = new(401, "invalid_session", "The session has ended or the token is not valid. Sign in again.");
    private static readonly PoolError NotFresh = new(403, "reauthentication_required", "Sign in again to do this. The last sign-in of this session is more than 15 minutes old.");

    private readonly record struct PoolAccess(StoredDocument User, StoredDocument Session);

    private delegate ValueTask<PoolError?> PrepareSignIn(StoredDocument user, PoolWrites writes, Dictionary<string, object?> changes);

    public ValueTask<PoolResult<PoolSessionTokens>> RefreshAsync(PoolContext pool, PoolRefreshRequest request, CancellationToken cancellationToken) =>
        RetryAsync<PoolSessionTokens>(async () =>
        {
            ArgumentNullException.ThrowIfNull(request);
            if (PoolTokens.ReadRefresh(request.RefreshToken) is not { } token)
            {
                return InvalidSession;
            }

            var loaded = await LoadAsync(pool, cancellationToken);
            if (loaded is not PoolState state)
            {
                return Fail(loaded);
            }

            var found = await _storage.GetAsync(pool.Key, PoolSchema.Sessions, token.SessionId, cancellationToken);
            if (found is not StoredDocument session)
            {
                return Fail(found, InvalidSession);
            }

            var now = Now();
            var generation = session.Number("generation") ?? 0;
            if (!PoolTokens.Proves(state.Secrets, token, session.Text("nonce") ?? string.Empty) || token.Generation > generation || !IsLive(session, now))
            {
                return InvalidSession;
            }

            var owner = await _storage.GetAsync(pool.Key, PoolSchema.Users, session.Text("user_id") ?? string.Empty, cancellationToken);
            if (owner is not StoredDocument user || user.Number("disabled_at") is not null)
            {
                return Fail(owner, InvalidSession) is { Status: >= 500 } unread ? unread : InvalidSession;
            }

            if (token.Generation < generation)
            {
                if (token.Generation == generation - 1 && now - session.Number("rotated_at") < RefreshGraceMilliseconds)
                {
                    return Tokens(state, user, session, generation, session.Number("idle_until") ?? now);
                }

                var reused = new PoolWrites().Revoke(session, "refresh_token_reused");
                Record(reused, "session.refresh_token_reused", user.Id, session.Id, Clean(request.Client));
                return await CommitAsync(pool, reused, cancellationToken) switch
                {
                    PoolDone => InvalidSession,
                    PoolError error => error,
                };
            }

            var idleUntil = Math.Min(now + state.Settings.SessionIdleSeconds * 1000L, session.Number("expires_at") ?? now);
            var writes = new PoolWrites().Update(PoolSchema.Sessions, session, new()
            {
                ["generation"] = generation + 1,
                ["rotated_at"] = now,
                ["used_at"] = now,
                ["idle_until"] = idleUntil,
                ["client"] = Clean(request.Client) ?? session.Read<PoolClient>("client"),
            });
            return await _storage.CommitAsync(pool.Key, writes) switch
            {
                PoolDone => Tokens(state, user, session, generation + 1, idleUntil),
                PoolError error => error,
            };
        });

    public async ValueTask<PoolResult<PoolVerifiedSession>> VerifySessionAsync(PoolContext pool, string accessToken, CancellationToken cancellationToken)
    {
        var loaded = await LoadAsync(pool, cancellationToken);
        if (loaded is not PoolState state)
        {
            return Fail(loaded);
        }

        return await AccessAsync(state, accessToken, fresh: false, cancellationToken) switch
        {
            PoolAccess access => new PoolVerifiedSession(ToUser(access.User), ToSession(access.Session)),
            PoolError error => error,
        };
    }

    public ValueTask<PoolResult<PoolRevoked>> SignOutAsync(PoolContext pool, PoolSignOutRequest request, CancellationToken cancellationToken) =>
        RetryAsync<PoolRevoked>(async () =>
        {
            ArgumentNullException.ThrowIfNull(request);
            if (PoolTokens.ReadRefresh(request.RefreshToken) is not { } token)
            {
                return new PoolRevoked(0);
            }

            var loaded = await LoadAsync(pool, cancellationToken);
            if (loaded is not PoolState state)
            {
                return Fail(loaded);
            }

            return await _storage.GetAsync(pool.Key, PoolSchema.Sessions, token.SessionId, cancellationToken) switch
            {
                StoredDocument session when PoolTokens.Proves(state.Secrets, token, session.Text("nonce") ?? string.Empty) =>
                    await EndAsync(pool, session, "signed_out", cancellationToken),
                StoredDocument or PoolMissing => new PoolRevoked(0),
                PoolError error => error,
            };
        });

    public async ValueTask<PoolResult<PoolSessionList>> ListSessionsAsync(PoolContext pool, string userId, CancellationToken cancellationToken)
    {
        var found = await _storage.GetAsync(pool.Key, PoolSchema.Users, userId, cancellationToken);
        if (found is not StoredDocument)
        {
            return Fail(found, UserMissing);
        }

        var now = Now();
        return await SessionsOfAsync(pool, userId, cancellationToken) switch
        {
            QueryResponse page => new PoolSessionList([.. page.Items.Where(session => IsLive(session, now)).Select(ToSession)]),
            PoolError error => error,
        };
    }

    public ValueTask<PoolResult<PoolRevoked>> RevokeSessionAsync(PoolContext pool, string sessionId, CancellationToken cancellationToken) =>
        RetryAsync<PoolRevoked>(async () =>
            await _storage.GetAsync(pool.Key, PoolSchema.Sessions, sessionId, cancellationToken) switch
            {
                StoredDocument session => await EndAsync(pool, session, "revoked", cancellationToken),
                PoolMissing => new PoolRevoked(0),
                PoolError error => error,
            });

    public ValueTask<PoolResult<PoolRevoked>> RevokeUserSessionsAsync(PoolContext pool, string userId, CancellationToken cancellationToken) =>
        RetryAsync<PoolRevoked>(async () =>
        {
            var found = await _storage.GetAsync(pool.Key, PoolSchema.Users, userId, cancellationToken);
            if (found is not StoredDocument user)
            {
                return Fail(found, UserMissing);
            }

            return await EndAllAsync(pool, user, "revoked", null, cancellationToken);
        });

    private async ValueTask<PoolResult<PoolRevoked>> EndAllAsync(PoolContext pool, StoredDocument user, string reason, string? except, CancellationToken cancellationToken)
    {
        var writes = new PoolWrites().Update(PoolSchema.Users, user, new() { ["sessions_ended_at"] = Now(), ["email_pending"] = null });
        if ((await RevokeSessionsAsync(pool, writes, user.Id, reason, except, cancellationToken)
            ?? await DropTokensAsync(pool, writes, user.Id, cancellationToken)) is { } unread)
        {
            return unread;
        }

        var count = writes.Revoked.Count;
        Record(writes, "user.sessions_revoked", user.Id, except);
        return await CommitAsync(pool, writes, cancellationToken) switch
        {
            PoolDone => new PoolRevoked(count),
            PoolError error => error,
        };
    }

    private async ValueTask<PoolResult<PoolRevoked>> EndAsync(PoolContext pool, StoredDocument session, string reason, CancellationToken cancellationToken)
    {
        var writes = new PoolWrites().Revoke(session, reason);
        Record(writes, "session." + reason, session.Text("user_id"), session.Id);
        return await CommitAsync(pool, writes, cancellationToken) switch
        {
            PoolDone => new PoolRevoked(1),
            PoolError error => error,
        };
    }

    private ValueTask<PoolResult<QueryResponse>> SessionsOfAsync(PoolContext pool, string userId, CancellationToken cancellationToken) =>
        _storage.QueryAsync(
            pool.Key, PoolSchema.Sessions, new QueryRequest(PoolStorage.Eq("user_id", userId), [new SortSpec("auth_at")], Limit: 200, IncludeTotal: false), cancellationToken);

    private async ValueTask<PoolError?> RevokeSessionsAsync(
        PoolContext pool, PoolWrites writes, string userId, string reason, string? except, CancellationToken cancellationToken)
    {
        var sessions = await SessionsOfAsync(pool, userId, cancellationToken);
        if (sessions is not QueryResponse page)
        {
            return Fail(sessions);
        }

        foreach (var session in page.Items.Where(session => session.Id != except))
        {
            writes.Revoke(session, reason);
        }

        return null;
    }

    private readonly union PoolAccessOutcome(PoolAccess, PoolError);

    private async ValueTask<PoolAccessOutcome> AccessAsync(PoolState state, string accessToken, bool fresh, CancellationToken cancellationToken)
    {
        if (PoolTokens.Read(state.Secrets, accessToken, Issuer(state.Pool.ProjectId, state.Pool.Name), time.GetUtcNow()) is not { } claims)
        {
            return InvalidSession;
        }

        var foundSession = await _storage.GetAsync(state.Pool.Key, PoolSchema.Sessions, claims.SessionId, cancellationToken);
        if (foundSession is not StoredDocument session)
        {
            return Fail(foundSession, InvalidSession);
        }

        var foundUser = await _storage.GetAsync(state.Pool.Key, PoolSchema.Users, claims.UserId, cancellationToken);
        if (foundUser is not StoredDocument user)
        {
            return Fail(foundUser, InvalidSession);
        }

        var now = Now();
        if (session.Text("user_id") != user.Id || user.Number("disabled_at") is not null || !IsLive(session, now))
        {
            return InvalidSession;
        }

        return fresh && now - session.Number("auth_at") > FreshMilliseconds ? NotFresh : new PoolAccess(user, session);
    }

    private ValueTask<PoolResult<PoolSignInResponse>> IssueAsync(
        PoolState state, string userId, long startedAt, string[] methods, PoolClient? client, bool created, PrepareSignIn prepare, CancellationToken cancellationToken) =>
        IssueAsync(state, userId, startedAt, methods, client, created, null, prepare, cancellationToken);

    private ValueTask<PoolResult<PoolSignInResponse>> IssueAsync(
        PoolState state, string userId, long startedAt, string[] methods, PoolClient? client, bool created, long? continuedFrom, PrepareSignIn prepare, CancellationToken cancellationToken) =>
        RetryAsync<PoolSignInResponse>(async () =>
        {
            var found = await _storage.GetAsync(state.Pool.Key, PoolSchema.Users, userId, cancellationToken);
            if (found is not StoredDocument user)
            {
                return Fail(found, InvalidCredentials);
            }

            if (user.Number("disabled_at") is not null || user.Number("sessions_ended_at") > startedAt)
            {
                return InvalidCredentials;
            }

            var writes = new PoolWrites();
            var now = Now();
            var changes = new Dictionary<string, object?>(StringComparer.Ordinal) { ["last_sign_in_at"] = now };
            if (await prepare(user, writes, changes) is { } refused)
            {
                return refused;
            }

            var sessions = await SessionsOfAsync(state.Pool, userId, cancellationToken);
            if (sessions is not QueryResponse page)
            {
                return Fail(sessions);
            }

            var already = writes.Revoked.Select(static revoked => revoked.SessionId).ToHashSet(StringComparer.Ordinal);
            var open = page.Items.Where(session => !already.Contains(session.Id)).ToArray();
            foreach (var oldest in open.Take(Math.Max(0, open.Length - state.Settings.MaxSessionsPerUser + 1)))
            {
                writes.Revoke(oldest, "session_limit");
            }

            var id = NewId();
            var expires = now + state.Settings.SessionMaxSeconds * 1000L;
            var data = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["user_id"] = userId,
                ["nonce"] = NewId(),
                ["generation"] = 1,
                ["rotated_at"] = now,
                ["auth_at"] = user.Text("mfa_secret") is null ? now : continuedFrom ?? now,
                ["used_at"] = now,
                ["idle_until"] = Math.Min(now + state.Settings.SessionIdleSeconds * 1000L, expires),
                ["expires_at"] = expires,
                ["methods"] = methods,
                ["client"] = client,
            };
            writes.Update(PoolSchema.Users, user, changes).Create(PoolSchema.Sessions, id, data);
            Record(writes, "session.created", userId, id, client, string.Join('+', methods));
            var committed = await CommitAsync(state.Pool, writes, cancellationToken);
            if (committed is not PoolDone)
            {
                return Fail(committed);
            }

            var storedUser = await _storage.GetAsync(state.Pool.Key, PoolSchema.Users, userId, cancellationToken);
            var storedSession = await _storage.GetAsync(state.Pool.Key, PoolSchema.Sessions, id, cancellationToken);
            return storedUser is StoredDocument freshUser && storedSession is StoredDocument freshSession
                ? new PoolSignInResponse(
                    PoolSignInResponse.SignedIn,
                    ToUser(freshUser),
                    Tokens(state, freshUser, freshSession, 1, freshSession.Number("idle_until") ?? now),
                    Created: created)
                : InvalidSession;
        });

    private PoolSessionTokens Tokens(PoolState state, StoredDocument user, StoredDocument session, long generation, long idleUntil)
    {
        var now = time.GetUtcNow();
        var expires = now.AddSeconds(state.Settings.AccessTokenSeconds);
        var hard = DateTimeOffset.FromUnixTimeMilliseconds(session.Number("expires_at") ?? 0);
        expires = expires < hard ? expires : hard;
        var claims = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["iss"] = Issuer(state.Pool.ProjectId, state.Pool.Name),
            ["aud"] = state.Pool.Name,
            ["sub"] = user.Id,
            ["sid"] = session.Id,
            ["iat"] = now.ToUnixTimeSeconds(),
            ["exp"] = expires.ToUnixTimeSeconds(),
            ["auth_time"] = (session.Number("auth_at") ?? 0) / 1000,
            ["amr"] = session.Read<string[]>("methods") ?? [],
            ["email_verified"] = user.Flag("email_verified"),
        };
        foreach (var field in new[] { "email", "username", "name" })
        {
            if (user.Text(field) is { } value)
            {
                claims[field] = value;
            }
        }

        return new PoolSessionTokens(
            session.Id,
            PoolTokens.Sign(PoolTokens.Signer(state.Secrets, now), claims),
            DateTimeOffset.FromUnixTimeSeconds(expires.ToUnixTimeSeconds()),
            PoolTokens.Refresh(state.Secrets, session.Id, generation, session.Text("nonce") ?? string.Empty),
            DateTimeOffset.FromUnixTimeMilliseconds(idleUntil));
    }

    private static bool IsLive(StoredDocument session, long now) => session.Number("idle_until") > now && session.Number("expires_at") > now;

    private static PoolSessionInfo ToSession(StoredDocument session) => new(
        session.Id,
        session.Text("user_id") ?? string.Empty,
        session.Time("auth_at") ?? session.CreatedAt,
        session.Time("used_at") ?? session.CreatedAt,
        session.Time("idle_until") ?? session.CreatedAt,
        session.Read<string[]>("methods") ?? [],
        session.Read<PoolClient>("client"));
}
