using System.Security.Cryptography;
using System.Text;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public sealed partial class AuthStore
{
    public async ValueTask<SocialStateCreateOutcome> CreateSocialStateAsync(
        string provider,
        string? returnUrl,
        string? expectedUserId,
        CancellationToken cancellationToken)
    {
        var state = crypto.GenerateUrlSafeToken(32);
        var verifier = crypto.GenerateUrlSafeToken(32);
        var challenge = CryptoService.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var payload = Payload(writer =>
        {
            writer.WriteString("state_hash", crypto.HashToken(state));
            writer.WriteString("provider", provider);
            writer.WriteString("code_verifier", crypto.EncryptSecret(verifier));
            if (expectedUserId is not null)
            {
                writer.WriteString(ExpectedUserIdField, expectedUserId);
            }
            if (returnUrl is not null)
            {
                writer.WriteString("return_url", returnUrl);
            }
            writer.WriteString("expires_at", FormatTimestamp(timeProvider.GetUtcNow().Add(config.Oidc.AuthCodeLifetime)));
        });
        var inserted = await InsertAsync(SocialStatesCol, payload, cancellationToken);
        return inserted switch
        {
            StoredDocument => new IssuedSocialState(state, challenge),
            UniqueConstraintFailure u => new SystemStorageError(u.Detail),
            SystemStorageError s => s,
        };
    }

    internal async ValueTask<string?> SocialReturnUrlAsync(string provider, string state, CancellationToken cancellationToken)
    {
        var found = await FindOneAsync(SocialStatesCol, Eq("state_hash", crypto.HashToken(state)), cancellationToken);
        return found switch
        {
            StoredDocument doc when string.Equals(GetString(doc, "provider"), provider, StringComparison.Ordinal) && !IsExpired(doc) => GetOptionalString(doc, "return_url"),
            StoredDocument => null,
            NoMatchingDocument => null,
            SystemStorageError => null,
        };
    }

    public async ValueTask<SocialStateConsumeOutcome> ConsumeSocialStateAsync(
        string provider,
        string state,
        CancellationToken cancellationToken)
    {
        var found = await FindOneAsync(SocialStatesCol, Eq("state_hash", crypto.HashToken(state)), cancellationToken);
        return found switch
        {
            StoredDocument doc => await RedeemSocialStateAsync(doc, provider, ledger.TokenKey("social-state", state), cancellationToken),
            NoMatchingDocument => new SocialStateInvalid("Sign-in state is invalid or was already used."),
            SystemStorageError s => s,
        };
    }

    public async ValueTask<SocialResolveOutcome> ResolveOrLinkSocialUserAsync(
        string provider,
        string providerUserId,
        string email,
        bool emailVerified,
        string name,
        string? expectedUserId,
        CancellationToken cancellationToken)
    {
        if (!emailVerified)
        {
            return new SocialEmailUnverified(provider);
        }

        if (AccountRules.NormalizeEmail(email) is not { } normalizedEmail)
        {
            return new SystemValidation("The provider returned an invalid email address.");
        }
        var filter = new FilterNode(
            FilterOperator.And,
            Children:
            [
                Eq("provider", provider),
                Eq("provider_user_id", providerUserId),
            ]);
        var linked = await FindOneAsync(SocialAccountsCol, filter, cancellationToken);
        return linked switch
        {
            StoredDocument account when expectedUserId is not null && GetString(account, "user_id") != expectedUserId => AccountMismatch(),
            StoredDocument account => await LinkedUserAsync(GetString(account, "user_id"), cancellationToken),
            NoMatchingDocument => await LinkByEmailAsync(provider, providerUserId, normalizedEmail, name, expectedUserId, cancellationToken),
            SystemStorageError s => s,
        };
    }

    private async ValueTask<SocialStateConsumeOutcome> RedeemSocialStateAsync(
        StoredDocument doc,
        string provider,
        string stateKey,
        CancellationToken cancellationToken)
    {
        var removed = await RemoveAsync(SocialStatesCol, doc.Id, cancellationToken);
        return removed switch
        {
            DocumentDeleted => ValidateSocialState(doc, provider, stateKey),
            DocumentNotFound => new SocialStateInvalid("Sign-in state is invalid or was already used."),
            SystemStorageError s => s,
        };
    }

    private SocialStateConsumeOutcome ValidateSocialState(StoredDocument doc, string provider, string stateKey)
    {
        if (!string.Equals(GetString(doc, "provider"), provider, StringComparison.Ordinal))
        {
            return new SocialStateInvalid("Sign-in state was issued for another provider.");
        }
        if (IsExpired(doc))
        {
            return new SocialStateInvalid("Sign-in state expired.");
        }

        var decrypted = crypto.DecryptSecret(GetString(doc, "code_verifier"));
        return decrypted switch
        {
            string verifier => new SocialStateGrant(provider, verifier, GetOptionalString(doc, "return_url"), stateKey, ParseExpiry(doc), GetOptionalString(doc, ExpectedUserIdField)),
            SecretDecryptFailed failed => new SocialStateInvalid(failed.Reason),
        };
    }

    private async ValueTask<SocialResolveOutcome> LinkedUserAsync(string userId, CancellationToken cancellationToken)
    {
        var user = await GetUserByIdAsync(userId, cancellationToken);
        return user switch
        {
            UserInfo info => info,
            UserNotFound missing => new SystemStorageError($"Linked user '{missing.UserId}' no longer exists."),
            SystemStorageError s => s,
        };
    }

    private static SystemConflict AccountMismatch() =>
        new("Choose the provider account connected to your current TerraScale account or one with the same verified email address.");

    private async ValueTask<SocialResolveOutcome> LinkByEmailAsync(
        string provider,
        string providerUserId,
        string email,
        string name,
        string? expectedUserId,
        CancellationToken cancellationToken)
    {
        var existing = await FindOneAsync(UsersCol, Eq("email", email), cancellationToken);
        return existing switch
        {
            StoredDocument userDoc when expectedUserId is not null && userDoc.Id != expectedUserId => AccountMismatch(),
            NoMatchingDocument when expectedUserId is not null => AccountMismatch(),
            StoredDocument userDoc => await LinkExistingOrRefuseDeletedAsync(userDoc, provider, providerUserId, email, cancellationToken),
            NoMatchingDocument => await CreateSocialUserAsync(provider, providerUserId, email, name, cancellationToken),
            SystemStorageError s => s,
        };
    }

    private async ValueTask<SocialResolveOutcome> LinkExistingOrRefuseDeletedAsync(
        StoredDocument userDoc,
        string provider,
        string providerUserId,
        string email,
        CancellationToken cancellationToken)
    {
        var deleted = await ledger.IsUserDeletedAsync(userDoc.Id, cancellationToken);
        return deleted switch
        {
            bool gone when gone => new SystemConflict("An account with this email already exists."),
            bool when !GetOptionalBool(userDoc, "email_verified") => new SocialEmailConflict(provider, email),
            bool => await LinkAsync(SystemStore.ToUserInfo(userDoc), provider, providerUserId, cancellationToken),
            SystemStorageError s => s,
        };
    }

    private async ValueTask<SocialResolveOutcome> CreateSocialUserAsync(
        string provider,
        string providerUserId,
        string email,
        string name,
        CancellationToken cancellationToken)
    {
        var gate = await PlatformFeatures.CheckAsync(features, PlatformFeatures.Signups, null, cancellationToken);
        return gate switch
        {
            PlatformFeatureEnabled => await InsertSocialUserAsync(provider, providerUserId, email, name, cancellationToken),
            PlatformFeatureDisabled disabled => disabled,
            SystemStorageError error => error,
        };
    }

    private async ValueTask<SocialResolveOutcome> InsertSocialUserAsync(
        string provider, string providerUserId, string email, string name, CancellationToken cancellationToken)
    {
        var displayName = AccountRules.NormalizeDisplayName(name.Length > AccountRules.MaxDisplayNameLength ? name[..AccountRules.MaxDisplayNameLength] : name) ?? AccountRules.DefaultDisplayName(email);
        var payload = Payload(writer =>
        {
            writer.WriteString("email", email);
            writer.WriteString("name", displayName);
            writer.WriteString("password_hash", string.Empty);
            writer.WriteBoolean("email_verified", true);
        });
        var inserted = await InsertAsync(UsersCol, payload, cancellationToken);
        return inserted switch
        {
            StoredDocument doc => await LinkAsync(SystemStore.ToUserInfo(doc), provider, providerUserId, cancellationToken),
            UniqueConstraintFailure => new SystemConflict("An account with this email already exists."),
            SystemStorageError s => s,
        };
    }

    private async ValueTask<SocialResolveOutcome> LinkAsync(
        UserInfo user,
        string provider,
        string providerUserId,
        CancellationToken cancellationToken)
    {
        var payload = Payload(writer =>
        {
            writer.WriteString("user_id", user.Id);
            writer.WriteString("provider", provider);
            writer.WriteString("provider_user_id", providerUserId);
            writer.WriteString("email", user.Email);
            writer.WriteBoolean("email_verified", true);
        });
        var inserted = await InsertAsync(SocialAccountsCol, payload, cancellationToken);
        return inserted switch
        {
            StoredDocument => user,
            UniqueConstraintFailure => new SystemConflict("This social account is already linked to a user."),
            SystemStorageError s => s,
        };
    }
}
