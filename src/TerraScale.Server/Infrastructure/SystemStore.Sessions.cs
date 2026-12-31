using System.Globalization;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Server.Features.Auth;
using TerraScale.Ui.Runtime;

namespace TerraScale.Server.Infrastructure;

public sealed partial class SystemStore
{
    private const int SessionPageSize = 500;
    private const int SessionListPageSize = 200;
    private const int MaxSessionPages = 200;
    private const string IssuedHlcField = "issued_hlc";
    private const string CredentialFingerprintField = "cred_fp";
    private const string SealedClientField = "sealed_client";
    private const int SealedClientWidth = 40;

    private readonly union DocumentPageOutcome(IReadOnlyList<StoredDocument>, SystemStorageError);

    private readonly union SessionPageOutcome(QueryResponse, SystemStorageError);

    private readonly union SessionResolution(CachedSession, UnknownSession, UnauthorizedCaller);

    private Action<UserInfo>? _sessionObservers;

    internal ProjectInfo? WarmupProject { get => Volatile.Read(ref field); private set => Volatile.Write(ref field, value); }

    internal void EndWarmup() => WarmupProject = null;

    internal string BeginWarmup(UserInfo user, ProjectInfo project, TimeSpan lifetime)
    {
        WarmupProject = project;
        authCache.RememberProject(project, authCache.Epoch);
        var token = "ts_sess_" + Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        var now = timeProvider.GetUtcNow();
        authCache.RememberCredential(
            crypto.HashToken(token),
            new CachedSession(user.Id, user.Id, user.Email, user.Name, now + lifetime) { CreatedAt = now, EmailVerified = true },
            authCache.Epoch);
        return token;
    }

    internal IDisposable ObserveIssuedSessions(Action<UserInfo> observer)
    {
        ArgumentNullException.ThrowIfNull(observer);
        ChangeSessionObservers(current => (Action<UserInfo>?)Delegate.Combine(current, observer));
        return new SessionObservation(this, observer);
    }

    private void ChangeSessionObservers(Func<Action<UserInfo>?, Action<UserInfo>?> change)
    {
        var current = Volatile.Read(ref _sessionObservers);
        while (true)
        {
            var seen = Interlocked.CompareExchange(ref _sessionObservers, change(current), current);
            if (ReferenceEquals(seen, current))
            {
                return;
            }

            current = seen;
        }
    }

    private AuthResponse Announce(AuthResponse issued)
    {
        Volatile.Read(ref _sessionObservers)?.Invoke(issued.User);
        return issued;
    }

    private sealed class SessionObservation(SystemStore store, Action<UserInfo> observer) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                store.ChangeSessionObservers(current => (Action<UserInfo>?)Delegate.Remove(current, observer));
            }
        }
    }

    private async ValueTask<SessionResolution> ResolveSessionAsync(string token, string tokenHash, CancellationToken cancellationToken)
    {
        var current = await ResolveSessionHashAsync(tokenHash, cancellationToken);
        return current switch
        {
            UnknownSession => await ResolveSessionHashAsync(crypto.LegacyHashToken(token), cancellationToken),
            CachedSession session => session,
            UnauthorizedCaller failure => failure,
        };
    }

    private async ValueTask<SessionResolution> ResolveSessionHashAsync(string tokenHash, CancellationToken cancellationToken)
    {
        var sessQuery = await engine.QueryAsync(
            AuthDb,
            SessionsCol,
            new QueryRequest(
                Where: new FilterNode(FilterOperator.Eq, "token_hash", ToElement(tokenHash)),
                Include: [new IncludeSpec("user_id", As: "user")],
                Limit: 1,
                IncludeTotal: false),
            cancellationToken);

        return sessQuery switch
        {
            QueryResponse resp when resp.Items.Count == 1 => await AdmitUnlessDeniedAsync(resp.Items[0], ReadSessionDoc(resp.Items[0]), cancellationToken),
            QueryResponse => new UnknownSession("Invalid or expired session."),
            CollectionNotFound => new UnauthorizedCaller("Auth store unavailable."),
            EngineValidationFailure => new UnauthorizedCaller("Auth validation failed."),
            StorageFailure => new UnauthorizedCaller("Auth storage unavailable."),
        };
    }

    private async ValueTask<SessionResolution> AdmitUnlessDeniedAsync(StoredDocument sessionDoc, SessionResolution read, CancellationToken cancellationToken)
    {
        if (read is not CachedSession session)
        {
            return read;
        }

        var denied = await authLedger.IsSessionDeniedAsync(session.UserId, ToLedgerSession(sessionDoc), cancellationToken);
        return denied switch
        {
            bool revoked when revoked => new UnknownSession("Session revoked."),
            bool => session,
            SystemStorageError => new UnauthorizedCaller("Auth storage unavailable."),
        };
    }

    private static LedgerSession ToLedgerSession(StoredDocument sessionDoc) =>
        new(sessionDoc.Id, AuthLedger.IssuedHlc(sessionDoc, IssuedHlcField), GetOptionalString(sessionDoc, CredentialFingerprintField));

    private static SessionResolution ReadSessionDoc(StoredDocument sessionDoc)
    {
        if (SessionExpiry(sessionDoc) is not { } expiresAt)
        {
            return new UnauthorizedCaller("Session expired.");
        }

        if (!sessionDoc.Data.TryGetValue("user", out var userEl) || userEl.ValueKind != JsonValueKind.Object)
        {
            return new UnauthorizedCaller("Session user missing.");
        }

        var userId = userEl.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String && idEl.GetString() is { } uid ? uid : string.Empty;
        if (userId.Length == 0)
        {
            return new UnauthorizedCaller("Session user missing.");
        }

        var email = userEl.TryGetProperty("email", out var emEl) && emEl.ValueKind == JsonValueKind.String && emEl.GetString() is { } em ? em : string.Empty;
        var name = userEl.TryGetProperty("name", out var nmEl) && nmEl.ValueKind == JsonValueKind.String && nmEl.GetString() is { } nm ? nm : string.Empty;
        return new CachedSession(sessionDoc.Id, userId, email, name, expiresAt);
    }

    private CallerIdentity AdmitSession(CachedSession session) =>
        session.ExpiresAt <= timeProvider.GetUtcNow()
            ? new UnauthorizedCaller("Session expired.")
            : new AuthenticatedUser(session.UserId, session.Email, session.Name) { SessionId = session.SessionId };

    private static DateTimeOffset? SessionExpiry(StoredDocument sessionDoc) =>
        GetOptionalString(sessionDoc, "expires_at") is { } text
        && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var expiresAt)
            ? expiresAt
            : null;

    public async ValueTask<SessionListOutcome> ListSessionsAsync(string userId, string? currentToken, CancellationToken cancellationToken)
    {
        var currentHashes = string.IsNullOrEmpty(currentToken) ? Array.Empty<string>() : SessionHashes(currentToken);
        var now = timeProvider.GetUtcNow();
        var sessions = new List<SessionInfo>();
        string? cursor = null;
        for (var page = 0; page < MaxSessionPages; page++)
        {
            var listed = await ListUserSessionsAsync(userId, SessionListPageSize, cursor, cancellationToken);
            var failure = listed switch
            {
                QueryResponse response => await AppendPageAsync(response, cancellationToken),
                SystemStorageError error => error,
            };
            if (failure is { } errorResult)
            {
                return errorResult;
            }

            if (cursor is null)
            {
                return (IReadOnlyList<SessionInfo>)sessions.OrderByDescending(static session => session.CreatedAt).ToArray();
            }
        }

        return new SystemStorageError("Session listing exceeded the page limit.");

        async ValueTask<SystemStorageError?> AppendPageAsync(QueryResponse response, CancellationToken ct)
        {
            cursor = response.Items.Count == SessionListPageSize ? response.NextCursor : null;
            var live = response.Items
                .Select(doc => (Doc: doc, Expires: SessionExpiry(doc)))
                .Where(entry => entry.Expires > now)
                .ToArray();
            var denied = await authLedger.DeniedSessionsAsync(userId, [.. live.Select(entry => ToLedgerSession(entry.Doc))], ct);
            return denied switch
            {
                IReadOnlySet<string> revoked => AppendActive(revoked),
                SystemStorageError error => error,
            };

            SystemStorageError? AppendActive(IReadOnlySet<string> revoked)
            {
                foreach (var (doc, expires) in live)
                {
                    if (!revoked.Contains(doc.Id) && expires is { } expiry)
                    {
                        var current = GetOptionalString(doc, "token_hash") is { } hash && currentHashes.Contains(hash, StringComparer.Ordinal);
                        var client = ClientOf(doc);
                        sessions.Add(new SessionInfo(doc.Id, doc.CreatedAt, expiry, current, client?.Browser, client?.System, client?.Country));
                    }
                }

                return null;
            }
        }
    }

    private SignInClient? ClientOf(StoredDocument sessionDoc) =>
        GetOptionalString(sessionDoc, SealedClientField) is { Length: > 0 } value
            ? crypto.DecryptSecret(value) switch
            {
                string text => SignInClient.DecodeStored(text.TrimEnd()),
                SecretDecryptFailed => null,
            }
            : null;

    private string[] SessionHashes(string token) => [crypto.HashToken(token), crypto.LegacyHashToken(token)];

    public async ValueTask<SessionRevokeOutcome> RevokeUserSessionAsync(string userId, string sessionId, CancellationToken cancellationToken)
    {
        var found = await engine.GetDocumentAsync(AuthDb, SessionsCol, sessionId, cancellationToken: cancellationToken);
        return found switch
        {
            StoredDocument doc when string.Equals(GetOptionalString(doc, "user_id"), userId, StringComparison.Ordinal) =>
                await DenyAndDeleteSessionAsync(doc, cancellationToken),
            StoredDocument => new SystemNotFound($"Session '{sessionId}' not found."),
            DocumentNotFound => new SystemNotFound($"Session '{sessionId}' not found."),
            EngineValidationFailure => new SystemNotFound($"Session '{sessionId}' not found."),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    public async ValueTask<SessionsRevokeAllOutcome> RevokeAllSessionsAsync(string userId, string? keepToken, CancellationToken cancellationToken)
    {
        var keep = await KeptSessionIdAsync(userId, keepToken, cancellationToken);
        if (keep is SystemStorageError keepFailure)
        {
            return keepFailure;
        }

        var keepSessionId = keep is string keptId ? keptId : null;
        var cut = await authLedger.WriteAsync([authLedger.CutUserCredentials(userId, keepSessionId, null)], cancellationToken);
        if (cut is { } cutFailure)
        {
            return cutFailure;
        }

        return await DeleteRevokedSessionsAsync(userId, keepSessionId, cancellationToken);
    }

    internal async ValueTask<SessionsRevokeAllOutcome> DeleteRevokedSessionsAsync(string userId, string? keepSessionId, CancellationToken cancellationToken)
    {
        var revoked = 0;
        for (var page = 0; page < MaxSessionPages; page++)
        {
            var listed = await ListUserSessionsAsync(userId, cancellationToken);
            if (listed is SystemStorageError failure)
            {
                return failure;
            }

            var targets = listed is IReadOnlyList<StoredDocument> docs
                ? docs.Where(doc => !string.Equals(doc.Id, keepSessionId, StringComparison.Ordinal)).ToArray()
                : [];
            if (targets.Length == 0)
            {
                return revoked;
            }

            foreach (var doc in targets)
            {
                if (await DeleteDocQuietlyAsync(AuthDb, SessionsCol, doc.Id, cancellationToken))
                {
                    revoked++;
                }
            }
        }

        return revoked;
    }

    private async ValueTask<SessionRevokeOutcome> DenyAndDeleteSessionAsync(StoredDocument sessionDoc, CancellationToken cancellationToken)
    {
        var expiresAt = SessionExpiry(sessionDoc) ?? timeProvider.GetUtcNow().Add(SessionLifetime);
        var userId = GetOptionalString(sessionDoc, "user_id") ?? string.Empty;
        var written = await authLedger.WriteAsync(
            [
                authLedger.DenySession(sessionDoc.Id, userId, expiresAt),
                new TransactionOperation(TransactionOpKind.Delete, SessionsCol, sessionDoc.Id),
            ],
            cancellationToken);
        return written switch
        {
            null => true,
            { } failure => failure,
        };
    }

    private async ValueTask<KeptSessionOutcome> KeptSessionIdAsync(string userId, string? keepToken, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(keepToken))
        {
            return new NoKeptSession();
        }

        var hashes = SessionHashes(keepToken);
        var found = await engine.QueryAsync(
            AuthDb,
            SessionsCol,
            new QueryRequest(Where: new FilterNode(FilterOperator.In, "token_hash", JsonSerializer.SerializeToElement(hashes, ServerJson.Options)), Limit: 1, IncludeTotal: false),
            cancellationToken);
        return found switch
        {
            QueryResponse resp when resp.Items.Count == 1 && string.Equals(GetOptionalString(resp.Items[0], "user_id"), userId, StringComparison.Ordinal) => resp.Items[0].Id,
            QueryResponse => new NoKeptSession(),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private readonly record struct NoKeptSession;

    private readonly union KeptSessionOutcome(string, NoKeptSession, SystemStorageError);

    private async ValueTask<SessionIssueOutcome> IssueSessionDocAsync(UserInfo user, string? passwordHash, string? sessionId, SignInClient client, CancellationToken cancellationToken)
    {
        var rawToken = crypto.GenerateSecretToken("ts_sess");
        var fields = new Dictionary<string, object?>
        {
            ["user_id"] = user.Id,
            ["token_hash"] = crypto.HashToken(rawToken),
            ["expires_at"] = timeProvider.GetUtcNow().Add(SessionLifetime).ToString("O", CultureInfo.InvariantCulture),
            [IssuedHlcField] = authLedger.NextHlc(),
            [SealedClientField] = crypto.EncryptSecret(client.Encode().PadRight(SealedClientWidth)),
        };
        if (authLedger.CredentialFingerprint(passwordHash) is { } fingerprint)
        {
            fields[CredentialFingerprintField] = fingerprint;
        }

        var inserted = await engine.InsertDocumentAsync(AuthDb, SessionsCol, BuildJson(fields), sessionId, cancellationToken);
        return inserted switch
        {
            StoredDocument => Announce(new AuthResponse(rawToken, user)),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            DocumentNotFound dnf => new SystemStorageError(dnf.Id),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            UniqueConstraintFailure u => new SystemStorageError(u.Detail),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask EnsureSessionFieldsAsync(CancellationToken cancellationToken)
    {
        var existing = await engine.GetCollectionAsync(AuthDb, SessionsCol, cancellationToken);
        var present = existing switch
        {
            CollectionDefinition definition => definition.Fields.Select(static field => field.Name).ToHashSet(StringComparer.Ordinal),
            CollectionNotFound nf => throw new InvalidOperationException($"System collection '{nf.Name}' is missing."),
            StorageFailure s => throw new InvalidOperationException($"System storage failed: {s.Detail}"),
        };
        FieldDefinition[] fields = [new(IssuedHlcField, FieldType.Whole), new(CredentialFingerprintField, FieldType.Text), new(SealedClientField, FieldType.Text)];
        foreach (var field in fields.Where(field => !present.Contains(field.Name)))
        {
            var added = await engine.AddFieldAsync(AuthDb, SessionsCol, field, cancellationToken);
            _ = added switch
            {
                CollectionDefinition => 0,
                CollectionNotFound nf => throw new InvalidOperationException($"System collection '{nf.Name}' is missing."),
                EngineValidationFailure v => throw new InvalidOperationException($"System schema invalid: {v.Message}"),
                UniqueConstraintFailure u => throw new InvalidOperationException($"System schema invalid: {u.Detail}"),
                ForeignKeyFailure fk => throw new InvalidOperationException($"System schema invalid: {fk.Detail}"),
                StorageFailure s => throw new InvalidOperationException($"System storage failed: {s.Detail}"),
            };
        }
    }

    private async ValueTask<DocumentPageOutcome> ListUserSessionsAsync(string userId, CancellationToken cancellationToken) =>
        await ListUserSessionsAsync(userId, SessionPageSize, null, cancellationToken) switch
        {
            QueryResponse response => response.Items,
            SystemStorageError failure => failure,
        };

    private async ValueTask<SessionPageOutcome> ListUserSessionsAsync(string userId, int limit, string? cursor, CancellationToken cancellationToken)
    {
        var found = await engine.QueryAsync(
            AuthDb,
            SessionsCol,
            new QueryRequest(
                Where: new FilterNode(FilterOperator.Eq, "user_id", ToElement(userId)),
                Sort: [new SortSpec("id")],
                Limit: limit,
                Cursor: cursor,
                IncludeTotal: false),
            cancellationToken);
        return found switch
        {
            QueryResponse resp => resp,
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }
}
