using System.Collections.Immutable;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace TerraScale.Server.Features.Auth.OAuth;

public readonly union OAuthAuthorizationLookup(OAuthAuthorization, OAuthGrantMissing, SystemStorageError);

public readonly union OAuthAuthorizationsOutcome(IReadOnlyList<OAuthAuthorization>, SystemStorageError);

public sealed partial class OAuthGrantStore
{
    private const string ClientsCol = AuthStore.OAuthClientsCol;
    private const string PasswordHashField = "password_hash";

    private static readonly TimeSpan AuthorizationPruneAge = TimeSpan.FromDays(1);

    public async ValueTask<OAuthGrantSaveOutcome> CreateAuthorizationAsync(OAuthAuthorization authorization, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(authorization);
        if (authorization.ApplicationId is not { Length: > 0 } applicationId || authorization.Subject is not { Length: > 0 } subject)
        {
            return new SystemStorageError("An OAuth authorization needs an application and a subject.");
        }

        var client = await GetAsync(ClientsCol, applicationId, cancellationToken);
        return client switch
        {
            StoredDocument clientDoc => await CreateForClientAsync(authorization, subject, clientDoc, cancellationToken),
            OAuthGrantMissing missing => missing,
            SystemStorageError failure => failure,
        };
    }

    private async ValueTask<OAuthGrantSaveOutcome> CreateForClientAsync(
        OAuthAuthorization authorization,
        string subject,
        StoredDocument clientDoc,
        CancellationToken cancellationToken)
    {
        var user = await GetAsync(UsersCol, subject, cancellationToken);
        if (user is SystemStorageError userFailure)
        {
            return userFailure;
        }

        if (user is OAuthGrantMissing missingUser)
        {
            return missingUser;
        }

        authorization.ClientId = SystemDocuments.ReadRequiredString(clientDoc, ClientIdField);
        authorization.CredentialFingerprint = user is StoredDocument userDoc ? ledger.CredentialFingerprint(SystemDocuments.ReadString(userDoc, PasswordHashField)) : null;
        authorization.IssuedHlc = ledger.NextHlc();
        authorization.CreationDate ??= timeProvider.GetUtcNow();
        authorization.Status ??= Statuses.Valid;
        authorization.Type ??= AuthorizationTypes.AdHoc;
        var inserted = await InsertAsync(AuthorizationsCol, AuthorizationPayload(authorization), cancellationToken);
        return inserted switch
        {
            OAuthGrantSaved saved => await RefreshAuthorizationVersionAsync(authorization, saved.Id, cancellationToken),
            OAuthGrantMissing missing => missing,
            OAuthGrantStale stale => stale,
            SystemStorageError failure => failure,
        };
    }

    public async ValueTask<OAuthGrantSaveOutcome> UpdateAuthorizationAsync(OAuthAuthorization authorization, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(authorization);
        if (authorization.Id is not { Length: > 0 } id)
        {
            return new OAuthGrantMissing(string.Empty);
        }

        var (outcome, doc) = await UpdateAsync(AuthorizationsCol, id, authorization.Version, AuthorizationPayload(authorization), cancellationToken);
        if (doc is not null)
        {
            authorization.Version = Version(doc);
        }

        if (outcome is OAuthGrantSaved && authorization.Status is not Statuses.Valid && authorization.Subject is { } subject
            && await ledger.WriteAsync([ledger.DenyFamily(id, subject)], cancellationToken) is { } denyFailure)
        {
            return denyFailure;
        }

        return outcome;
    }

    public async ValueTask<OAuthGrantDeleteOutcome> DeleteAuthorizationAsync(OAuthAuthorization authorization, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(authorization);
        if (authorization.Id is not { Length: > 0 } id)
        {
            return new OAuthGrantMissing(string.Empty);
        }

        if (authorization.Subject is { } subject && await DenyFamilyAsync(id, subject, cancellationToken) is { } denied)
        {
            return denied;
        }

        var tokens = await DeleteWhereAsync(TokensCol, Eq(AuthorizationIdField, id), cancellationToken);
        return tokens switch
        {
            long => await DeleteAsync(AuthorizationsCol, id, cancellationToken),
            SystemStorageError failure => failure,
        };
    }

    public async ValueTask<OAuthAuthorizationLookup> FindAuthorizationAsync(string id, CancellationToken cancellationToken)
    {
        var found = await GetAsync(AuthorizationsCol, id, cancellationToken);
        return found switch
        {
            StoredDocument doc => await EffectiveAsync(ToAuthorization(doc), cancellationToken),
            OAuthGrantMissing missing => missing,
            SystemStorageError failure => failure,
        };
    }

    public async ValueTask<OAuthAuthorizationsOutcome> FindAuthorizationsAsync(OAuthGrantFilter filter, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filter);
        var where = Where(filter.Subject, filter.ApplicationId, null, filter.Status is Statuses.Revoked ? null : filter.Status, filter.Type);
        var authorizations = new List<OAuthAuthorization>();
        for (var page = 0; page < MaxPages; page++)
        {
            var found = await QueryAsync(
                AuthorizationsCol,
                new QueryRequest(Where: where, Sort: [new SortSpec("id")], Limit: PageSize, Offset: page * PageSize, IncludeTotal: false),
                cancellationToken);
            if (found is SystemStorageError failure)
            {
                return failure;
            }

            var docs = found is IReadOnlyList<StoredDocument> listed ? listed : [];
            foreach (var doc in docs)
            {
                var effective = await EffectiveAsync(ToAuthorization(doc), cancellationToken);
                switch (effective)
                {
                    case OAuthAuthorization authorization when filter.Status is null || authorization.Status == filter.Status:
                        authorizations.Add(authorization);
                        break;
                    case OAuthAuthorization:
                    case OAuthGrantMissing:
                        break;
                    case SystemStorageError effectiveFailure:
                        return effectiveFailure;
                }
            }

            if (docs.Count < PageSize)
            {
                break;
            }
        }

        return authorizations;
    }

    public ValueTask<OAuthGrantCountOutcome> CountAuthorizationsAsync(CancellationToken cancellationToken) =>
        CountAsync(AuthorizationsCol, null, cancellationToken);

    public async ValueTask<OAuthGrantCountOutcome> RevokeAuthorizationsAsync(OAuthGrantFilter filter, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filter);
        var found = await FindAuthorizationsAsync(filter with { Status = filter.Status ?? Statuses.Valid }, cancellationToken);
        return found switch
        {
            IReadOnlyList<OAuthAuthorization> authorizations => await RevokeFoundAsync(filter, authorizations, cancellationToken),
            SystemStorageError failure => failure,
        };
    }

    private async ValueTask<OAuthGrantCountOutcome> RevokeFoundAsync(OAuthGrantFilter filter, IReadOnlyList<OAuthAuthorization> authorizations, CancellationToken cancellationToken)
    {
        var denials = authorizations
            .Where(static authorization => authorization is { Id.Length: > 0, Subject.Length: > 0 })
            .Select(authorization => ledger.DenyFamily(authorization.Id!, authorization.Subject!))
            .Chunk(DocumentEngine.MaxTransactionOperations);
        foreach (var chunk in denials)
        {
            if (await ledger.WriteAsync(chunk, cancellationToken) is { } denyFailure)
            {
                return denyFailure;
            }
        }

        var where = Where(filter.Subject, filter.ApplicationId, null, Statuses.Valid, filter.Type);
        var updated = await SetStatusWhereAsync(AuthorizationsCol, where, Statuses.Revoked, cancellationToken);
        return updated switch
        {
            long => (long)authorizations.Count,
            SystemStorageError failure => failure,
        };
    }

    private string? _pruneAfter;

    private static FilterNode InBatch(string field, string[] ids) =>
        new(FilterOperator.In, field, System.Text.Json.JsonSerializer.SerializeToElement(ids, ServerJson.Options));

    public async ValueTask<OAuthGrantCountOutcome> PruneAuthorizationsAsync(DateTimeOffset threshold, CancellationToken cancellationToken)
    {
        var oldest = timeProvider.GetUtcNow() - AuthorizationPruneAge;
        var age = Before(CreationDateField, threshold < oldest ? threshold : oldest);
        long pruned = 0;
        for (var page = 0; page < 10; page++)
        {
            var where = _pruneAfter is { } after
                ? And(age, new FilterNode(FilterOperator.Gt, "id", SystemDocuments.ToElement(after)))
                : age;
            var found = await QueryAsync(AuthorizationsCol,
                new QueryRequest(Where: where, Sort: [new SortSpec("id")], Select: ["id"], Limit: PageSize, IncludeTotal: false),
                cancellationToken);
            if (found is SystemStorageError failure)
            {
                return failure;
            }

            var docs = found is IReadOnlyList<StoredDocument> listed ? listed : [];
            if (docs.Count == 0)
            {
                _pruneAfter = null;
                break;
            }

            var ids = docs.Select(static doc => doc.Id).ToArray();
            var grouped = await engine.AggregateAsync(AuthDb, TokensCol, new AggregateRequest(
                Where: InBatch(AuthorizationIdField, ids), GroupBy: [AuthorizationIdField],
                Metrics: [new AggregateMetric("count", AggregateFunction.Count)]), cancellationToken);
            OAuthGrantCountOutcome removed = grouped switch
            {
                AggregateResponse response => await DeleteOrphansAsync(ids, response, cancellationToken),
                CollectionNotFound nf => new SystemStorageError($"Collection '{nf.Name}' not found."),
                EngineValidationFailure v => new SystemStorageError(v.Message),
                StorageFailure s => new SystemStorageError(s.Detail),
            };
            if (removed is SystemStorageError error)
            {
                return error;
            }

            pruned += removed is long count ? count : 0;
            _pruneAfter = docs.Count < PageSize ? null : ids[^1];
            if (_pruneAfter is null)
            {
                break;
            }
        }

        return pruned;
    }

    private async ValueTask<OAuthGrantCountOutcome> DeleteOrphansAsync(string[] ids, AggregateResponse response, CancellationToken cancellationToken)
    {
        var candidates = ids.ToHashSet(StringComparer.Ordinal);
        foreach (var row in response.Rows)
        {
            if (!row.TryGetValue(AuthorizationIdField, out var value) || value.GetString() is not { } id)
            {
                return new SystemStorageError("Missing authorization identifier in token counts.");
            }

            candidates.Remove(id);
        }

        return candidates.Count == 0 ? 0L : await DeleteWhereAsync(AuthorizationsCol, InBatch("id", [.. candidates]), cancellationToken);
    }

    private async ValueTask<OAuthGrantSaveOutcome> RefreshAuthorizationVersionAsync(OAuthAuthorization authorization, string id, CancellationToken cancellationToken)
    {
        authorization.Id = id;
        var found = await GetAsync(AuthorizationsCol, id, cancellationToken);
        return found switch
        {
            StoredDocument doc => Stamp(authorization, doc),
            OAuthGrantMissing missing => missing,
            SystemStorageError failure => failure,
        };
    }

    private static OAuthGrantSaved Stamp(OAuthAuthorization authorization, StoredDocument doc)
    {
        authorization.Version = Version(doc);
        return new OAuthGrantSaved(doc.Id);
    }

    private async ValueTask<OAuthAuthorizationLookup> EffectiveAsync(OAuthAuthorization authorization, CancellationToken cancellationToken)
    {
        if (authorization.Status is not Statuses.Valid)
        {
            return authorization;
        }

        var denied = await ledger.IsGrantDeniedAsync(
            authorization.Id,
            authorization.ClientId ?? string.Empty,
            authorization.Subject ?? string.Empty,
            authorization.IssuedHlc,
            AuthLedger.Fingerprint(authorization.CredentialFingerprint),
            cancellationToken);
        return denied switch
        {
            bool revoked when revoked => Revoked(authorization),
            bool => authorization,
            SystemStorageError failure => failure,
        };
    }

    private static OAuthAuthorization Revoked(OAuthAuthorization authorization)
    {
        authorization.Status = Statuses.Revoked;
        return authorization;
    }

    private static System.Text.Json.JsonElement AuthorizationPayload(OAuthAuthorization authorization) =>
        Json(writer =>
        {
            writer.WriteString(ApplicationIdField, authorization.ApplicationId);
            writer.WriteString(ClientIdField, authorization.ClientId);
            writer.WriteString(SubjectField, authorization.Subject);
            writer.WriteString(StatusField, authorization.Status);
            writer.WriteString(TypeField, authorization.Type);
            writer.WriteStartArray(ScopesField);
            foreach (var scope in authorization.Scopes)
            {
                writer.WriteStringValue(scope);
            }

            writer.WriteEndArray();
            WriteProperties(writer, authorization.Properties);
            WriteOptional(writer, CreationDateField, authorization.CreationDate);
            writer.WriteNumber(IssuedHlcField, authorization.IssuedHlc);
            WriteOptional(writer, CredentialFingerprintField, authorization.CredentialFingerprint);
        });

    private static OAuthAuthorization ToAuthorization(StoredDocument doc) =>
        new()
        {
            Id = doc.Id,
            ApplicationId = SystemDocuments.ReadString(doc, ApplicationIdField),
            ClientId = SystemDocuments.ReadString(doc, ClientIdField),
            Subject = SystemDocuments.ReadString(doc, SubjectField),
            Status = SystemDocuments.ReadString(doc, StatusField),
            Type = SystemDocuments.ReadString(doc, TypeField),
            Scopes = ReadStrings(doc, ScopesField),
            Properties = ReadProperties(doc),
            CreationDate = SystemDocuments.ReadTimestamp(doc, CreationDateField) ?? doc.CreatedAt,
            IssuedHlc = AuthLedger.IssuedHlc(doc, IssuedHlcField),
            CredentialFingerprint = SystemDocuments.ReadString(doc, CredentialFingerprintField),
            Version = Version(doc),
        };

    public async ValueTask<OAuthGrantCountOutcome> RevokeSubjectAsync(string subject, CancellationToken cancellationToken)
    {
        var filter = new OAuthGrantFilter(Subject: subject);
        return await RevokeAuthorizationsAsync(filter, cancellationToken) switch
        {
            long authorizations => await RevokeTokensAsync(filter, cancellationToken) switch
            {
                long tokens => authorizations + tokens,
                SystemStorageError failure => failure,
            },
            SystemStorageError failure => failure,
        };
    }
}
