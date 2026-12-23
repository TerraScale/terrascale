using System.Security.Cryptography;
using TerraScale.Ui.Runtime;
using TerraScale.Endpoints;
using TerraScale.Server.Features.Auth.Mfa;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public sealed class SocialCallbackEndpoint(
    AuthStore authStore,
    SocialAuthAdapter social,
    SystemStore systemStore,
    DeletedAccounts deletedAccounts,
    MfaStore mfaStore,
    PlatformBootstrap platformBootstrap,
    AuthLedger ledger,
    RequestAuth requestAuth)
    : EndpointWithoutRequest<IResult>
{
    private const string DefaultReturnUrl = "/app";

    public override void Configure()
    {
        Get("/auth/social/{provider}/callback");
        AllowAnonymous();
        Tags("Auth");
        Metadata(new ExcludeFromDescriptionAttribute());
        Produces(StatusCodes.Status302Found);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status502BadGateway);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        AuthHttp.NoStore(HttpContext);
        var provider = AuthHttp.RouteValue(HttpContext, "provider");
        if (AuthHttp.QueryValue(HttpContext, "state") is not { } state)
        {
            return SocialRecovery.Render(HttpContext, RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_request", "state is required."));
        }
        if (!AuthHttp.SocialStateCookieMatches(HttpContext, state))
        {
            return SocialRecovery.Render(HttpContext, RequestAuth.ErrorResult(
                StatusCodes.Status400BadRequest,
                "invalid_state",
                "Sign-in state cookie is missing or does not match the state parameter."));
        }

        AuthHttp.DeleteSocialStateCookie(HttpContext);
        var denied = AuthHttp.QueryValue(HttpContext, "error") is not null;
        if (denied || AuthHttp.QueryValue(HttpContext, "code") is not { } code)
        {
            var failure = denied
                ? RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "social_denied", "The provider declined the sign-in request.")
                : RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_request", "code and state are required.");
            var next = SocialRecovery.WantsHtml(HttpContext) ? await authStore.SocialReturnUrlAsync(provider, state, cancellationToken) : null;
            return SocialRecovery.Render(HttpContext, failure, next);
        }

        var consumed = await authStore.ConsumeSocialStateAsync(provider, state, cancellationToken);
        return consumed switch
        {
            SocialStateGrant grant => await ContinueAsync(grant, code, cancellationToken),
            SocialStateInvalid invalid => SocialRecovery.Render(HttpContext, RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_state", invalid.Reason)),
            SystemStorageError s => SocialRecovery.Render(HttpContext, RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message)),
        };
    }

    private async ValueTask<IResult> ContinueAsync(SocialStateGrant grant, string code, CancellationToken cancellationToken)
    {
        var result = grant.ExpectedUserId is { } expected
            ? await AccountAccess.WithUserAsync(requestAuth, HttpContext, user => user.UserId == expected
                ? ExchangeAsync(grant, code, cancellationToken)
                : ValueTask.FromResult(RequestAuth.ErrorResult(StatusCodes.Status409Conflict, "account_changed", "Your account changed. Start again from account settings.")), cancellationToken)
            : await ExchangeAsync(grant, code, cancellationToken);
        return SocialRecovery.Render(HttpContext, result, grant.ReturnUrl);
    }

    private async ValueTask<IResult> ExchangeAsync(SocialStateGrant grant, string code, CancellationToken cancellationToken)
    {
        var profile = await social.ExchangeCodeAndFetchProfileAsync(
            grant.Provider,
            code,
            grant.CodeVerifier,
            social.CallbackUrl(grant.Provider),
            cancellationToken);
        return profile switch
        {
            SocialUserProfile user => await SignInAsync(user, grant, cancellationToken),
            SocialProviderUnsupported unsupported => RequestAuth.ErrorResult(
                StatusCodes.Status404NotFound,
                "provider_not_supported",
                $"Social provider '{unsupported.Provider}' is not supported."),
            SocialProviderNotConfigured notConfigured => RequestAuth.ErrorResult(
                StatusCodes.Status503ServiceUnavailable,
                "provider_not_configured",
                $"Social provider '{notConfigured.Provider}' is not configured on this server."),
            SocialUpstreamFailure failure => RequestAuth.ErrorResult(
                StatusCodes.Status502BadGateway,
                "social_upstream_error",
                $"{failure.Provider}: {failure.Reason}"),
        };
    }

    private ValueTask<IResult> SignInAsync(SocialUserProfile profile, SocialStateGrant grant, CancellationToken cancellationToken) =>
        SignInAttemptAsync(profile, grant, allowReclaim: grant.ExpectedUserId is null, cancellationToken);

    private async ValueTask<IResult> SignInAttemptAsync(SocialUserProfile profile, SocialStateGrant grant, bool allowReclaim, CancellationToken cancellationToken)
    {
        var outcome = await authStore.ResolveOrLinkSocialUserAsync(
            profile.Provider,
            profile.ProviderUserId,
            profile.Email,
            profile.EmailVerified,
            profile.Name,
            grant.ExpectedUserId,
            cancellationToken);
        return outcome switch
        {
            UserInfo user => await UnlessDeletedAsync(user, grant, cancellationToken),
            PlatformFeatureDisabled => PlatformFeatures.Disabled(),
            SocialEmailUnverified unverified => RequestAuth.ErrorResult(
                StatusCodes.Status403Forbidden,
                "email_unverified",
                $"The {unverified.Provider} account email address is not verified."),
            SocialEmailConflict conflict => RequestAuth.ErrorResult(
                StatusCodes.Status409Conflict,
                "social_email_conflict",
                $"An account for {conflict.Email} already exists with a password and an unverified email address. Verify your TerraScale email address before linking {conflict.Provider} from account settings."),
            SystemConflict c when allowReclaim => await ReclaimDeletedSocialEmailAsync(profile, grant, c, cancellationToken),
            SystemConflict c => RequestAuth.ErrorResult(StatusCodes.Status409Conflict, "conflict", c.Message),
            SystemValidation v => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "social_profile_invalid", v.Message),
            SystemStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }

    private async ValueTask<IResult> ReclaimDeletedSocialEmailAsync(SocialUserProfile profile, SocialStateGrant grant, SystemConflict conflict, CancellationToken cancellationToken)
    {
        var reclaimed = await deletedAccounts.ReclaimEmailAsync(AccountRules.NormalizeEmail(profile.Email), cancellationToken);
        return reclaimed switch
        {
            bool erased when erased => await SignInAttemptAsync(profile, grant, allowReclaim: false, cancellationToken),
            bool => RequestAuth.ErrorResult(StatusCodes.Status409Conflict, "conflict", conflict.Message),
            SystemStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }

    private async ValueTask<IResult> UnlessDeletedAsync(UserInfo user, SocialStateGrant grant, CancellationToken cancellationToken)
    {
        var deleted = await ledger.IsUserDeletedAsync(user.Id, cancellationToken);
        return deleted switch
        {
            bool gone when gone => RequestAuth.ErrorResult(StatusCodes.Status403Forbidden, "account_deleted", "This account was deleted."),
            bool => await BootstrapAndEnforceMfaAsync(user, grant, cancellationToken),
            SystemStorageError s => AccountAccess.StorageFailure(s),
        };
    }

    private async ValueTask<IResult> BootstrapAndEnforceMfaAsync(UserInfo user, SocialStateGrant grant, CancellationToken cancellationToken)
    {
        await platformBootstrap.EnsureForUserIfOwnerAsync(user, cancellationToken);
        return await EnforceMfaAsync(user, grant, cancellationToken);
    }

    private async ValueTask<IResult> EnforceMfaAsync(UserInfo user, SocialStateGrant grant, CancellationToken cancellationToken)
    {
        var enabled = await mfaStore.IsEnabledAsync(user.Id, cancellationToken);
        return enabled switch
        {
            bool required => await RedeemStateAsync(user, grant, required, cancellationToken),
            SystemStorageError s => AccountAccess.StorageFailure(s),
        };
    }

    private async ValueTask<IResult> RedeemStateAsync(UserInfo user, SocialStateGrant grant, bool mfaRequired, CancellationToken cancellationToken)
    {
        var sessionId = mfaRequired ? string.Empty : Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(13));
        var reuse = await ledger.RecordAndCheckAsync(
            [new Redemption(RedemptionKind.SocialState, grant.StateKey, user.Id, sessionId, null, grant.ExpiresAt)],
            cancellationToken);
        return reuse switch
        {
            SingleRedemption when mfaRequired => await ChallengeAsync(user, grant.ReturnUrl, cancellationToken),
            SingleRedemption => await IssueSessionAsync(user.Id, sessionId, grant.ReturnUrl, cancellationToken),
            ReuseDetected => RequestAuth.ErrorResult(
                StatusCodes.Status400BadRequest,
                "invalid_state",
                "Sign-in state was already used on another server; every sign-in made with it was revoked. Sign in again."),
            SystemStorageError s => AccountAccess.StorageFailure(s),
        };
    }

    private async ValueTask<IResult> ChallengeAsync(UserInfo user, string? returnUrl, CancellationToken cancellationToken)
    {
        var challenge = await mfaStore.CreateChallengeAsync(user.Id, cancellationToken);
        return challenge switch
        {
            IssuedMfaChallenge issued => ChallengeRedirect(issued, returnUrl),
            SystemStorageError s => AccountAccess.StorageFailure(s),
        };
    }

    private IResult ChallengeRedirect(IssuedMfaChallenge issued, string? returnUrl)
    {
        DashboardCookies.SetMfaChallenge(HttpContext, issued.ChallengeToken);
        return Results.Redirect(DashboardUrls.WithNext(DashboardUrls.LoginMfa, SafeReturnUrl(returnUrl)));
    }

    private async ValueTask<IResult> IssueSessionAsync(string userId, string sessionId, string? returnUrl, CancellationToken cancellationToken)
    {
        var issued = await systemStore.IssueSessionForUserAsync(userId, sessionId, AuthHttp.SignInClientOf(HttpContext), cancellationToken);
        return issued switch
        {
            AuthResponse auth => await CompleteAsync(auth, returnUrl, cancellationToken),
            UserNotFound => AccountAccess.UserGone(),
            SystemStorageError s => AccountAccess.StorageFailure(s),
        };
    }

    private async ValueTask<IResult> CompleteAsync(AuthResponse auth, string? returnUrl, CancellationToken cancellationToken)
    {
        await AuthHttp.RevokePriorSessionAsync(HttpContext, systemStore, auth.Token, cancellationToken);
        AuthHttp.AppendSessionCookie(HttpContext, auth.Token);
        return Results.Redirect(SafeReturnUrl(returnUrl));
    }

    private static string SafeReturnUrl(string? returnUrl) =>
        returnUrl is { } target && AuthHttp.IsSafeReturnUrl(target) ? target : DefaultReturnUrl;
}
