namespace TerraScale;

public static class PreviousOwnerRoles
{
    public const string Leave = "leave";
    public const string Admin = "admin";
    public const string Member = "member";
    public const string Viewer = "viewer";
}

public sealed record ProjectTransferInfo(
    string Id,
    string ProjectId,
    string ProjectName,
    string Kind,
    string State,
    string Direction,
    string FromName,
    string ToEmail,
    string PreviousOwnerRole,
    string? Note,
    bool Personal,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    DateTimeOffset? AcceptedAt,
    DateTimeOffset? SwitchAt,
    DateTimeOffset? SwitchedAt,
    DateTimeOffset? EndedAt,
    int HoldHours,
    int Reschedules,
    string? RescheduleReason,
    string? NewName,
    DateTimeOffset? FenceStart,
    IReadOnlyList<string> LaggingRegions,
    DateTimeOffset? CaughtUpAt);

public sealed record ProjectTransferList(IReadOnlyList<ProjectTransferInfo> Incoming, IReadOnlyList<ProjectTransferInfo> Outgoing);

public sealed record TransferBlocker(string Code, string Message, string? Resource = null, long? Limit = null, long? Used = null, long? After = null);

public sealed record TransferWarning(string Code, string Message);

public sealed record TransferLimitRow(string Resource, string Label, long Now, long After, long? Limit);

public sealed record TransferFitReport(
    bool Fits,
    string PlanSlug,
    string PlanName,
    long MonthlyPriceCents,
    string Currency,
    IReadOnlyList<TransferLimitRow> Limits,
    IReadOnlyList<TransferBlocker> Blockers,
    IReadOnlyList<TransferWarning> Warnings,
    long ProjectOperationsLast30Days,
    long ExpectedOperationsRestOfMonth,
    bool EndsPlanOverride,
    string? PlanOverrideSlug);

public sealed record TransferContents(
    int Databases,
    int Tenants,
    int Buckets,
    int Apps,
    int CustomDomains,
    int Members,
    int PendingInvites,
    int PendingInvitesFromSender,
    int ApiKeys,
    int ApiKeysFromSender,
    int Webhooks,
    int WebhookHosts,
    int OAuthClients,
    int SignInClients,
    long StorageBytes,
    bool UsesContainers,
    bool UsesRegistry);

public sealed record TransferDetails(
    IReadOnlyList<ProjectMemberInfo> Members,
    IReadOnlyList<ProjectInviteInfo> Invites,
    IReadOnlyList<ApiKeyInfo> Keys);

public sealed record ProjectTransferReview(
    ProjectTransferInfo Transfer,
    TransferContents Contents,
    TransferFitReport Fit,
    bool NameTaken,
    string? SuggestedName,
    int HoldHours,
    TransferDetails? Details = null);

public sealed record ProjectTransferEnded(bool Cancelled, string TransferId, string State);

public sealed record TransferBlockState(bool Blocked);

public sealed record StartProjectTransferRequest(
    string ProjectId,
    string ToEmail,
    string ConfirmName,
    string? PreviousOwnerRole = null,
    string? Note = null,
    string? Password = null,
    string? Code = null);

public sealed record AcceptProjectTransferRequest(
    string ConfirmName,
    string? PreviousOwnerRole = null,
    string? NewName = null,
    string? Password = null,
    string? Code = null);

public sealed record ProjectTransferTokenRequest(string Token);

public static class InheritedAccessKinds
{
    public const string ApiKey = "api_key";
    public const string OAuthClient = "oauth_client";
    public const string Webhook = "webhook";
    public const string Member = "member";
    public const string Invite = "invite";
    public const string SignInClient = "app_auth_client";
    public const string CustomDomain = "custom_domain";
}

public static class InheritedAccessDecisions
{
    public const string Keep = "keep";
    public const string Revoke = "revoke";
    public const string RevokeLater = "revoke_later";
}

public sealed record InheritedAccessItem(
    string Kind,
    string Id,
    string Name,
    string? Detail,
    DateTimeOffset? CreatedAt,
    bool FromPreviousOwner,
    string? Decision,
    DateTimeOffset? RevokeAt);

public sealed record InheritedAccessInfo(string TransferId, string ProjectId, string PreviousOwner, DateTimeOffset? SwitchedAt, IReadOnlyList<InheritedAccessItem> Items, bool AllReviewed);

public sealed record ReviewInheritedAccessRequest(string Kind, string Id, string Decision, DateTimeOffset? RevokeAt = null);

public readonly union ProjectTransferOutcome(ProjectTransferInfo, ApiFailure) : ISdkOutcome<ProjectTransferOutcome>
{
    static ProjectTransferOutcome ISdkOutcome<ProjectTransferOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union ListProjectTransfersOutcome(ProjectTransferList, ApiFailure) : ISdkOutcome<ListProjectTransfersOutcome>
{
    static ListProjectTransfersOutcome ISdkOutcome<ListProjectTransfersOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union ReviewProjectTransferOutcome(ProjectTransferReview, ApiFailure) : ISdkOutcome<ReviewProjectTransferOutcome>
{
    static ReviewProjectTransferOutcome ISdkOutcome<ReviewProjectTransferOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union EndProjectTransferOutcome(ProjectTransferEnded, ApiFailure) : ISdkOutcome<EndProjectTransferOutcome>
{
    static EndProjectTransferOutcome ISdkOutcome<EndProjectTransferOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union TransferBlockOutcome(TransferBlockState, ApiFailure) : ISdkOutcome<TransferBlockOutcome>
{
    static TransferBlockOutcome ISdkOutcome<TransferBlockOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union InheritedAccessOutcome(InheritedAccessInfo, ApiFailure) : ISdkOutcome<InheritedAccessOutcome>
{
    static InheritedAccessOutcome ISdkOutcome<InheritedAccessOutcome>.FromFailure(ApiFailure failure) => failure;
}
