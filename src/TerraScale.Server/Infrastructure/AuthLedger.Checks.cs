using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Features.Tiering;

namespace TerraScale.Server.Infrastructure;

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

    public async ValueTask<LedgerDenyOutcome> IsFamilyDeniedAsync(
        string familyKey,
        string clientId,
        string userId,
        long familyHlc,
        string? credentialFingerprint,
        CancellationToken cancellationToken)
    {
        FilterNode[] userMatches = credentialFingerprint is { } fingerprint
            ? [AtLeast(CutoffField, familyHlc), Eq(RetiredField, fingerprint)]
            : [AtLeast(CutoffField, familyHlc)];
        var filter = Or(
            IdIn([FamilyPrefix + familyKey, FamilyPrefix + ClientFamilyKey(clientId), DeletedPrefix + userId]),
            And(Eq(SubjectField, userId), Eq(KindField, UserKind), Or(userMatches)));
        var rows = await QueryAsync(filter, 1, cancellationToken);
        return rows switch
        {
            IReadOnlyList<StoredDocument> found => found.Count > 0,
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

    public async ValueTask<LedgerDenyOutcome> IsUserDeletedAsync(string userId, CancellationToken cancellationToken)
    {
        var rows = await QueryAsync(IdIn([DeletedPrefix + userId]), 1, cancellationToken);
        return rows switch
        {
            IReadOnlyList<StoredDocument> found => found.Count > 0,
            SystemStorageError failure => failure,
        };
    }

    public ValueTask<LedgerIdsOutcome> DeniedGrantsAsync(IReadOnlyCollection<string> grants, CancellationToken cancellationToken) =>
        DeniedSubjectsAsync(MembershipPrefix, grants, cancellationToken);

    public ValueTask<LedgerIdsOutcome> DeniedWebhooksAsync(IReadOnlyCollection<string> webhookIds, CancellationToken cancellationToken) =>
        DeniedSubjectsAsync(WebhookPrefix, webhookIds, cancellationToken);

    public ValueTask<LedgerIdsOutcome> DeniedClientsAsync(IReadOnlyCollection<string> clientIds, CancellationToken cancellationToken) =>
        DeniedSubjectsAsync(FamilyPrefix + ClientFamilyKeyPrefix, clientIds, cancellationToken);

    private async ValueTask<LedgerIdsOutcome> DeniedSubjectsAsync(string prefix, IReadOnlyCollection<string> subjects, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(subjects);
        if (subjects.Count == 0)
        {
            return new HashSet<string>(StringComparer.Ordinal);
        }

        var rows = await QueryAsync(IdIn(subjects.Distinct(StringComparer.Ordinal).Select(subject => prefix + subject)), subjects.Count, cancellationToken);
        return rows switch
        {
            IReadOnlyList<StoredDocument> found => found
                .Select(row => row.Id[prefix.Length..])
                .ToHashSet(StringComparer.Ordinal),
            SystemStorageError failure => failure,
        };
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
