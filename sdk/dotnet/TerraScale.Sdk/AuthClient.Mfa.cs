namespace TerraScale.Sdk;

public sealed partial class AuthClient
{
    public Task<GetMfaStatusOutcome> GetMfaStatusAsync(CancellationToken cancellationToken = default) =>
        _transport.GetAsync<MfaStatus, GetMfaStatusOutcome>("auth/mfa", SdkWireJsonContext.Default.MfaStatus, static body => body, cancellationToken);

    public Task<SetupMfaOutcome> SetupMfaAsync(CancellationToken cancellationToken = default) =>
        _transport.PostEmptyAsync<MfaSetup, SetupMfaOutcome>("auth/mfa/setup", SdkWireJsonContext.Default.MfaSetup, static body => body, cancellationToken);

    public Task<ConfirmMfaOutcome> ConfirmMfaAsync(string code, CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<MfaCodeRequest, MfaConfirmation, ConfirmMfaOutcome>(
            HttpMethod.Post,
            "auth/mfa/confirm",
            new MfaCodeRequest(code),
            SdkWireJsonContext.Default.MfaCodeRequest,
            SdkWireJsonContext.Default.MfaConfirmation,
            static body => body,
            cancellationToken);

    public Task<DisableMfaOutcome> DisableMfaAsync(string? password, string code, CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<MfaDisableRequest, MfaDisabled, DisableMfaOutcome>(
            HttpMethod.Post,
            "auth/mfa/disable",
            new MfaDisableRequest(password, code),
            SdkWireJsonContext.Default.MfaDisableRequest,
            SdkWireJsonContext.Default.MfaDisabled,
            static body => body,
            cancellationToken);

    public Task<RegenerateMfaRecoveryCodesOutcome> RegenerateMfaRecoveryCodesAsync(string? password, string code, CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<MfaDisableRequest, MfaRecoveryCodes, RegenerateMfaRecoveryCodesOutcome>(
            HttpMethod.Post,
            "auth/mfa/recovery-codes",
            new MfaDisableRequest(password, code),
            SdkWireJsonContext.Default.MfaDisableRequest,
            SdkWireJsonContext.Default.MfaRecoveryCodes,
            static body => body,
            cancellationToken);

    public Task<CompleteMfaChallengeOutcome> CompleteMfaChallengeAsync(
        string challengeToken,
        string code,
        CancellationToken cancellationToken = default) =>
        CompleteMfaChallengeAsync(challengeToken, code, persistToken: false, cancellationToken);

    public Task<CompleteMfaChallengeOutcome> CompleteMfaChallengeAsync(
        string challengeToken,
        string code,
        bool persistToken,
        CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<MfaChallengeRequest, AuthResponse, CompleteMfaChallengeOutcome>(
            HttpMethod.Post,
            "auth/mfa/challenge",
            new MfaChallengeRequest(challengeToken, code),
            SdkWireJsonContext.Default.MfaChallengeRequest,
            SdkWireJsonContext.Default.AuthResponse,
            body => Persist(body, persistToken),
            cancellationToken);

    public Task<ExportAccountDataOutcome> ExportAccountDataAsync(CancellationToken cancellationToken = default) =>
        _transport.GetAsync<AccountDataExport, ExportAccountDataOutcome>(
            "auth/me/export",
            SdkWireJsonContext.Default.AccountDataExport,
            static body => body,
            cancellationToken);

    public Task<ExportAccountDataOutcome> ExportAccountDataAsync(AccountStepUp stepUp, CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<AccountStepUp, AccountDataExport, ExportAccountDataOutcome>(
            HttpMethod.Post,
            "auth/me/export",
            stepUp,
            SdkWireJsonContext.Default.AccountStepUp,
            SdkWireJsonContext.Default.AccountDataExport,
            static body => body,
            cancellationToken);

    private LoginOutcome MapLogin(LoginWireResponse body, bool persistToken)
    {
        if (body.MfaRequired && body.ChallengeToken is { Length: > 0 } challengeToken)
        {
            return new MfaChallengeRequired(challengeToken);
        }

        if (body.Token is { Length: > 0 } token && body.User is { } user)
        {
            return Persist(new AuthResponse(token, user), persistToken);
        }

        return (ApiFailure)new UnexpectedResponse(200, ApiErrorCodes.InvalidJson, "Login response carried neither a session token nor an MFA challenge.");
    }
}
