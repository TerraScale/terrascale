using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace TerraScale.Server.Features.Auth.OAuth;

public readonly union OAuthTokenLookup(OAuthToken, OAuthGrantMissing, SystemStorageError);

public readonly union OAuthTokensOutcome(IReadOnlyList<OAuthToken>, SystemStorageError);

public readonly record struct OAuthTokenRedeemed(string Id);

public readonly record struct OAuthTokenReplayed(string Id);

public readonly union OAuthTokenRedeemOutcome(OAuthTokenRedeemed, OAuthTokenReplayed, SystemStorageError);

public sealed partial class OAuthGrantStore
{
    private static readonly string[] LegacyCollections = ["oauth_codes", "oauth_refresh_tokens"];
    private const string RedemptionPurpose = "oauth_token";

    private readonly Lock _redeemGate = new();
    private readonly HashSet<string> _redeeming = new(StringComparer.Ordinal);

    public async ValueTask<OAuthGrantSaveOutcome> CreateTokenAsync(OAuthToken token, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(token);
        token.CreationDate ??= timeProvider.GetUtcNow();
        var inserted = await InsertAsync(TokensCol, TokenPayload(token), cancellationToken);
        return inserted switch
        {
            OAuthGrantSaved saved => await RefreshTokenVersionAsync(token, saved.Id, cancellationToken),
            OAuthGrantMissing missing => missing,
            OAuthGrantStale stale => stale,
            SystemStorageError failure => failure,
        };
    }

    public async ValueTask<OAuthGrantSaveOutcome> UpdateTokenAsync(OAuthToken token, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(token);
        if (token.Id is not { Length: > 0 } id)
        {
            return new OAuthGrantMissing(string.Empty);
        }

        var (outcome, doc) = await UpdateAsync(TokensCol, id, token.Version, TokenPayload(token), cancellationToken);
        if (doc is not null)
        {
            token.Version = Version(doc);
        }

        return outcome;
    }

    public async ValueTask<OAuthGrantDeleteOutcome> DeleteTokenAsync(OAuthToken token, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(token);
        return token.Id is { Length: > 0 } id
            ? await DeleteAsync(TokensCol, id, cancellationToken)
            : new OAuthGrantMissing(string.Empty);
    }

    public async ValueTask<OAuthTokenLookup> FindTokenAsync(string id, CancellationToken cancellationToken)
    {
        var found = await GetAsync(TokensCol, id, cancellationToken);
        return found switch
        {
            StoredDocument doc => ToToken(doc),
            OAuthGrantMissing missing => missing,
            SystemStorageError failure => failure,
        };
    }

    public async ValueTask<OAuthTokenLookup> FindTokenByReferenceAsync(string referenceId, CancellationToken cancellationToken)
    {
        var found = await QueryAsync(TokensCol, new QueryRequest(Where: Eq(ReferenceIdField, referenceId), Limit: 1, IncludeTotal: false), cancellationToken);
        return found switch
        {
            IReadOnlyList<StoredDocument> { Count: > 0 } docs => ToToken(docs[0]),
            IReadOnlyList<StoredDocument> => new OAuthGrantMissing(referenceId),
            SystemStorageError failure => failure,
        };
    }

    public async ValueTask<OAuthTokensOutcome> FindTokensAsync(OAuthGrantFilter filter, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filter);
        var where = Where(filter.Subject, filter.ApplicationId, filter.AuthorizationId, filter.Status, filter.Type);
        var tokens = new List<OAuthToken>();
        for (var page = 0; page < MaxPages; page++)
        {
            var found = await QueryAsync(
                TokensCol,
                new QueryRequest(Where: where, Sort: [new SortSpec("id")], Limit: PageSize, Offset: tokens.Count, IncludeTotal: false),
                cancellationToken);
            switch (found)
            {
                case IReadOnlyList<StoredDocument> docs:
                    tokens.AddRange(docs.Select(ToToken));
                    if (docs.Count < PageSize)
                    {
                        return tokens;
                    }

                    break;
                case SystemStorageError failure:
                    return failure;
            }
        }

        return tokens;
    }

    public ValueTask<OAuthGrantCountOutcome> CountTokensAsync(CancellationToken cancellationToken) =>
        CountAsync(TokensCol, null, cancellationToken);

    public ValueTask<OAuthGrantCountOutcome> RevokeTokensAsync(OAuthGrantFilter filter, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filter);
        var live = new FilterNode(
            FilterOperator.In,
            StatusField,
            System.Text.Json.JsonSerializer.SerializeToElement(new[] { Statuses.Valid, Statuses.Inactive }, ServerJson.Options));
        var where = And(Where(filter.Subject, filter.ApplicationId, filter.AuthorizationId, filter.Status, filter.Type), live);
        return SetStatusWhereAsync(TokensCol, where, Statuses.Revoked, cancellationToken);
    }

    public async ValueTask<OAuthGrantCountOutcome> PruneTokensAsync(DateTimeOffset threshold, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var cutoff = threshold < now ? threshold : now;
        foreach (var legacy in LegacyCollections)
        {
            if (await DeleteWhereAsync(legacy, Before("expires_at", cutoff), cancellationToken, limit: 5000) is SystemStorageError error)
            {
                return error;
            }
        }

        return await DeleteWhereAsync(TokensCol, Before(ExpirationDateField, cutoff), cancellationToken, limit: 5000);
    }

    public async ValueTask<OAuthTokenRedeemOutcome> RedeemTokenAsync(OAuthToken token, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(token);
        if (token.Id is not { Length: > 0 } id || token.Status != Statuses.Valid || token.Version is null)
        {
            return new OAuthTokenReplayed(string.Empty);
        }

        lock (_redeemGate)
        {
            if (!_redeeming.Add(id))
            {
                return new OAuthTokenReplayed(id);
            }
        }

        try
        {
            return await CommitRedemptionAsync(token, id, cancellationToken);
        }
        finally
        {
            lock (_redeemGate)
            {
                _redeeming.Remove(id);
            }
        }
    }

    public async ValueTask<SystemStorageError?> DenyTokenFamilyAsync(OAuthToken token, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(token);
        return token is { AuthorizationId: { Length: > 0 } authorizationId, Subject: { Length: > 0 } subject }
            ? await DenyFamilyAsync(authorizationId, subject, cancellationToken)
            : null;
    }

    public async ValueTask<SystemStorageError?> RevokeFamilyAsync(string authorizationId, string subject, CancellationToken cancellationToken)
    {
        if (await DenyFamilyAsync(authorizationId, subject, cancellationToken) is { } failure)
        {
            return failure;
        }

        var filter = And(Eq("id", authorizationId), Eq(SubjectField, subject), Eq(StatusField, Statuses.Valid));
        if (await SetStatusWhereAsync(AuthorizationsCol, filter, Statuses.Revoked, cancellationToken) is SystemStorageError error)
        {
            return error;
        }

        return await RevokeTokensAsync(new OAuthGrantFilter(AuthorizationId: authorizationId), cancellationToken) switch
        {
            long => null,
            SystemStorageError tokenFailure => tokenFailure,
        };
    }

    public ValueTask<SystemStorageError?> DenyFamilyAsync(string authorizationId, string subject, CancellationToken cancellationToken) =>
        ledger.WriteAsync([ledger.DenyFamily(authorizationId, subject)], cancellationToken);

    private async ValueTask<OAuthTokenRedeemOutcome> CommitRedemptionAsync(OAuthToken token, string id, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var redemption = new Redemption(
            token.Type is TokenTypeIdentifiers.Private.AuthorizationCode ? RedemptionKind.AuthCode : RedemptionKind.RefreshToken,
            ledger.TokenKey(RedemptionPurpose, id),
            token.Subject ?? string.Empty,
            token.AuthorizationId ?? string.Empty,
            null,
            token.ExpirationDate ?? now.Add(config.Oidc.RefreshTokenLifetime));
        token.Status = Statuses.Redeemed;
        token.RedemptionDate ??= now;
        var committed = await engine.ExecuteTransactionConditionalAsync(
            AuthDb,
            new TransactionRequest(
            [
                new TransactionOperation(
                    TransactionOpKind.Update,
                    TokensCol,
                    id,
                    Json(writer =>
                    {
                        writer.WriteString(StatusField, Statuses.Redeemed);
                        WriteOptional(writer, RedemptionDateField, token.RedemptionDate);
                    })),
                ledger.Redeem(redemption),
            ]),
            [token.Version, null],
            cancellationToken);
        return committed switch
        {
            TransactionResponse response => await ConfirmSingleRedemptionAsync(token, redemption, response, cancellationToken),
            DocumentNotFound or PreconditionFailed => new OAuthTokenReplayed(id),
            UniqueConstraintFailure => await ResolveReplayAsync(id, redemption, cancellationToken),
            CollectionNotFound nf => new SystemStorageError($"Collection '{nf.Name}' not found."),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask<OAuthTokenRedeemOutcome> ConfirmSingleRedemptionAsync(
        OAuthToken token,
        Redemption redemption,
        TransactionResponse response,
        CancellationToken cancellationToken)
    {
        if (response.Results.FirstOrDefault(result => result.Collection == TokensCol)?.Document is { } doc)
        {
            token.Version = Version(doc);
        }

        var reuse = await ledger.ResolveReuseAsync(redemption.TokenHash, cancellationToken);
        return reuse switch
        {
            SingleRedemption => new OAuthTokenRedeemed(token.Id!),
            ReuseDetected => new OAuthTokenReplayed(token.Id!),
            SystemStorageError failure => failure,
        };
    }

    private async ValueTask<OAuthTokenRedeemOutcome> ResolveReplayAsync(string id, Redemption redemption, CancellationToken cancellationToken)
    {
        var replay = await ledger.ResolveReplayAsync([redemption], cancellationToken);
        return replay switch
        {
            NoReplay => new OAuthTokenReplayed(id),
            ReuseDetected => new OAuthTokenReplayed(id),
            SystemStorageError failure => failure,
        };
    }

    private async ValueTask<OAuthGrantSaveOutcome> RefreshTokenVersionAsync(OAuthToken token, string id, CancellationToken cancellationToken)
    {
        token.Id = id;
        var found = await GetAsync(TokensCol, id, cancellationToken);
        return found switch
        {
            StoredDocument doc => Stamp(token, doc),
            OAuthGrantMissing missing => missing,
            SystemStorageError failure => failure,
        };
    }

    private static OAuthGrantSaved Stamp(OAuthToken token, StoredDocument doc)
    {
        token.Version = Version(doc);
        return new OAuthGrantSaved(doc.Id);
    }

    private static System.Text.Json.JsonElement TokenPayload(OAuthToken token) =>
        Json(writer =>
        {
            WriteOptional(writer, ApplicationIdField, token.ApplicationId);
            WriteOptional(writer, AuthorizationIdField, token.AuthorizationId);
            WriteOptional(writer, SubjectField, token.Subject);
            writer.WriteString(StatusField, token.Status ?? Statuses.Valid);
            writer.WriteString(TypeField, token.Type ?? string.Empty);
            WriteOptional(writer, CreationDateField, token.CreationDate);
            WriteOptional(writer, ExpirationDateField, token.ExpirationDate);
            WriteOptional(writer, RedemptionDateField, token.RedemptionDate);
            WriteOptional(writer, PayloadField, token.Payload);
            WriteOptional(writer, ReferenceIdField, token.ReferenceId);
            WriteProperties(writer, token.Properties);
        });

    private static OAuthToken ToToken(StoredDocument doc) =>
        new()
        {
            Id = doc.Id,
            ApplicationId = SystemDocuments.ReadString(doc, ApplicationIdField),
            AuthorizationId = SystemDocuments.ReadString(doc, AuthorizationIdField),
            Subject = SystemDocuments.ReadString(doc, SubjectField),
            Status = SystemDocuments.ReadString(doc, StatusField),
            Type = SystemDocuments.ReadString(doc, TypeField),
            CreationDate = SystemDocuments.ReadTimestamp(doc, CreationDateField),
            ExpirationDate = SystemDocuments.ReadTimestamp(doc, ExpirationDateField),
            RedemptionDate = SystemDocuments.ReadTimestamp(doc, RedemptionDateField),
            Payload = SystemDocuments.ReadString(doc, PayloadField),
            ReferenceId = SystemDocuments.ReadString(doc, ReferenceIdField),
            Properties = ReadProperties(doc),
            Version = Version(doc),
        };
}
