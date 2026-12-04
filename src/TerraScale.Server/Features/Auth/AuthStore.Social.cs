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

    public async ValueTask<SocialStateConsumeOutcome> ConsumeSocialStateAsync(
        string provider,
        string state,
        CancellationToken cancellationToken)
    {
        var found = await FindOneAsync(SocialStatesCol, Eq("state_hash", crypto.HashToken(state)), cancellationToken);
        return found switch
        {
            StoredDocument doc => await RedeemSocialStateAsync(doc, provider, cancellationToken),
            NoMatchingDocument => new SocialStateInvalid("Sign-in state is invalid or was already used."),
            SystemStorageError s => s,
        };
    }

    public async ValueTask<SocialLoginOutcome> FindOrLinkSocialUserAsync(
        string provider,
        string providerUserId,
        string email,
        bool emailVerified,
        string name,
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
            StoredDocument account => await SignInLinkedUserAsync(GetString(account, "user_id"), cancellationToken),
            NoMatchingDocument => await LinkByEmailAsync(provider, providerUserId, normalizedEmail, name, cancellationToken),
            SystemStorageError s => s,
        };
    }

    private async ValueTask<SocialStateConsumeOutcome> RedeemSocialStateAsync(
        StoredDocument doc,
        string provider,
        CancellationToken cancellationToken)
    {
        var removed = await RemoveAsync(SocialStatesCol, doc.Id, cancellationToken);
        return removed switch
        {
            DocumentDeleted => ValidateSocialState(doc, provider),
            DocumentNotFound => new SocialStateInvalid("Sign-in state is invalid or was already used."),
            SystemStorageError s => s,
        };
    }

    private SocialStateConsumeOutcome ValidateSocialState(StoredDocument doc, string provider)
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
            string verifier => new SocialStateGrant(provider, verifier, GetOptionalString(doc, "return_url")),
            SecretDecryptFailed failed => new SocialStateInvalid(failed.Reason),
        };
    }

    private async ValueTask<SocialLoginOutcome> SignInLinkedUserAsync(string userId, CancellationToken cancellationToken)
    {
        var user = await GetUserByIdAsync(userId, cancellationToken);
        return user switch
        {
            UserInfo info => await IssueSessionAsync(info, cancellationToken),
            UserNotFound missing => new SystemStorageError($"Linked user '{missing.UserId}' no longer exists."),
            SystemStorageError s => s,
        };
    }

    private async ValueTask<SocialLoginOutcome> LinkByEmailAsync(
        string provider,
        string providerUserId,
        string email,
        string name,
        CancellationToken cancellationToken)
    {
        var existing = await FindOneAsync(UsersCol, Eq("email", email), cancellationToken);
        return existing switch
        {
            StoredDocument userDoc when !GetOptionalBool(userDoc, "email_verified") => new SocialEmailConflict(provider, email),
            StoredDocument userDoc => await LinkAndSignInAsync(ToUserInfo(userDoc), provider, providerUserId, cancellationToken),
            NoMatchingDocument => await CreateSocialUserAsync(provider, providerUserId, email, name, cancellationToken),
            SystemStorageError s => s,
        };
    }

    private async ValueTask<SocialLoginOutcome> CreateSocialUserAsync(
        string provider,
        string providerUserId,
        string email,
        string name,
        CancellationToken cancellationToken)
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
            StoredDocument doc => await LinkAndSignInAsync(ToUserInfo(doc), provider, providerUserId, cancellationToken),
            UniqueConstraintFailure => new SystemConflict("An account with this email already exists."),
            SystemStorageError s => s,
        };
    }

    private async ValueTask<SocialLoginOutcome> LinkAndSignInAsync(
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
            StoredDocument => await IssueSessionAsync(user, cancellationToken),
            UniqueConstraintFailure => new SystemConflict("This social account is already linked to a user."),
            SystemStorageError s => s,
        };
    }

    private async ValueTask<SocialLoginOutcome> IssueSessionAsync(UserInfo user, CancellationToken cancellationToken)
    {
        var rawToken = crypto.GenerateSecretToken("ts_sess");
        var payload = Payload(writer =>
        {
            writer.WriteString("user_id", user.Id);
            writer.WriteString("token_hash", crypto.HashToken(rawToken));
            writer.WriteString("expires_at", FormatTimestamp(timeProvider.GetUtcNow().Add(SystemStore.SessionLifetime)));
        });
        var inserted = await InsertAsync(SessionsCol, payload, cancellationToken);
        return inserted switch
        {
            StoredDocument => new AuthResponse(rawToken, user),
            UniqueConstraintFailure u => new SystemStorageError(u.Detail),
            SystemStorageError s => s,
        };
    }
}
