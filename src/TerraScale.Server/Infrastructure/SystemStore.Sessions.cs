using System.Globalization;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Features.Auth;

namespace TerraScale.Server.Infrastructure;

public sealed partial class SystemStore
{
    private const int SessionPageSize = 500;
    private const int MaxSessionPages = 200;

    private readonly record struct SessionRejected(string Reason);

    private readonly record struct SessionMissing(string Reason);

    private readonly union SessionResolveOutcome(AuthenticatedUser, SessionRejected, SessionMissing);

    private readonly union DocumentPageOutcome(IReadOnlyList<StoredDocument>, SystemStorageError);

    private async ValueTask<CallerIdentity> AuthenticateSessionTokenAsync(string token, CancellationToken cancellationToken)
    {
        var current = await ResolveSessionHashAsync(crypto.HashToken(token), cancellationToken);
        return current switch
        {
            AuthenticatedUser user => user,
            SessionRejected rejected => new UnauthorizedCaller(rejected.Reason),
            SessionMissing => FromLegacy(await ResolveSessionHashAsync(crypto.LegacyHashToken(token), cancellationToken)),
        };
    }

    private static CallerIdentity FromLegacy(SessionResolveOutcome legacy) => legacy switch
    {
        AuthenticatedUser user => user,
        SessionRejected rejected => new UnauthorizedCaller(rejected.Reason),
        SessionMissing missing => new UnauthorizedCaller(missing.Reason),
    };

    private async ValueTask<SessionResolveOutcome> ResolveSessionHashAsync(string tokenHash, CancellationToken cancellationToken)
    {
        var sessQuery = await engine.QueryAsync(
            SystemDb,
            SessionsCol,
            new QueryRequest(
                Where: new FilterNode(FilterOperator.Eq, "token_hash", ToElement(tokenHash)),
                Include: [new IncludeSpec("user_id", As: "user")],
                Limit: 1),
            cancellationToken);

        return sessQuery switch
        {
            QueryResponse resp when resp.Items.Count == 1 => ValidateSessionDoc(resp.Items[0]),
            QueryResponse => new SessionMissing("Invalid or expired session."),
            CollectionNotFound => new SessionRejected("Auth store unavailable."),
            EngineValidationFailure => new SessionRejected("Auth validation failed."),
            StorageFailure => new SessionRejected("Auth storage unavailable."),
        };
    }

    private SessionResolveOutcome ValidateSessionDoc(StoredDocument sessionDoc)
    {
        if (SessionExpiry(sessionDoc) is not { } expiresAt || expiresAt <= timeProvider.GetUtcNow())
        {
            return new SessionRejected("Session expired.");
        }
        if (!sessionDoc.Data.TryGetValue("user", out var userEl) || userEl.ValueKind != JsonValueKind.Object)
        {
            return new SessionRejected("Session user missing.");
        }

        var userId = userEl.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String && idEl.GetString() is { } uid ? uid : string.Empty;
        if (userId.Length == 0)
        {
            return new SessionRejected("Session user missing.");
        }

        var email = userEl.TryGetProperty("email", out var emEl) && emEl.ValueKind == JsonValueKind.String && emEl.GetString() is { } em ? em : string.Empty;
        var name = userEl.TryGetProperty("name", out var nmEl) && nmEl.ValueKind == JsonValueKind.String && nmEl.GetString() is { } nm ? nm : string.Empty;
        return new AuthenticatedUser(userId, email, name);
    }

    private static DateTimeOffset? SessionExpiry(StoredDocument sessionDoc) =>
        GetOptionalString(sessionDoc, "expires_at") is { } text
        && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var expiresAt)
            ? expiresAt
            : null;

    public async ValueTask<SessionListOutcome> ListSessionsAsync(string userId, string? currentToken, CancellationToken cancellationToken)
    {
        var listed = await ListUserSessionsAsync(userId, cancellationToken);
        var currentHash = currentToken is { Length: > 0 } token ? crypto.HashToken(token) : null;
        var now = timeProvider.GetUtcNow();
        return listed switch
        {
            IReadOnlyList<StoredDocument> docs => (IReadOnlyList<SessionInfo>)docs
                .Select(doc => (Doc: doc, Expires: SessionExpiry(doc)))
                .Where(entry => entry.Expires is { } expires && expires > now)
                .Select(entry => new SessionInfo(
                    entry.Doc.Id,
                    entry.Doc.CreatedAt,
                    entry.Expires ?? now,
                    currentHash is not null && string.Equals(GetOptionalString(entry.Doc, "token_hash"), currentHash, StringComparison.Ordinal)))
                .OrderByDescending(static session => session.CreatedAt)
                .ToArray(),
            SystemStorageError s => s,
        };
    }

    public async ValueTask<SessionRevokeOutcome> RevokeUserSessionAsync(string userId, string sessionId, CancellationToken cancellationToken)
    {
        var found = await engine.GetDocumentAsync(SystemDb, SessionsCol, sessionId, cancellationToken: cancellationToken);
        return found switch
        {
            StoredDocument doc when string.Equals(GetOptionalString(doc, "user_id"), userId, StringComparison.Ordinal) =>
                await DeleteSessionDocAsync(doc.Id, cancellationToken),
            StoredDocument => new SystemNotFound($"Session '{sessionId}' not found."),
            DocumentNotFound => new SystemNotFound($"Session '{sessionId}' not found."),
            EngineValidationFailure => new SystemNotFound($"Session '{sessionId}' not found."),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    public async ValueTask<SessionsRevokeAllOutcome> RevokeAllSessionsAsync(string userId, string? keepToken, CancellationToken cancellationToken)
    {
        var keepHash = keepToken is { Length: > 0 } token ? crypto.HashToken(token) : null;
        var revoked = 0;
        for (var page = 0; page < MaxSessionPages; page++)
        {
            var listed = await ListUserSessionsAsync(userId, cancellationToken);
            if (listed is SystemStorageError failure)
            {
                return failure;
            }

            var targets = listed is IReadOnlyList<StoredDocument> docs
                ? docs.Where(doc => keepHash is null || !string.Equals(GetOptionalString(doc, "token_hash"), keepHash, StringComparison.Ordinal)).ToArray()
                : [];
            if (targets.Length == 0)
            {
                return revoked;
            }

            foreach (var doc in targets)
            {
                if (await DeleteDocQuietlyAsync(SessionsCol, doc.Id, cancellationToken))
                {
                    revoked++;
                }
            }
        }

        return revoked;
    }

    private async ValueTask<SessionRevokeOutcome> DeleteSessionDocAsync(string sessionId, CancellationToken cancellationToken)
    {
        var deleted = await engine.DeleteDocumentAsync(SystemDb, SessionsCol, sessionId, cancellationToken);
        return deleted switch
        {
            DocumentDeleted => true,
            DocumentNotFound => new SystemNotFound($"Session '{sessionId}' not found."),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask<DocumentPageOutcome> ListUserSessionsAsync(string userId, CancellationToken cancellationToken)
    {
        var found = await engine.QueryAsync(
            SystemDb,
            SessionsCol,
            new QueryRequest(Where: new FilterNode(FilterOperator.Eq, "user_id", ToElement(userId)), Limit: SessionPageSize),
            cancellationToken);
        return found switch
        {
            QueryResponse resp => (IReadOnlyList<StoredDocument>)resp.Items,
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }
}
