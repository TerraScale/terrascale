using System.Text;

namespace TerraScale;

public readonly record struct MfaChallengeRequired(string ChallengeToken)
{
    private bool PrintMembers(StringBuilder builder) =>
        SdkRedaction.Print(builder, (nameof(ChallengeToken), SdkRedaction.Secret(ChallengeToken)));
}

public sealed record MfaStatus(bool Enabled, int RecoveryCodesRemaining, DateTimeOffset? EnabledAt);

public sealed record MfaSetup(string Secret, string OtpauthUri, IReadOnlyList<string> RecoveryCodes)
{
    private bool PrintMembers(StringBuilder builder) => SdkRedaction.Print(
        builder,
        (nameof(Secret), SdkRedaction.Secret(Secret)),
        (nameof(OtpauthUri), SdkRedaction.Secret(OtpauthUri)),
        (nameof(RecoveryCodes), SdkRedaction.Secrets(RecoveryCodes)));
}

public sealed record MfaConfirmation(bool Enabled, int RecoveryCodesRemaining);

public sealed record MfaDisabled(bool Enabled);

public sealed record MfaRecoveryCodes(IReadOnlyList<string> RecoveryCodes)
{
    private bool PrintMembers(StringBuilder builder) =>
        SdkRedaction.Print(builder, (nameof(RecoveryCodes), SdkRedaction.Secrets(RecoveryCodes)));
}

public sealed record MfaCodeRequest(string Code)
{
    private bool PrintMembers(StringBuilder builder) =>
        SdkRedaction.Print(builder, (nameof(Code), SdkRedaction.Secret(Code)));
}

public sealed record MfaDisableRequest(string? Password, string Code)
{
    private bool PrintMembers(StringBuilder builder) =>
        SdkRedaction.Print(builder, (nameof(Password), SdkRedaction.Secret(Password)), (nameof(Code), SdkRedaction.Secret(Code)));
}

public sealed record MfaChallengeRequest(string ChallengeToken, string Code)
{
    private bool PrintMembers(StringBuilder builder) =>
        SdkRedaction.Print(builder, (nameof(ChallengeToken), SdkRedaction.Secret(ChallengeToken)), (nameof(Code), SdkRedaction.Secret(Code)));
}

public sealed record LoginWireResponse(string? Token, UserInfo? User, bool MfaRequired = false, string? ChallengeToken = null)
{
    private bool PrintMembers(StringBuilder builder) => SdkRedaction.Print(
        builder,
        (nameof(Token), SdkRedaction.Secret(Token)),
        (nameof(User), User),
        (nameof(MfaRequired), MfaRequired),
        (nameof(ChallengeToken), SdkRedaction.Secret(ChallengeToken)));
}

public sealed record AccountDataExport(
    DateTimeOffset ExportedAt,
    AccountExportProfile Account,
    IReadOnlyList<AccountExportSession> Sessions,
    IReadOnlyList<AccountExportOAuthClient> OAuthClients,
    IReadOnlyList<AccountExportProject> Projects,
    AccountExportSubscription? Subscription,
    AccountUsage? Usage)
{
    public IReadOnlyList<AccountExportMembership>? Memberships { get; init; }
}

public sealed record AccountExportMembership(string ProjectId, string ProjectName, string Role, DateTimeOffset JoinedAt);

public sealed record AccountExportProfile(string Id, string Email, string Name, DateTimeOffset CreatedAt, bool EmailVerified, bool MfaEnabled);

public sealed record AccountExportSession(string Id, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt)
{
    public string? Browser { get; init; }

    public string? System { get; init; }

    public string? Country { get; init; }
}

public sealed record AccountExportOAuthClient(
    string Id,
    string ProjectId,
    string ClientId,
    string Name,
    IReadOnlyList<string> RedirectUris,
    string Scopes,
    bool IsPublic,
    DateTimeOffset CreatedAt);

public sealed record AccountExportProject(
    string Id,
    string Name,
    DateTimeOffset CreatedAt,
    IReadOnlyList<AccountExportApiKey> ApiKeys,
    IReadOnlyList<AccountExportDatabase> Databases,
    IReadOnlyList<AccountExportBucket> Buckets,
    IReadOnlyList<AccountExportWebhook> Webhooks);

public sealed record AccountExportApiKey(
    string Id,
    string Name,
    string Prefix,
    IReadOnlyList<string>? Scopes,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ExpiresAt,
    DateTimeOffset? LastUsedAt);

public sealed record AccountExportDatabase(string Id, string Name, DateTimeOffset CreatedAt);

public sealed record AccountExportBucket(string Id, string Name, DateTimeOffset CreatedAt)
{
    public string? TenantId { get; init; }
}

public sealed record AccountExportWebhook(
    string Id,
    string Url,
    IReadOnlyList<string> Events,
    bool Enabled,
    string? Description,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record AccountExportSubscription(string PlanSlug, string PlanName, string Status, DateTimeOffset? CurrentPeriodEnd, bool CancelAtPeriodEnd);

public readonly union GetMfaStatusOutcome(MfaStatus, ApiFailure) : ISdkOutcome<GetMfaStatusOutcome>
{
    static GetMfaStatusOutcome ISdkOutcome<GetMfaStatusOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union SetupMfaOutcome(MfaSetup, ApiFailure) : ISdkOutcome<SetupMfaOutcome>
{
    static SetupMfaOutcome ISdkOutcome<SetupMfaOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union ConfirmMfaOutcome(MfaConfirmation, ApiFailure) : ISdkOutcome<ConfirmMfaOutcome>
{
    static ConfirmMfaOutcome ISdkOutcome<ConfirmMfaOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union DisableMfaOutcome(MfaDisabled, ApiFailure) : ISdkOutcome<DisableMfaOutcome>
{
    static DisableMfaOutcome ISdkOutcome<DisableMfaOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union RegenerateMfaRecoveryCodesOutcome(MfaRecoveryCodes, ApiFailure) : ISdkOutcome<RegenerateMfaRecoveryCodesOutcome>
{
    static RegenerateMfaRecoveryCodesOutcome ISdkOutcome<RegenerateMfaRecoveryCodesOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union CompleteMfaChallengeOutcome(AuthResponse, ApiFailure) : ISdkOutcome<CompleteMfaChallengeOutcome>
{
    static CompleteMfaChallengeOutcome ISdkOutcome<CompleteMfaChallengeOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union ExportAccountDataOutcome(AccountDataExport, ApiFailure) : ISdkOutcome<ExportAccountDataOutcome>
{
    static ExportAccountDataOutcome ISdkOutcome<ExportAccountDataOutcome>.FromFailure(ApiFailure failure) => failure;
}
