using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Storage;
using TerraScale.Server.Features.Tiering;

namespace TerraScale.Server.Infrastructure;

public readonly union LedgerCutOutcome(long, SystemStorageError);

public readonly record struct UserDeletedAt(DateTimeOffset At);

public readonly record struct UserNotDeleted;

public readonly union UserDeletionOutcome(UserDeletedAt, UserNotDeleted, SystemStorageError);

public readonly record struct LedgerSession(string SessionId, long IssuedHlc, string? CredentialFingerprint);

public sealed partial class AuthLedger
{
    public async ValueTask<LedgerDenyOutcome> IsSessionDeniedAsync(string userId, LedgerSession session, CancellationToken cancellationToken)
    {
        var denied = await DeniedSessionsAsync(userId, [session], cancellationToken);
        return denied switch
        {
            IReadOnlySet<string> ids => ids.Contains(session.SessionId),
            SystemStorageError failure => failure,
        };
    }

    public async ValueTask<LedgerIdsOutcome> DeniedSessionsAsync(string userId, IReadOnlyList<LedgerSession> sessions, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        if (sessions.Count == 0)
        {
            return new HashSet<string>(StringComparer.Ordinal);
        }

        var oldest = sessions.Min(static session => session.IssuedHlc);
        var fingerprints = sessions
            .Select(static session => session.CredentialFingerprint)
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)
            .Select(fingerprint => Eq(RetiredField, fingerprint))
            .ToArray();
        var userRows = And(Eq(SubjectField, userId), Eq(KindField, UserKind), Or([AtLeast(CutoffField, oldest), .. fingerprints]));
        var limit = sessions.Count + DenyRowLimit + 1;
        var ids = sessions.Select(static session => SessionPrefix + session.SessionId).Append(DeletedPrefix + userId);
        var rows = await QueryAsync(Or(IdIn(ids), userRows), limit, cancellationToken);
        return rows switch
        {
            IReadOnlyList<StoredDocument> found => DeniedAmong(sessions, found, found.Count >= limit),
            SystemStorageError failure => failure,
        };
    }

    public static GrantCredential Fingerprint(string? credentialFingerprint) =>
        credentialFingerprint is { } fingerprint ? new GrantFingerprint(fingerprint) : new NoGrantCredential();

    public async ValueTask<LedgerDenyOutcome> IsGrantDeniedAsync(
        string? familyKey,
        string clientId,
        string userId,
        long grantHlc,
        GrantCredential credential,
        CancellationToken cancellationToken)
    {
        var cut = AtLeast(CutoffField, grantHlc);
        var userMatch = credential switch
        {
            GrantFingerprint raw => Or(cut, Eq(RetiredField, raw.Fingerprint)),
            BoundGrantFingerprint => cut,
            NoGrantCredential => cut,
        };
        string[] ids = familyKey is { } family
            ? [FamilyPrefix + family, FamilyPrefix + ClientFamilyKey(clientId), DeletedPrefix + userId]
            : [FamilyPrefix + ClientFamilyKey(clientId), DeletedPrefix + userId];
        var rows = await QueryAsync(Or(IdIn(ids), And(Eq(SubjectField, userId), Eq(KindField, UserKind), userMatch)), 1, cancellationToken);
        return rows switch
        {
            IReadOnlyList<StoredDocument> { Count: > 0 } => true,
            IReadOnlyList<StoredDocument> => credential switch
            {
                BoundGrantFingerprint bound => await IsBoundCredentialRetiredAsync(userId, bound, cancellationToken),
                GrantFingerprint => false,
                NoGrantCredential => false,
            },
            SystemStorageError failure => failure,
        };
    }

    private async ValueTask<LedgerDenyOutcome> IsBoundCredentialRetiredAsync(string userId, BoundGrantFingerprint bound, CancellationToken cancellationToken)
    {
        var retired = new FilterNode(FilterOperator.IsNull, RetiredField, JsonSerializer.SerializeToElement(false, ServerJson.Options));
        var rows = await QueryAsync(
            And(Eq(SubjectField, userId), Eq(KindField, UserKind), retired),
            DenyRowLimit,
            [new SortSpec(CutoffField, SortDirection.Desc)],
            cancellationToken);
        return rows switch
        {
            IReadOnlyList<StoredDocument> found => found.Any(row =>
                SystemDocuments.ReadString(row, RetiredField) is { Length: > 0 } fingerprint
                && string.Equals(BindCredential(bound.TokenId, fingerprint), bound.Bound, StringComparison.Ordinal)),
            SystemStorageError failure => failure,
        };
    }

    public async ValueTask<LedgerDenyOutcome> IsCredentialRetiredAsync(string userId, string? credentialFingerprint, CancellationToken cancellationToken)
    {
        var deleted = IdIn([DeletedPrefix + userId]);
        var filter = credentialFingerprint is { } fingerprint
            ? Or(deleted, And(Eq(SubjectField, userId), Eq(KindField, UserKind), Eq(RetiredField, fingerprint)))
            : deleted;
        var rows = await QueryAsync(filter, 1, cancellationToken);
        return rows switch
        {
            IReadOnlyList<StoredDocument> found => found.Count > 0,
            SystemStorageError failure => failure,
        };
    }

    public async ValueTask<LedgerCutOutcome> LatestPasswordReplacementAsync(string userId, long sinceHlc, CancellationToken cancellationToken)
    {
        var filter = And(Eq(SubjectField, userId), Eq(KindField, UserKind), AtLeast(CutoffField, sinceHlc));
        var rows = await QueryAsync(filter, DenyRowLimit, cancellationToken);
        return rows switch
        {
            IReadOnlyList<StoredDocument> found => found
                .Where(static row => SystemDocuments.ReadString(row, RetiredField) is { Length: > 0 })
                .Select(static row => SystemDocuments.ReadLong(row, CutoffField))
                .DefaultIfEmpty(0L)
                .Max(),
            SystemStorageError failure => failure,
        };
    }

    public async ValueTask<LedgerDenyOutcome> IsUserDeletedAsync(string userId, CancellationToken cancellationToken) =>
        await UserDeletionAsync(userId, cancellationToken) switch
        {
            UserDeletedAt => true,
            UserNotDeleted => false,
            SystemStorageError failure => failure,
        };

    public async ValueTask<UserDeletionOutcome> UserDeletionAsync(string userId, CancellationToken cancellationToken)
    {
        var found = await engine.GetDocumentAsync(SystemDb, Collection, DeletedPrefix + userId, cancellationToken: cancellationToken);
        return found switch
        {
            StoredDocument row => new UserDeletedAt(row.CreatedAt),
            DocumentNotFound => new UserNotDeleted(),
            CollectionNotFound nf => new SystemStorageError($"Collection '{nf.Name}' not found."),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    public ValueTask<LedgerIdsOutcome> DeniedGrantsAsync(IReadOnlyCollection<string> grants, CancellationToken cancellationToken) =>
        DeniedSubjectsAsync(MembershipPrefix, grants, cancellationToken);

    public ValueTask<LedgerIdsOutcome> DeletedUsersAmongAsync(IReadOnlyCollection<string> userIds, CancellationToken cancellationToken) =>
        DeniedSubjectsAsync(DeletedPrefix, userIds, cancellationToken);

    private async ValueTask<LedgerIdsOutcome> DeniedSubjectsAsync(string prefix, IReadOnlyCollection<string> subjects, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(subjects);
        var denied = new HashSet<string>(StringComparer.Ordinal);
        foreach (var chunk in subjects.Distinct(StringComparer.Ordinal).Chunk(QueryLimits.MaxInValues))
        {
            var rows = await QueryAsync(IdIn(chunk.Select(subject => prefix + subject)), chunk.Length, cancellationToken);
            switch (rows)
            {
                case IReadOnlyList<StoredDocument> found:
                    denied.UnionWith(found.Select(row => row.Id[prefix.Length..]));
                    break;
                case SystemStorageError failure:
                    return failure;
            }
        }

        return denied;
    }

    private static HashSet<string> DeniedAmong(IReadOnlyList<LedgerSession> sessions, IReadOnlyList<StoredDocument> rows, bool truncated)
    {
        var denied = new HashSet<string>(StringComparer.Ordinal);
        if (truncated)
        {
            foreach (var session in sessions)
            {
                denied.Add(session.SessionId);
            }

            return denied;
        }

        foreach (var row in rows)
        {
            if (row.Id.StartsWith(DeletedPrefix, StringComparison.Ordinal))
            {
                foreach (var session in sessions)
                {
                    denied.Add(session.SessionId);
                }

                continue;
            }

            if (row.Id.StartsWith(SessionPrefix, StringComparison.Ordinal))
            {
                denied.Add(row.Id[SessionPrefix.Length..]);
                continue;
            }

            var cutoff = SystemDocuments.ReadLong(row, CutoffField);
            var keep = SystemDocuments.ReadString(row, KeepField);
            var retired = SystemDocuments.ReadString(row, RetiredField);
            foreach (var session in sessions)
            {
                var revokes = session.IssuedHlc <= cutoff
                    || (retired is not null && string.Equals(retired, session.CredentialFingerprint, StringComparison.Ordinal));
                if (revokes && !string.Equals(keep, session.SessionId, StringComparison.Ordinal))
                {
                    denied.Add(session.SessionId);
                }
            }
        }

        return denied;
    }
}
