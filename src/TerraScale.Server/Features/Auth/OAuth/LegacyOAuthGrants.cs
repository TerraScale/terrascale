using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore;
using OpenIddict.Abstractions;
using OpenIddict.Server;
using OpenIddict.Server.AspNetCore;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;
using static OpenIddict.Abstractions.OpenIddictConstants;
using static OpenIddict.Server.OpenIddictServerEvents;

namespace TerraScale.Server.Features.Auth.OAuth;

internal sealed record LegacyGrant(StoredDocument Document, OAuthAuthorization Authorization, Redemption Redemption, bool IsCode);

internal sealed class ReadLegacyGrant(OAuthGrantStore grants, CryptoService crypto) : IOpenIddictServerHandler<ValidateTokenContext>
{
    public static OpenIddictServerHandlerDescriptor Descriptor { get; } =
        OpenIddictServerHandlerDescriptor.CreateBuilder<ValidateTokenContext>()
            .UseSingletonHandler<ReadLegacyGrant>()
            .SetOrder(OpenIddictServerHandlers.Protection.ValidatePrincipal.Descriptor.Order - 500)
            .SetType(OpenIddictServerHandlerType.Custom)
            .Build();

    public async ValueTask HandleAsync(ValidateTokenContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Principal is not null || context.Request is not { } request
            || context.EndpointType is not (OpenIddictServerEndpointType.Token or OpenIddictServerEndpointType.Revocation))
        {
            return;
        }

        var code = context.ValidTokenTypes.SetEquals([TokenTypeIdentifiers.Private.AuthorizationCode]) && context.Token.Length == 43;
        var refresh = context.Token.StartsWith("ts_rt_", StringComparison.Ordinal)
            && (context.ValidTokenTypes.Count == 0 || context.ValidTokenTypes.Contains(TokenTypeIdentifiers.RefreshToken));
        if (!code && !refresh)
        {
            return;
        }

        var hash = crypto.HashToken(context.Token);
        var grant = await grants.ReadLegacyAsync(code, hash, crypto.LegacyHashToken(context.Token), context.CancellationToken);
        if (grant is null || grant.Authorization.ClientId != request.ClientId)
        {
            return;
        }

        var identity = new ClaimsIdentity(OAuthServerSetup.Scheme, Claims.Name, Claims.Role);
        identity.SetClaim(Claims.Subject, grant.Authorization.Subject);
        identity.SetScopes(grant.Authorization.Scopes);
        identity.SetPresenters(grant.Authorization.ClientId!);
        identity.SetTokenType(code ? TokenTypeIdentifiers.Private.AuthorizationCode : TokenTypeIdentifiers.RefreshToken);
        identity.SetExpirationDate(grant.Redemption.TokenExpiresAt);
        if (code)
        {
            identity.SetClaim(Claims.Private.RedirectUri, SystemDocuments.ReadRequiredString(grant.Document, "redirect_uri"));
            identity.SetClaim(Claims.Private.CodeChallenge, SystemDocuments.ReadRequiredString(grant.Document, "code_challenge"));
            identity.SetClaim(Claims.Private.CodeChallengeMethod, SystemDocuments.ReadRequiredString(grant.Document, "code_challenge_method"));
            identity.SetClaim(Claims.Private.Nonce, SystemDocuments.ReadString(grant.Document, "nonce"));
        }

        context.Principal = new ClaimsPrincipal(identity);
        context.Transaction.GetHttpRequest()!.HttpContext.Items[typeof(LegacyGrant)] = grant;
    }
}

public sealed partial class OAuthGrantStore
{
    internal async ValueTask<LegacyGrant?> ReadLegacyAsync(bool code, string hash, string fallback, CancellationToken cancellationToken)
    {
        var collection = code ? "oauth_codes" : "oauth_refresh_tokens";
        var filter = code ? Eq("code_hash", hash) : InBatch("token_hash", [hash, fallback]);
        var found = await engine.QueryAsync(AuthDb, collection, new QueryRequest(Where: filter, Limit: 1, IncludeTotal: false), cancellationToken);
        var doc = found switch
        {
            QueryResponse response => response.Items.Count > 0 ? response.Items[0] : null,
            CollectionNotFound => null,
            EngineValidationFailure v => throw new OAuthStorageException(v.Message),
            StorageFailure s => throw new OAuthStorageException(s.Detail),
        };
        if (doc is null || SystemDocuments.ReadTimestamp(doc, "expires_at") is not { } expires)
        {
            return null;
        }

        var subject = SystemDocuments.ReadRequiredString(doc, "user_id");
        var family = SystemDocuments.ReadString(doc, "family_id") is { Length: > 0 } id ? id : "legacy_" + doc.Id;
        var authorization = new OAuthAuthorization
        {
            Id = family,
            ClientId = SystemDocuments.ReadRequiredString(doc, "client_id"),
            Subject = subject,
            Status = Statuses.Valid,
            Type = AuthorizationTypes.AdHoc,
            Scopes = [.. OAuthScopes.Parse(SystemDocuments.ReadRequiredString(doc, "scope"))],
            CreationDate = timeProvider.GetUtcNow(),
            IssuedHlc = AuthLedger.IssuedHlc(doc, code ? "issued_hlc" : "family_hlc"),
            CredentialFingerprint = SystemDocuments.ReadString(doc, CredentialFingerprintField),
        };
        var redemption = new Redemption(code ? RedemptionKind.AuthCode : RedemptionKind.RefreshToken, hash, subject, family, null, expires);
        return new LegacyGrant(doc, authorization, redemption, code);
    }

    internal async ValueTask<OAuthTokenRedeemOutcome> MigrateAsync(LegacyGrant grant, string applicationId, CancellationToken cancellationToken)
    {
        var authorization = grant.Authorization;
        var family = authorization.Id!;
        var field = grant.IsCode ? "consumed" : "revoked";
        if (!grant.Document.Data.TryGetValue(field, out var used) || used.ValueKind != JsonValueKind.False)
        {
            return await DenyFamilyAsync(family, authorization.Subject!, cancellationToken) is { } failure
                ? failure : new OAuthTokenReplayed(family);
        }

        var checkedGrant = await EffectiveAsync(authorization, cancellationToken);
        if (checkedGrant is SystemStorageError error)
        {
            return error;
        }
        if (checkedGrant is not OAuthAuthorization { Status: Statuses.Valid })
        {
            return new OAuthTokenReplayed(family);
        }

        authorization.ApplicationId = applicationId;
        var result = await engine.ExecuteTransactionConditionalAsync(AuthDb, new TransactionRequest(
        [
            new TransactionOperation(TransactionOpKind.Update, grant.IsCode ? "oauth_codes" : "oauth_refresh_tokens",
                grant.Document.Id, Json(writer => writer.WriteBoolean(field, true))),
            ledger.Redeem(grant.Redemption),
            new TransactionOperation(TransactionOpKind.Create, AuthorizationsCol, family, AuthorizationPayload(authorization)),
        ]), [Version(grant.Document), null, null], cancellationToken);
        return result switch
        {
            TransactionResponse => await ledger.ResolveReuseAsync(grant.Redemption.TokenHash, cancellationToken) switch
            {
                SingleRedemption => new OAuthTokenRedeemed(family),
                ReuseDetected => new OAuthTokenReplayed(family),
                SystemStorageError failure => failure,
            },
            PreconditionFailed or UniqueConstraintFailure => await DenyFamilyAsync(family, authorization.Subject!, cancellationToken) is { } failure
                ? failure : new OAuthTokenReplayed(family),
            DocumentNotFound or CollectionNotFound or ForeignKeyFailure => new OAuthTokenReplayed(family),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }
}
